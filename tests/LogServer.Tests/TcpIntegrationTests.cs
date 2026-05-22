using System.Net.Sockets;
using System.Text;
using LogServer.Configuration;
using LogServer.Networking;
using LogServer.Pipeline;
using LogServer.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LogServer.Tests;

/// <summary>
/// Поднимаем сервер на случайном порту, подключаемся реальным TcpClient'ом
/// и проверяем, что сообщения долетают до файла.
/// </summary>
public class TcpIntegrationTests
{
    [Fact]
    public async Task End_to_end_single_client_writes_to_file()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"logserver-it-{Guid.NewGuid():N}.log");

        try
        {
            var writerOptions = Options.Create(new WriterOptions
            {
                FilePath = tmp,
                ChannelCapacity = 1024,
                FlushIntervalMilliseconds = 50,
            });

            var serverOptions = Options.Create(new ServerOptions
            {
                Host = "127.0.0.1",
                Port = 0, // ОС выдаст свободный порт
                MaxConcurrentClients = 100,
                ClientIdleTimeoutSeconds = 5,
                MaxLineLengthBytes = 1024,
                ReceiveBufferBytes = 1024,
            });

            var pipeline = new ChannelLogPipeline(writerOptions);
            var writer = new FileWriterService(pipeline, writerOptions, NullLogger<FileWriterService>.Instance);
            var lifetime = new FakeLifetime();
            var server = new TcpLogServerService(pipeline, serverOptions, NullLoggerFactory.Instance, lifetime);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await writer.StartAsync(cts.Token);
            await server.StartAsync(cts.Token);

            // Сервер привязывается асинхронно — ждём появления endpoint'а.
            int waited = 0;
            while (server.BoundEndpoint is null && waited < 50)
            {
                await Task.Delay(50, cts.Token);
                waited++;
            }
            Assert.NotNull(server.BoundEndpoint);

            using var tcp = new TcpClient();
            await tcp.ConnectAsync(server.BoundEndpoint!.Address, server.BoundEndpoint.Port, cts.Token);
            await using (var stream = tcp.GetStream())
            {
                var bytes = Encoding.UTF8.GetBytes("hello-1\nhello-2\nhello-3\n");
                await stream.WriteAsync(bytes, cts.Token);
                await stream.FlushAsync(cts.Token);
            }
            tcp.Close();

            // Даём серверу/writer'у дочитать.
            await Task.Delay(500, cts.Token);

            pipeline.Complete();
            await server.StopAsync(cts.Token);
            await writer.StopAsync(cts.Token);

            var lines = await File.ReadAllLinesAsync(tmp, cts.Token);
            Assert.Equal(3, lines.Length);
            Assert.EndsWith("\thello-1", lines[0]);
            Assert.EndsWith("\thello-2", lines[1]);
            Assert.EndsWith("\thello-3", lines[2]);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public async Task End_to_end_many_clients_concurrent()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"logserver-it-{Guid.NewGuid():N}.log");

        try
        {
            var writerOptions = Options.Create(new WriterOptions
            {
                FilePath = tmp,
                ChannelCapacity = 10_000,
                FlushIntervalMilliseconds = 50,
            });

            var serverOptions = Options.Create(new ServerOptions
            {
                Host = "127.0.0.1",
                Port = 0,
                MaxConcurrentClients = 1000,
                ClientIdleTimeoutSeconds = 10,
                MaxLineLengthBytes = 1024,
                ReceiveBufferBytes = 4096,
            });

            var pipeline = new ChannelLogPipeline(writerOptions);
            var writer = new FileWriterService(pipeline, writerOptions, NullLogger<FileWriterService>.Instance);
            var lifetime = new FakeLifetime();
            var server = new TcpLogServerService(pipeline, serverOptions, NullLoggerFactory.Instance, lifetime);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await writer.StartAsync(cts.Token);
            await server.StartAsync(cts.Token);

            int waited = 0;
            while (server.BoundEndpoint is null && waited < 50)
            {
                await Task.Delay(50, cts.Token);
                waited++;
            }
            Assert.NotNull(server.BoundEndpoint);

            const int clients = 25;
            const int msgs = 40;

            var tasks = Enumerable.Range(0, clients).Select(async ci =>
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(server.BoundEndpoint!.Address, server.BoundEndpoint.Port, cts.Token);
                await using var s = tcp.GetStream();
                var sb = new StringBuilder();
                for (int i = 0; i < msgs; i++)
                    sb.Append($"c{ci}-m{i}\n");
                var bytes = Encoding.UTF8.GetBytes(sb.ToString());
                await s.WriteAsync(bytes, cts.Token);
                await s.FlushAsync(cts.Token);
            }).ToArray();
            await Task.WhenAll(tasks);

            await Task.Delay(800, cts.Token);

            pipeline.Complete();
            await server.StopAsync(cts.Token);
            await writer.StopAsync(cts.Token);

            var lines = await File.ReadAllLinesAsync(tmp, cts.Token);
            Assert.Equal(clients * msgs, lines.Length);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public async Task Server_survives_garbage_bytes()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"logserver-it-{Guid.NewGuid():N}.log");

        try
        {
            var writerOptions = Options.Create(new WriterOptions
            {
                FilePath = tmp,
                ChannelCapacity = 1024,
                FlushIntervalMilliseconds = 50,
            });
            var serverOptions = Options.Create(new ServerOptions
            {
                Host = "127.0.0.1",
                Port = 0,
                MaxLineLengthBytes = 256,
                ReceiveBufferBytes = 256,
                ClientIdleTimeoutSeconds = 5,
            });

            var pipeline = new ChannelLogPipeline(writerOptions);
            var writer = new FileWriterService(pipeline, writerOptions, NullLogger<FileWriterService>.Instance);
            var server = new TcpLogServerService(pipeline, serverOptions, NullLoggerFactory.Instance, new FakeLifetime());

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await writer.StartAsync(cts.Token);
            await server.StartAsync(cts.Token);
            while (server.BoundEndpoint is null)
                await Task.Delay(20, cts.Token);

            using var tcp = new TcpClient();
            await tcp.ConnectAsync(server.BoundEndpoint!.Address, server.BoundEndpoint.Port, cts.Token);
            await using (var stream = tcp.GetStream())
            {
                // Битый UTF-8 + длинная строка > 256 байт + валидная строка.
                var bad = new byte[] { 0xFF, 0xFE, 0xC0, 0xC1, (byte)'\n' };
                await stream.WriteAsync(bad, cts.Token);

                var huge = new byte[500];
                Array.Fill(huge, (byte)'x');
                await stream.WriteAsync(huge, cts.Token);
                await stream.WriteAsync(new byte[] { (byte)'\n' }, cts.Token);

                await stream.WriteAsync(Encoding.UTF8.GetBytes("good\n"), cts.Token);
                await stream.FlushAsync(cts.Token);
            }
            tcp.Close();

            await Task.Delay(500, cts.Token);
            pipeline.Complete();
            await server.StopAsync(cts.Token);
            await writer.StopAsync(cts.Token);

            var contents = await File.ReadAllTextAsync(tmp, cts.Token);
            Assert.Contains("good", contents);
            // Длинная строка должна быть отброшена (она > MaxLineLengthBytes).
            Assert.DoesNotContain(new string('x', 500), contents);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _started = new();
        private readonly CancellationTokenSource _stopping = new();
        private readonly CancellationTokenSource _stopped = new();

        public CancellationToken ApplicationStarted => _started.Token;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => _stopped.Token;
        public void StopApplication() => _stopping.Cancel();
    }
}
