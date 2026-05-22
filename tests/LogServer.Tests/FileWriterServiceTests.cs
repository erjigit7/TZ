using LogServer.Configuration;
using LogServer.Models;
using LogServer.Pipeline;
using LogServer.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LogServer.Tests;

public class FileWriterServiceTests
{
    [Fact]
    public async Task Writes_entries_to_file_and_separates_with_newlines()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"logserver-test-{Guid.NewGuid():N}.log");

        try
        {
            var writerOptions = Options.Create(new WriterOptions
            {
                FilePath = tmp,
                ChannelCapacity = 1024,
                FlushIntervalMilliseconds = 50,
                FileWriteBufferBytes = 4096,
            });

            var pipeline = new ChannelLogPipeline(writerOptions);
            var writer = new FileWriterService(pipeline, writerOptions, NullLogger<FileWriterService>.Instance);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var run = writer.StartAsync(cts.Token);
            await run;

            for (int i = 0; i < 5; i++)
                Assert.True(pipeline.TryWrite(new LogEntry(DateTime.UtcNow, null, $"msg-{i}")));

            // Дать writer'у время дочитать канал.
            await Task.Delay(300, cts.Token);

            pipeline.Complete();
            await writer.StopAsync(cts.Token);

            var contents = await File.ReadAllLinesAsync(tmp, cts.Token);
            Assert.Equal(5, contents.Length);
            for (int i = 0; i < 5; i++)
            {
                // Формат: <ts>\t<remote>\t<payload>
                Assert.EndsWith($"\tmsg-{i}", contents[i]);
            }
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public async Task Survives_when_entry_payload_contains_special_chars()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"logserver-test-{Guid.NewGuid():N}.log");

        try
        {
            var writerOptions = Options.Create(new WriterOptions
            {
                FilePath = tmp,
                ChannelCapacity = 1024,
                FlushIntervalMilliseconds = 50,
            });

            var pipeline = new ChannelLogPipeline(writerOptions);
            var writer = new FileWriterService(pipeline, writerOptions, NullLogger<FileWriterService>.Instance);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await writer.StartAsync(cts.Token);

            pipeline.TryWrite(new LogEntry(DateTime.UtcNow, null, "тест ✓ \t embedded"));
            pipeline.TryWrite(new LogEntry(DateTime.UtcNow, null, "ascii"));

            await Task.Delay(300, cts.Token);
            pipeline.Complete();
            await writer.StopAsync(cts.Token);

            var contents = await File.ReadAllTextAsync(tmp, cts.Token);
            Assert.Contains("тест ✓", contents);
            Assert.Contains("ascii", contents);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }
}
