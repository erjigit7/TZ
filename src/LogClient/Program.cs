using System.Diagnostics;
using System.Net.Sockets;
using System.Text;

namespace LogClient;

/// <summary>
/// Нагрузочный клиент-симулятор. Поднимает N TCP-подключений и каждое
/// шлёт M сообщений с заданной паузой. Используется для проверки сервера под нагрузкой.
///
/// Пример: LogClient --host 127.0.0.1 --port 5050 --clients 100 --messages 1000 --delay 0
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var opts = Options.Parse(args);
        Console.WriteLine($"Connecting {opts.Clients} clients to {opts.Host}:{opts.Port}, " +
                          $"{opts.Messages} msgs each, delay={opts.DelayMs}ms");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        var sw = Stopwatch.StartNew();
        var tasks = new Task<long>[opts.Clients];
        for (int i = 0; i < opts.Clients; i++)
        {
            int id = i;
            tasks[i] = Task.Run(() => RunClientAsync(id, opts, cts.Token));
        }

        long totalSent = 0;
        foreach (var t in tasks)
        {
            try { totalSent += await t.ConfigureAwait(false); }
            catch (Exception ex) { Console.Error.WriteLine($"Client failed: {ex.Message}"); }
        }
        sw.Stop();

        double seconds = sw.Elapsed.TotalSeconds;
        double rps = seconds > 0 ? totalSent / seconds : 0;
        Console.WriteLine($"Done. Total sent: {totalSent} in {seconds:F2}s ({rps:F0} msg/s).");
        return 0;
    }

    private static async Task<long> RunClientAsync(int clientId, Options opts, CancellationToken ct)
    {
        long sent = 0;
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(opts.Host, opts.Port, ct).ConfigureAwait(false);
        tcp.NoDelay = true;

        await using var stream = tcp.GetStream();
        var encoding = new UTF8Encoding(false);

        for (int i = 0; i < opts.Messages && !ct.IsCancellationRequested; i++)
        {
            string line = $"client={clientId} seq={i} payload=hello-world-{Guid.NewGuid():N}\n";
            byte[] bytes = encoding.GetBytes(line);
            await stream.WriteAsync(bytes.AsMemory(), ct).ConfigureAwait(false);
            sent++;

            if (opts.DelayMs > 0)
                await Task.Delay(opts.DelayMs, ct).ConfigureAwait(false);
        }

        await stream.FlushAsync(ct).ConfigureAwait(false);
        return sent;
    }

    private sealed class Options
    {
        public string Host { get; set; } = "127.0.0.1";
        public int Port { get; set; } = 5050;
        public int Clients { get; set; } = 10;
        public int Messages { get; set; } = 100;
        public int DelayMs { get; set; } = 0;

        public static Options Parse(string[] args)
        {
            var o = new Options();
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--host":     o.Host     = args[++i]; break;
                    case "--port":     o.Port     = int.Parse(args[++i]); break;
                    case "--clients":  o.Clients  = int.Parse(args[++i]); break;
                    case "--messages": o.Messages = int.Parse(args[++i]); break;
                    case "--delay":    o.DelayMs  = int.Parse(args[++i]); break;
                    case "--help":
                    case "-h":
                        PrintHelp();
                        Environment.Exit(0);
                        break;
                }
            }
            return o;
        }

        private static void PrintHelp()
        {
            Console.WriteLine("LogClient — нагрузочный симулятор");
            Console.WriteLine("Опции:");
            Console.WriteLine("  --host <ip>          (по умолчанию 127.0.0.1)");
            Console.WriteLine("  --port <port>        (по умолчанию 5050)");
            Console.WriteLine("  --clients <N>        количество параллельных подключений");
            Console.WriteLine("  --messages <M>       сколько сообщений отправит каждый клиент");
            Console.WriteLine("  --delay <ms>         пауза между сообщениями (по умолчанию 0)");
        }
    }
}
