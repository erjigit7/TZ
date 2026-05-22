# Высоконагруженный асинхронный TCP-сервер логирования

Консольный сервер на **.NET 8**, принимающий параллельные TCP-подключения от множества клиентов (IoT-устройства, микросервисы), агрегирующий текстовые сообщения и эффективно записывающий их в один локальный файл из выделенного фонового потока.

## Архитектура

```
                       ┌──────────────────────────┐
client #1  ──TCP──┐    │ TcpLogServerService      │      ┌─────────────────────┐
client #2  ──TCP──┼──► │  (BackgroundService)     │ ───► │ Channel<LogEntry>   │
   ...            │    │  Accept loop + N сессий  │      │ (Bounded, SR)       │
client #N  ──TCP──┘    └──────────────────────────┘      └──────────┬──────────┘
                                                                    │
                                                                    ▼
                                                        ┌─────────────────────┐
                                                        │ FileWriterService   │
                                                        │ (один поток записи) │
                                                        │  FileStream Append  │
                                                        └─────────┬───────────┘
                                                                  ▼
                                                            logs/server.log
```

Ключевые решения:

* **Сетевой слой.** `TcpListener` + async/await. Каждое подключение обслуживается в отдельной задаче, accept-loop никогда не блокируется парсингом.
* **Парсинг.** `LineParser` работает на `ReadOnlySpan<byte>` без промежуточных массивов — единственная аллокация на сообщение — финальная `string` (необходима, т.к. сообщение пересекает async-границу через канал). Поддерживает разделители `\n` и `\r\n`, защищает от слишком длинных строк (`MaxLineLengthBytes`).
* **Конкуренция.** Сетевые задачи пишут в `Channel<LogEntry>` (bounded, single-reader). Прямой записи в файл из разных потоков нет.
* **Запись.** Единственный потребитель — `FileWriterService` (тоже `BackgroundService`). `FileStream` в режиме `Append` с большим буфером, периодический `Flush` по таймеру + сериализация записи в `byte[]` через `ArrayPool` без `string` -интерполяций.
* **Устойчивость.** Битые UTF-8 байты заменяются на `U+FFFD`. Исключения внутри одной сессии не валят сервер. Тайм-аут простоя (`ClientIdleTimeoutSeconds`) корректно закрывает молчащие соединения. Включён `SO_KEEPALIVE`.
* **Back-pressure.** Bounded-канал с `FullMode = Wait`: при переполнении продьюсер ждёт, пока writer успеет, а не аллоцирует бесконечно.
* **Graceful shutdown.** На остановке хоста канал закрывается через `PipelineCompletionService` → writer дочитывает хвост и flush'ит файл.

## Структура решения

```
LogServer.sln
├── src/
│   ├── LogServer/                       — сам сервер
│   │   ├── Program.cs                   — Generic Host, DI, конфигурация
│   │   ├── appsettings.json             — настройки по умолчанию
│   │   ├── Configuration/               — ServerOptions, WriterOptions
│   │   ├── Models/LogEntry.cs           — иммутабельная DTO
│   │   ├── Pipeline/                    — ILogPipeline + ChannelLogPipeline
│   │   ├── Networking/                  — TcpLogServerService, ClientSession, LineParser
│   │   └── Storage/FileWriterService.cs — единственный writer в файл
│   └── LogClient/                       — нагрузочный клиент-симулятор
└── tests/
    └── LogServer.Tests/                 — xUnit-тесты (юнит + интеграционные)
```

## Конфигурация

Все параметры читаются из `appsettings.json`, переменных окружения с префиксом `LOGSERVER_` и аргументов командной строки (через ASP.NET Core-style биндинг `Microsoft.Extensions.Configuration`).

```json
{
  "Server": {
    "Host": "0.0.0.0",
    "Port": 5050,
    "Backlog": 512,
    "MaxConcurrentClients": 10000,
    "ClientIdleTimeoutSeconds": 60,
    "MaxLineLengthBytes": 16384,
    "ReceiveBufferBytes": 8192
  },
  "Writer": {
    "FilePath": "logs/server.log",
    "ChannelCapacity": 100000,
    "FlushIntervalMilliseconds": 200,
    "MaxBatchSize": 1024,
    "FileWriteBufferBytes": 65536
  }
}
```

Переопределить из командной строки:

```bash
dotnet run --project src/LogServer -- --Server:Port=9000 --Writer:FilePath=/tmp/srv.log
```

## Запуск

### Сервер

```bash
dotnet build -c Release
dotnet run --project src/LogServer -c Release
```

В консоли появится строка:

```
TCP server listening on 0.0.0.0:5050
File writer started. Path=/абс/путь/logs/server.log
```

Остановка — `Ctrl+C` (Generic Host корректно завершает все BackgroundService и flush'ит файл).

### Клиент-симулятор

```bash
dotnet run --project src/LogClient -c Release -- \
  --host 127.0.0.1 --port 5050 --clients 100 --messages 1000 --delay 0
```

Параметры:

| Аргумент      | Описание                                 | По умолчанию |
|---------------|------------------------------------------|--------------|
| `--host`      | Адрес сервера                            | `127.0.0.1`  |
| `--port`      | Порт                                     | `5050`       |
| `--clients`   | Количество параллельных подключений      | `10`         |
| `--messages`  | Сколько сообщений шлёт каждый клиент     | `100`        |
| `--delay`     | Пауза между сообщениями (мс)             | `0`          |

По окончании печатается суммарный RPS.

### Тесты

```bash
dotnet test -c Release
```

Покрытие: `LineParser` (8 кейсов, включая битый UTF-8 и пограничные размеры), `ChannelLogPipeline` (back-pressure, completion, счётчики), `FileWriterService` (запись в файл, спец-символы) и три end-to-end теста с реальным `TcpListener` на случайном порту: одиночный клиент, 25 параллельных клиентов × 40 сообщений, устойчивость к мусорным байтам.

## Docker

```bash
docker build -t logserver .
docker run --rm -p 5050:5050 -v $(pwd)/logs:/app/logs logserver
```

## Формат записи в файле

```
2026-05-22T10:00:01.234Z<TAB>127.0.0.1:54321<TAB>payload-строка
```

Все три поля разделены табуляцией, время — UTC, ISO-8601 с миллисекундами.

## Ограничения, заложенные сознательно

* Один файл логов на инстанс (требование ТЗ). Ротация не реализована — её просто добавить в `FileWriterService`, отслеживая накопленные байты.
* Канал bounded: при переполнении продьюсер async-ждёт. Альтернатива (дроп) тривиально включается заменой `FullMode` на `DropOldest`/`DropWrite` в `ChannelLogPipeline`.
* Только текстовые сообщения с разделителем `\n` — бинарный фрейминг (длина + payload) не задавался ТЗ.
