using System.Text;

namespace ProxyManager.Core.Network;

public sealed record HttpHeaderBlock(
    string StartLine,
    List<KeyValuePair<string, string>> Headers,
    byte[] RawHeaderBytes,
    ReadOnlyMemory<byte> LeftoverBytes)
{
    public string? GetHeader(string name)
    {
        foreach (var header in Headers)
        {
            if (header.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return header.Value;
            }
        }

        return null;
    }

    public int ParseStatusCode()
    {
        // Expected: HTTP/1.1 200 OK
        var parts = StartLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && int.TryParse(parts[1], out var code))
        {
            return code;
        }

        return 0;
    }
}

public static class HttpHeaderReader
{
    public const int MaxHeaderBytes = 64 * 1024;
    private static readonly byte[] HeaderTerminator = "\r\n\r\n"u8.ToArray();

    public static async Task<HttpHeaderBlock?> ReadAsync(
        Stream stream,
        CancellationToken cancellationToken,
        int maxBytes = MaxHeaderBytes)
    {
        var buffer = new byte[Math.Min(4096, maxBytes)];
        using var collected = new MemoryStream();
        var searchStart = 0;

        while (collected.Length < maxBytes)
        {
            var remaining = maxBytes - (int)collected.Length;
            var toRead = Math.Min(buffer.Length, remaining);
            var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }

            collected.Write(buffer, 0, read);
            if (collected.TryGetBuffer(out var segment))
            {
                var span = segment.AsSpan();
                var start = Math.Max(0, searchStart - 3);
                var relativeIndex = span[start..].IndexOf(HeaderTerminator);
                if (relativeIndex >= 0)
                {
                    var headerEnd = start + relativeIndex + HeaderTerminator.Length;
                    var rawHeaderBytes = span[..headerEnd].ToArray();
                    var leftoverBytes = span[headerEnd..].ToArray();
                    return Parse(rawHeaderBytes, leftoverBytes);
                }

                searchStart = span.Length;
            }
        }

        throw new InvalidDataException($"HTTP header exceeded maximum allowed size of {maxBytes} bytes.");
    }

    public static HttpHeaderBlock Parse(byte[] rawHeaderBytes, ReadOnlyMemory<byte> leftoverBytes)
    {
        var text = Encoding.Latin1.GetString(rawHeaderBytes);
        var trimmed = text.EndsWith("\r\n\r\n", StringComparison.Ordinal)
            ? text[..^4]
            : text.TrimEnd('\r', '\n');

        var lines = trimmed.Split("\r\n", StringSplitOptions.None);
        var startLine = lines.Length > 0 ? lines[0] : string.Empty;
        var headers = new List<KeyValuePair<string, string>>(Math.Max(0, lines.Length - 1));

        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            headers.Add(new KeyValuePair<string, string>(name, value));
        }

        return new HttpHeaderBlock(startLine, headers, rawHeaderBytes, leftoverBytes);
    }
}
