using System.Buffers;
using System.Text;

namespace LogServer.Networking;

/// <summary>
/// Извлекает строки лога из непрерывного байтового потока. Разделитель — <c>'\n'</c>, <c>'\r'</c> игнорируется.
/// Парсер хранит "недоеденный хвост" текущей строки во внутреннем буфере. Длина строки ограничена
/// <see cref="_maxLineLengthBytes"/>, чтобы клиент не мог раздуть память бесконечным потоком без переноса.
/// </summary>
/// <remarks>
/// API спроектирован вокруг <see cref="ReadOnlySpan{Byte}"/>: парсинг не аллоцирует
/// промежуточных массивов, и единственная аллокация — финальная <see cref="string"/>
/// для отправки в очередь (необходимая, т.к. строка пересекает async-границу).
/// Парсер не выбрасывает исключения для битых UTF-8 — заменяет некорректные байты на U+FFFD.
/// </remarks>
public sealed class LineParser : IDisposable
{
    // UTF-8 с заменой битых последовательностей на стандартный Unicode REPLACEMENT CHARACTER U+FFFD
    // (вместо дефолтного "?" из ReplacementFallback) — это соответствует требованию UTF-8 стандарта.
    private static readonly Encoding SafeUtf8 =
        Encoding.GetEncoding(
            "utf-8",
            new EncoderReplacementFallback("�"),
            new DecoderReplacementFallback("�"));

    private readonly int _maxLineLengthBytes;
    private byte[] _buffer;
    private int _length;
    private bool _lineTooLongDiscarding;
    private bool _disposed;

    public LineParser(int maxLineLengthBytes)
    {
        if (maxLineLengthBytes < 64)
            throw new ArgumentOutOfRangeException(nameof(maxLineLengthBytes));

        _maxLineLengthBytes = maxLineLengthBytes;
        _buffer = ArrayPool<byte>.Shared.Rent(Math.Min(4096, maxLineLengthBytes));
        _length = 0;
    }

    /// <summary>Текущий размер буферизованного хвоста (для тестов и метрик).</summary>
    public int BufferedLength => _length;

    /// <summary>Сколько строк было отброшено из-за превышения лимита длины.</summary>
    public long DiscardedTooLong { get; private set; }

    /// <summary>
    /// Скармливает парсеру очередную порцию байт. Для каждой завершённой строки добавляет
    /// её в <paramref name="output"/>. Возвращает количество добавленных строк.
    /// Слишком длинные строки молча пропускаются (счётчик <see cref="DiscardedTooLong"/>).
    /// </summary>
    public int Feed(ReadOnlySpan<byte> incoming, ICollection<string> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        ObjectDisposedException.ThrowIf(_disposed, this);

        int produced = 0;

        while (!incoming.IsEmpty)
        {
            int newlineIndex = incoming.IndexOf((byte)'\n');

            if (newlineIndex < 0)
            {
                AppendToBuffer(incoming);
                break;
            }

            var segment = incoming[..newlineIndex];
            incoming = incoming[(newlineIndex + 1)..];

            if (_lineTooLongDiscarding)
            {
                // Дочитали "переросшую" строку до её собственного '\n' — сбрасываем флаг.
                _lineTooLongDiscarding = false;
                _length = 0;
                continue;
            }

            ReadOnlySpan<byte> fullLine;
            if (_length == 0)
            {
                // Готовая строка целиком в этом сегменте. Проверяем лимит,
                // чтобы клиент не мог обойти его одним большим чанком.
                if (segment.Length > _maxLineLengthBytes)
                {
                    DiscardedTooLong++;
                    continue;
                }
                fullLine = segment;
            }
            else
            {
                AppendToBuffer(segment);
                if (_lineTooLongDiscarding)
                {
                    // Хвост + сегмент превысили лимит, но '\n' уже встретился —
                    // сразу сбрасываем флаг, потерянной строки больше нет.
                    _lineTooLongDiscarding = false;
                    _length = 0;
                    continue;
                }
                fullLine = _buffer.AsSpan(0, _length);
            }

            // Срезаем CR (CRLF).
            if (!fullLine.IsEmpty && fullLine[^1] == (byte)'\r')
                fullLine = fullLine[..^1];

            if (fullLine.IsEmpty)
            {
                _length = 0;
                continue;
            }

            string text = SafeUtf8.GetString(fullLine);
            output.Add(text);
            produced++;
            _length = 0;
        }

        return produced;
    }

    private void AppendToBuffer(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty || _lineTooLongDiscarding) return;

        if (_length + data.Length > _maxLineLengthBytes)
        {
            _lineTooLongDiscarding = true;
            DiscardedTooLong++;
            _length = 0;
            return;
        }

        if (_length + data.Length > _buffer.Length)
        {
            int newSize = Math.Min(_maxLineLengthBytes,
                                   Math.Max(_buffer.Length * 2, _length + data.Length));
            var newBuf = ArrayPool<byte>.Shared.Rent(newSize);
            Buffer.BlockCopy(_buffer, 0, newBuf, 0, _length);
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = newBuf;
        }

        data.CopyTo(_buffer.AsSpan(_length));
        _length += data.Length;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_buffer is { Length: > 0 })
        {
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = Array.Empty<byte>();
            _length = 0;
        }
    }
}
