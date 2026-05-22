using System.Net;
using System.Net.Sockets;
using LogServer.Configuration;
using LogServer.Pipeline;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LogServer.Networking;

/// <summary>
/// BackgroundService, который слушает TcpListener и для каждого подключения
/// порождает <see cref="ClientSession"/>.
/// </summary>
public sealed class TcpLogServerService : BackgroundService
{
    private readonly ILogPipeline _pipeline;
    private readonly ServerOptions _options;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<TcpLogServerService> _logger;
    private readonly IHostApplicationLifetime _lifetime;

    private TcpListener? _listener;
    private long _sessionCounter;
    private long _activeSessions;

    public TcpLogServerService(
        ILogPipeline pipeline,
        IOptions<ServerOptions> options,
        ILoggerFactory loggerFactory,
        IHostApplicationLifetime lifetime)
    {
        _pipeline = pipeline;
        _options = options.Value;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<TcpLogServerService>();
        _lifetime = lifetime;
    }

    public IPEndPoint? BoundEndpoint =>
        _listener?.LocalEndpoint as IPEndPoint;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!IPAddress.TryParse(_options.Host, out var ip))
            ip = IPAddress.Any;

        _listener = new TcpListener(ip, _options.Port);
        _listener.Start(_options.Backlog);

        var bound = (IPEndPoint)_listener.LocalEndpoint;
        _logger.LogInformation("TCP server listening on {Endpoint}", bound);

        var sessionLogger = _loggerFactory.CreateLogger<ClientSession>();

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                TcpClient tcp;
                try
                {
                    tcp = await _listener.AcceptTcpClientAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException ex)
                {
                    _logger.LogWarning(ex, "AcceptTcpClient failed; continuing.");
                    continue;
                }

                long id = Interlocked.Increment(ref _sessionCounter);
                long active = Interlocked.Increment(ref _activeSessions);

                if (active > _options.MaxConcurrentClients)
                {
                    Interlocked.Decrement(ref _activeSessions);
                    _logger.LogWarning("Connection rejected: max concurrent clients reached ({Max}).",
                        _options.MaxConcurrentClients);
                    try { tcp.Close(); } catch { }
                    tcp.Dispose();
                    continue;
                }

                // Запускаем сессию в фоне — accept не блокируется обработкой.
                _ = HandleClientAsync(tcp, id, sessionLogger, stoppingToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Fatal error in TCP accept loop");
            _lifetime.StopApplication();
        }
        finally
        {
            try { _listener?.Stop(); } catch { /* ignore */ }
            _logger.LogInformation("TCP server stopped.");
        }
    }

    private async Task HandleClientAsync(TcpClient tcp, long id, ILogger logger, CancellationToken ct)
    {
        await using var session = new ClientSession(tcp, id, _pipeline, _options, logger);
        try
        {
            await session.RunAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Дополнительный страховочный try/catch на случай редчайших гонок —
            // сервер не должен падать из-за одного клиента.
            logger.LogWarning(ex, "Unhandled exception in session {SessionId}", id);
        }
        finally
        {
            Interlocked.Decrement(ref _activeSessions);
        }
    }
}
