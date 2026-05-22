using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using LogServer.Configuration;
using LogServer.Models;
using LogServer.Pipeline;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LogServer.Storage;

/// <summary>
/// Единственный потребитель <see cref="ILogPipeline"/>. Все клиенты пишут через канал —
/// здесь происходит реальная сериализация в файл из одного потока. Поэтому никаких
/// блокировок вокруг <see cref="FileStream"/> не нужно: writer один.
/// </summary>
/// <remarks>
/// Контракт graceful-shutdown: вызывающий код (см. <c>PipelineCompletionService</c> в <c>Program.cs</c>)
/// должен вызвать <see cref="ILogPipeline.Complete"/> при остановке хоста — тогда мы корректно
/// дочитаем хвост канала и flush'ним файл, даже если <c>stoppingToken</c> уже сработал.
/// Поэтому мы намеренно читаем канал с <see cref="CancellationToken.None"/>, а не <c>stoppingToken</c>.
/// </remarks>
public sealed class FileWriterService : BackgroundService
{
    private readonly ILogPipeline _pipeline;
    private readonly WriterOptions _options;
    private readonly ILogger<FileWriterService> _logger;

    private long _totalWritten;
    private long _totalDropped;

    public FileWriterService(
        ILogPipeline pipeline,
        IOptions<WriterOptions> options,
        ILogger<FileWriterService> logger)
    {
        _pipeline = pipeline;
        _options = options.Value;
        _logger = logger;
    }

    public long TotalWritten => Interlocked.Read(ref _totalWritten);
    public long TotalDropped => Interlocked.Read(ref _totalDropped);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var path = Path.GetFullPath(_options.FilePath);
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        _logger.LogInformation("File writer started. Path={Path}", path);

        await using var fs = new FileStream(
            path,
            FileMode.Append,
            FileAccess.Write,
            FileShare.Read,
            _options.FileWriteBufferBytes,
            FileOptions.SequentialScan | FileOptions.Asynchronous);

        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var newline = encoding.GetBytes(Environment.NewLine);

        // Переиспользуемый scratch-буфер. Растим по мере необходимости.
        byte[] scratch = ArrayPool<byte>.Shared.Rent(4096);

        var flushTimer = Stopwatch.StartNew();
        long lastFlushMs = 0;

        // Страховка: если хост остановили, а Complete() так и не пришёл (например, в тестах
        // или при сбое PipelineCompletionService) — закроем канал сами, чтобы writer не висел.
        using var completionGuard = stoppingToken.Register(() => _pipeline.Complete());

        try
        {
            // Намеренно CT.None: даём каналу дочитать хвост при штатной остановке
            // (Complete() вызывается из PipelineCompletionService при ApplicationStopping).
            await foreach (var entry in _pipeline.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
            {
                try
                {
                    int written = SerializeEntry(entry, ref scratch, encoding, newline);
                    await fs.WriteAsync(scratch.AsMemory(0, written), CancellationToken.None).ConfigureAwait(false);
                    Interlocked.Increment(ref _totalWritten);

                    long nowMs = flushTimer.ElapsedMilliseconds;
                    if (nowMs - lastFlushMs >= _options.FlushIntervalMilliseconds)
                    {
                        try
                        {
                            await fs.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                            lastFlushMs = nowMs;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Periodic flush failed");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref _totalDropped);
                    _logger.LogError(ex, "Failed to persist log entry");
                }
            }
        }
        finally
        {
            try { await fs.FlushAsync(CancellationToken.None).ConfigureAwait(false); } catch { /* ignore */ }
            ArrayPool<byte>.Shared.Return(scratch);
            _logger.LogInformation("File writer stopped. Written={Written}, Dropped={Dropped}",
                TotalWritten, TotalDropped);
        }
    }

    /// <summary>
    /// Сериализует запись в формате:
    /// <c>YYYY-MM-DDTHH:mm:ss.fffZ\t&lt;remote&gt;\t&lt;payload&gt;\n</c>
    /// напрямую в byte-буфер, без промежуточной string-конкатенации.
    /// </summary>
    private static int SerializeEntry(in LogEntry entry, ref byte[] scratch, Encoding encoding, ReadOnlySpan<byte> newline)
    {
        var remote = entry.RemoteEndpoint?.ToString() ?? "-";
        int upperBound = 32 /*ts*/ + 1 /*tab*/ + encoding.GetMaxByteCount(remote.Length) + 1 /*tab*/
                         + encoding.GetMaxByteCount(entry.Payload.Length) + newline.Length;

        if (scratch.Length < upperBound)
        {
            ArrayPool<byte>.Shared.Return(scratch);
            scratch = ArrayPool<byte>.Shared.Rent(upperBound);
        }

        var span = scratch.AsSpan();
        int offset = 0;

        Span<char> tsChars = stackalloc char[32];
        if (!entry.ReceivedUtc.TryFormat(tsChars, out int tsLen, "yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture))
        {
            var s = entry.ReceivedUtc.ToString("o", CultureInfo.InvariantCulture);
            s.AsSpan().CopyTo(tsChars);
            tsLen = s.Length;
        }
        offset += encoding.GetBytes(tsChars[..tsLen], span[offset..]);

        span[offset++] = (byte)'\t';
        offset += encoding.GetBytes(remote.AsSpan(), span[offset..]);
        span[offset++] = (byte)'\t';
        offset += encoding.GetBytes(entry.Payload.AsSpan(), span[offset..]);

        newline.CopyTo(span[offset..]);
        offset += newline.Length;

        return offset;
    }
}
