using LogServer.Configuration;
using LogServer.Networking;
using LogServer.Pipeline;
using LogServer.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LogServer;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        try
        {
            using var host = BuildHost(args);
            await host.RunAsync().ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"FATAL: {ex}");
            return 1;
        }
    }

    public static IHost BuildHost(string[] args) =>
        Host.CreateDefaultBuilder(args)
            .ConfigureAppConfiguration((ctx, cfg) =>
            {
                cfg.AddJsonFile("appsettings.json", optional: true, reloadOnChange: false);
                cfg.AddEnvironmentVariables("LOGSERVER_");
                cfg.AddCommandLine(args);
            })
            .ConfigureLogging((ctx, logging) =>
            {
                logging.ClearProviders();
                logging.AddSimpleConsole(o =>
                {
                    o.SingleLine = true;
                    o.TimestampFormat = "HH:mm:ss.fff ";
                });
            })
            .ConfigureServices((ctx, services) =>
            {
                services.AddOptions<ServerOptions>()
                    .Bind(ctx.Configuration.GetSection(ServerOptions.SectionName));

                services.AddOptions<WriterOptions>()
                    .Bind(ctx.Configuration.GetSection(WriterOptions.SectionName));

                services.AddSingleton<ILogPipeline, ChannelLogPipeline>();

                // Writer должен подняться раньше сервера, чтобы канал начал читаться сразу.
                services.AddHostedService<FileWriterService>();
                services.AddHostedService<TcpLogServerService>();

                // Корректное Complete() канала при остановке: подписываемся на остановку приложения.
                services.AddHostedService<PipelineCompletionService>();
            })
            .UseConsoleLifetime()
            .Build();

    /// <summary>
    /// Маленький сервис, чьей единственной задачей является вызов <see cref="ILogPipeline.Complete"/>
    /// при остановке приложения — чтобы writer корректно дочитал хвост и завершился.
    /// </summary>
    private sealed class PipelineCompletionService : IHostedService
    {
        private readonly ILogPipeline _pipeline;
        private readonly IHostApplicationLifetime _lifetime;
        private readonly ILogger<PipelineCompletionService> _logger;

        public PipelineCompletionService(
            ILogPipeline pipeline,
            IHostApplicationLifetime lifetime,
            ILogger<PipelineCompletionService> logger)
        {
            _pipeline = pipeline;
            _lifetime = lifetime;
            _logger = logger;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _lifetime.ApplicationStopping.Register(() =>
            {
                _logger.LogInformation("Stopping requested — completing log pipeline.");
                _pipeline.Complete();
            });
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
