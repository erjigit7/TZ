namespace LogServer.Configuration;

/// <summary>
/// Параметры writer-сервиса, выполняющего единственную запись в файл.
/// </summary>
public sealed class WriterOptions
{
    public const string SectionName = "Writer";

    /// <summary>Путь к файлу логов (относительный или абсолютный).</summary>
    public string FilePath { get; set; } = "logs/server.log";

    /// <summary>Максимальная вместимость канала сообщений (back-pressure).</summary>
    public int ChannelCapacity { get; set; } = 100_000;

    /// <summary>Через какой интервал принудительно сбрасывать буфер на диск.</summary>
    public int FlushIntervalMilliseconds { get; set; } = 200;

    /// <summary>Максимальный размер пачки сообщений за одну итерацию записи.</summary>
    public int MaxBatchSize { get; set; } = 1024;

    /// <summary>Размер буфера FileStream.</summary>
    public int FileWriteBufferBytes { get; set; } = 64 * 1024;
}
