using System.Text;
using LogServer.Networking;
using Xunit;

namespace LogServer.Tests;

public class LineParserTests
{
    [Fact]
    public void Parses_single_line_with_lf()
    {
        using var parser = new LineParser(1024);
        var output = new List<string>();

        int n = parser.Feed(Encoding.UTF8.GetBytes("hello\n"), output);

        Assert.Equal(1, n);
        Assert.Single(output);
        Assert.Equal("hello", output[0]);
    }

    [Fact]
    public void Strips_carriage_return_in_crlf()
    {
        using var parser = new LineParser(1024);
        var output = new List<string>();

        parser.Feed(Encoding.UTF8.GetBytes("hello\r\nworld\r\n"), output);

        Assert.Equal(new[] { "hello", "world" }, output);
    }

    [Fact]
    public void Splits_two_lines_in_one_feed()
    {
        using var parser = new LineParser(1024);
        var output = new List<string>();

        parser.Feed(Encoding.UTF8.GetBytes("a\nb\nc\n"), output);

        Assert.Equal(new[] { "a", "b", "c" }, output);
    }

    [Fact]
    public void Buffers_partial_line_across_feeds()
    {
        using var parser = new LineParser(1024);
        var output = new List<string>();

        parser.Feed(Encoding.UTF8.GetBytes("hel"), output);
        Assert.Empty(output);
        Assert.Equal(3, parser.BufferedLength);

        parser.Feed(Encoding.UTF8.GetBytes("lo\nworld"), output);
        Assert.Single(output);
        Assert.Equal("hello", output[0]);
        Assert.Equal(5, parser.BufferedLength);

        parser.Feed(Encoding.UTF8.GetBytes("!\n"), output);
        Assert.Equal(new[] { "hello", "world!" }, output);
        Assert.Equal(0, parser.BufferedLength);
    }

    [Fact]
    public void Drops_lines_exceeding_max_length()
    {
        using var parser = new LineParser(64);
        var output = new List<string>();

        // 100 байт без переноса.
        var big = new string('x', 100);
        parser.Feed(Encoding.UTF8.GetBytes(big), output);
        Assert.Empty(output);

        // Терминатор для "переросшей" строки + нормальная следующая.
        parser.Feed(Encoding.UTF8.GetBytes("\nok\n"), output);
        Assert.Single(output);
        Assert.Equal("ok", output[0]);
        Assert.Equal(1, parser.DiscardedTooLong);
    }

    [Fact]
    public void Handles_empty_line()
    {
        using var parser = new LineParser(1024);
        var output = new List<string>();

        parser.Feed(Encoding.UTF8.GetBytes("\n\nhello\n"), output);

        // Пустые строки игнорируются.
        Assert.Single(output);
        Assert.Equal("hello", output[0]);
    }

    [Fact]
    public void Handles_invalid_utf8_bytes_without_throwing()
    {
        using var parser = new LineParser(1024);
        var output = new List<string>();

        // 0xFF, 0xFE — недопустимые в UTF-8.
        var bytes = new byte[] { 0xFF, 0xFE, (byte)'\n' };
        parser.Feed(bytes, output);

        Assert.Single(output);
        // U+FFFD заменяет каждый битый байт.
        Assert.Contains('�', output[0]);
    }

    [Fact]
    public void Handles_unicode_characters_split_across_feeds()
    {
        using var parser = new LineParser(1024);
        var output = new List<string>();

        // "Привет\n" в UTF-8 — каждая буква 2 байта.
        byte[] bytes = Encoding.UTF8.GetBytes("Привет\n");

        // Кормим по одному байту, проверяя, что парсер собирает строку корректно.
        for (int i = 0; i < bytes.Length; i++)
            parser.Feed(new ReadOnlySpan<byte>(bytes, i, 1), output);

        Assert.Single(output);
        Assert.Equal("Привет", output[0]);
    }
}
