using System.Threading.Channels;
using LogServer.Configuration;
using LogServer.Models;
using Microsoft.Extensions.Options;

namespace LogServer.Pipeline;

/// <summary>
/// Реализация <see cref="ILogPipeline"/> на базе <see cref="Channel{T}"/>.
/// Bounded-режим выбран сознательно: при переполнении мы предпочитаем "ронять" сообщения
/// (или приостанавливать producer), но не получать OOM на бесконечном росте очереди.
/// </summary>
public sealed class ChannelLogPipeline : ILogPipeline
{
    private readonly Channel<LogEntry> _channel;
    private int _approxCount;

    public ChannelLogPipeline(IOptions<WriterOptions> options)
    {
        var opts = options.Value;
        var capacity = Math.Max(1024, opts.ChannelCapacity);

        _channel = Channel.CreateBounded<LogEntry>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,             // writer-сервис у нас один
            SingleWriter = false,            // подключений может быть много
            FullMode = BoundedChannelFullMode.Wait, // для WriteAsync — ждём место
            AllowSynchronousContinuations = false,
        });
    }

    public int ApproximateCount => Volatile.Read(ref _approxCount);

    public bool TryWrite(in LogEntry entry)
    {
        if (_channel.Writer.TryWrite(entry))
        {
            Interlocked.Increment(ref _approxCount);
            return true;
        }
        return false;
    }

    public async ValueTask WriteAsync(LogEntry entry, CancellationToken cancellationToken)
    {
        await _channel.Writer.WriteAsync(entry, cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _approxCount);
    }

    public async IAsyncEnumerable<LogEntry> ReadAllAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var entry in _channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            Interlocked.Decrement(ref _approxCount);
            yield return entry;
        }
    }

    public void Complete() => _channel.Writer.TryComplete();
}
