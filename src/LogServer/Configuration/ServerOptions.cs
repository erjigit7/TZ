namespace LogServer.Configuration;

/// <summary>
/// Параметры сетевого слоя (TcpListener).
/// </summary>
public sealed class ServerOptions
{
    public const string SectionName = "Server";

    /// <summary>IP-адрес для биндинга (0.0.0.0 — все интерфейсы).</summary>
    public string Host { get; set; } = "0.0.0.0";

    /// <summary>TCP-порт для прослушивания.</summary>
    public int Port { get; set; } = 5050;

    /// <summary>Размер очереди ожидающих подключений ОС.</summary>
    public int Backlog { get; set; } = 512;

    /// <summary>Максимальное число одновременно обслуживаемых клиентов.</summary>
    public int MaxConcurrentClients { get; set; } = 10_000;

    /// <summary>Тайм-аут простоя клиента (сек). Если клиент молчит дольше — соединение закрывается.</summary>
    public int ClientIdleTimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// Максимальная длина одной строки лога (байт). Защищает от клиента, который
    /// шлёт поток без разделителей и пытается «съесть» всю память.
    /// </summary>
    public int MaxLineLengthBytes { get; set; } = 16 * 1024;

    /// <summary>Размер буфера чтения с сокета.</summary>
    public int ReceiveBufferBytes { get; set; } = 8 * 1024;
}
