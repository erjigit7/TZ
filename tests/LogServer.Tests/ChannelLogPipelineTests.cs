using LogServer.Configuration;
using LogServer.Models;
using LogServer.Pipeline;
using Microsoft.Extensions.Options;
using Xunit;

namespace LogServer.Tests;

public class ChannelLogPipelineTests
{
    private static ChannelLogPipeline CreatePipeline(int capacity) =>
        new(Options.Create(new WriterOptions { ChannelCapacity = capacity }));

    [Fact]
    public async Task TryWrite_returns_false_when_full()
    {
        var pipeline = CreatePipeline(1024); // нижняя граница — Math.Max(1024, capacity)
        // Забиваем канал до отказа.
        int written = 0;
        while (pipeline.TryWrite(new LogEntry(DateTime.UtcNow, null, "x"))) written++;

        Assert.True(written >= 1024);
        Assert.False(pipeline.TryWrite(new LogEntry(DateTime.UtcNow, null, "y")));

        // Очистим канал, чтобы тест корректно завершился.
        pipeline.Complete();
        await foreach (var _ in pipeline.ReadAllAsync(CancellationToken.None)) { }
    }

    [Fact]
    public async Task WriteAsync_waits_until_consumer_drains_some()
    {
        var pipeline = CreatePipeline(1024);
        // Забить под пробку.
        while (pipeline.TryWrite(new LogEntry(DateTime.UtcNow, null, "x"))) { }

        var consumeStarted = new TaskCompletionSource();
        var consumeTask = Task.Run(async () =>
        {
            consumeStarted.SetResult();
            int n = 0;
            await foreach (var _ in pipeline.ReadAllAsync(CancellationToken.None))
            {
                if (++n >= 5) break;
            }
        });

        await consumeStarted.Task;
        // WriteAsync должен спокойно дождаться и положить.
        await pipeline.WriteAsync(new LogEntry(DateTime.UtcNow, null, "z"), CancellationToken.None);
        // Завершаем тест.
        pipeline.Complete();
    }

    [Fact]
    public async Task Complete_terminates_reader()
    {
        var pipeline = CreatePipeline(1024);
        pipeline.TryWrite(new LogEntry(DateTime.UtcNow, null, "a"));
        pipeline.Complete();

        int count = 0;
        await foreach (var _ in pipeline.ReadAllAsync(CancellationToken.None))
            count++;

        Assert.Equal(1, count);
    }

    [Fact]
    public async Task ApproximateCount_reflects_state()
    {
        var pipeline = CreatePipeline(1024);
        Assert.Equal(0, pipeline.ApproximateCount);

        for (int i = 0; i < 10; i++)
            pipeline.TryWrite(new LogEntry(DateTime.UtcNow, null, $"m{i}"));

        Assert.Equal(10, pipeline.ApproximateCount);

        pipeline.Complete();
        int drained = 0;
        await foreach (var _ in pipeline.ReadAllAsync(CancellationToken.None))
            drained++;
        Assert.Equal(10, drained);
        Assert.Equal(0, pipeline.ApproximateCount);
    }
}
