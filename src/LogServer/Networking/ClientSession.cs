using System.Buffers;
using System.Net.Sockets;
using LogServer.Configuration;
using LogServer.Models;
using LogServer.Pipeline;
using Microsoft.Extensions.Logging;

namespace LogServer.Networking;

/// <summary>
/// Обслуживание одного TCP-клиента: цикл чтения, парсинг строк, отправка в pipeline.
/// </summary>
internal sealed class ClientSession : IAsyncDisposable
{
    private readonly TcpClient _tcp;
    private readonly ILogPipeline _pipeline;
    private readonly ServerOptions _options;
    private readonly ILogger _logger;
    private readonly long _sessionId;

    public ClientSession(
        TcpClient tcp,
        long sessionId,
        ILogPipeline pipeline,
        ServerOptions options,
        ILogger logger)
    {
        _tcp = tcp;
        _sessionId = sessionId;
        _pipeline = pipeline;
        _options = options;
        _logger = logger;

        // Keep-alive: ОС поймает молча умерших клиентов даже без полезной нагрузки.
        try { _tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true); }
        catch { /* не критично */ }

        _tcp.NoDelay = true;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var remote = _tcp.Client.RemoteEndPoint;
        _logger.LogInformation("Client connected: {SessionId} {Remote}", _sessionId, remote);

        var receiveBuffer = ArrayPool<byte>.Shared.Rent(_options.ReceiveBufferBytes);
        using var parser = new LineParser(_options.MaxLineLengthBytes);

        // Переиспользуемый список под линии — снижает аллокации в горячем цикле.
        var lines = new List<string>(capacity: 32);

        long messagesAccepted = 0;
        try
        {
            NetworkStream stream = _tcp.GetStream();

            while (!cancellationToken.IsCancellationRequested)
            {
                int read;
                try
                {
                    using var idleCts = new CancellationTokenSource(
                        TimeSpan.FromSeconds(_options.ClientIdleTimeoutSeconds));
                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                        cancellationToken, idleCts.Token);

                    read = await stream.ReadAsync(receiveBuffer.AsMemory(0, _options.ReceiveBufferBytes),
                                                  linkedCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    _logger.LogDebug("Client {SessionId} idle timeout — closing.", _sessionId);
                    break;
                }
                catch (IOException ex)
                {
                    _logger.LogDebug(ex, "Client {SessionId} IO error — closing.", _sessionId);
                    break;
                }
                catch (SocketException ex)
                {
                    _logger.LogDebug(ex, "Client {SessionId} socket error — closing.", _sessionId);
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                if (read == 0)
                {
                    // Клиент корректно закрыл соединение.
                    break;
                }

                lines.Clear();
                try
                {
                    parser.Feed(receiveBuffer.AsSpan(0, read), lines);
                }
                catch (Exception ex)
                {
                    // На теории невозможно (парсер ловит ошибки декодирования сам),
                    // но требование "не падать на битых байтах" реализуем явно.
                    _logger.LogWarning(ex, "Parser error in session {SessionId} — dropping {Bytes} bytes",
                        _sessionId, read);
                    continue;
                }

                foreach (var line in lines)
                {
                    var entry = new LogEntry(DateTime.UtcNow, remote, line);
                    if (_pipeline.TryWrite(entry))
                    {
                        messagesAccepted++;
                        continue;
                    }

                    // Канал переполнен — корректно await'имся, не блокируя поток.
                    try
                    {
                        await _pipeline.WriteAsync(entry, cancellationToken).ConfigureAwait(false);
                        messagesAccepted++;
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unexpected error in session {SessionId}", _sessionId);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(receiveBuffer);
            _logger.LogInformation("Client disconnected: {SessionId} {Remote}, messages={Count}",
                _sessionId, remote, messagesAccepted);
        }
    }

    public ValueTask DisposeAsync()
    {
        try { _tcp.Close(); } catch { /* ignore */ }
        _tcp.Dispose();
        return ValueTask.CompletedTask;
    }
}
