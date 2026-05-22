using LogServer.Models;

namespace LogServer.Pipeline;

/// <summary>
/// Контракт потокобезопасной очереди логов между сетевым слоем и writer-сервисом.
/// </summary>
public interface ILogPipeline
{
    /// <summary>
    /// Пытается без блокировки положить запись в очередь. Возвращает false при переполнении
    /// (back-pressure: сетевой слой может уронить сообщение и инкрементировать счётчик дропов).
    /// </summary>
    bool TryWrite(in LogEntry entry);

    /// <summary>
    /// Асинхронная запись с ожиданием, когда в очереди появится место. Используется при
    /// штатной нагрузке — сетевой код "паркуется", если writer не успевает.
    /// </summary>
    ValueTask WriteAsync(LogEntry entry, CancellationToken cancellationToken);

    /// <summary>
    /// Асинхронное чтение пачки записей. Возвращает false, если канал закрыт и пуст.
    /// Реализация должна забирать столько элементов, сколько уже доступно, до <paramref name="maxBatchSize"/>.
    /// </summary>
    IAsyncEnumerable<LogEntry> ReadAllAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Сигнализирует, что новых записей больше не будет (graceful shutdown).
    /// </summary>
    void Complete();

    /// <summary>Текущая глубина очереди (приблизительная).</summary>
    int ApproximateCount { get; }
}
