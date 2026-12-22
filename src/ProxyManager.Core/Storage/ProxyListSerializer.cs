using System.Text;
using ProxyManager.Core.Models;

namespace ProxyManager.Core.Storage;

public enum ProxyExportFormat
{
    ColonDelimited,
    Uri
}

public static class ProxyListSerializer
{
    public static ProxyImportResult ParseText(string text, ProxyProtocol defaultProtocol = ProxyProtocol.Http)
    {
        var result = new ProxyImportResult();
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var rawLine = lines[i].Trim();
            if (string.IsNullOrEmpty(rawLine) || rawLine.StartsWith('#') || rawLine.StartsWith("//"))
            {
                continue;
            }

            if (TryParseLine(rawLine, defaultProtocol, out var profile, out var errorReason))
            {
                result.Profiles.Add(profile!);
            }
            else
            {
                result.Errors.Add(new ProxyImportError
                {
                    LineNumber = i + 1,
                    RawLine = rawLine,
                    Reason = errorReason ?? "Неверный формат строки"
                });
            }
        }

        return result;
    }

    public static ProxyProfile ParseLine(string line, ProxyProtocol defaultProtocol = ProxyProtocol.Http)
    {
        if (!TryParseLine(line, defaultProtocol, out var profile, out var errorReason))
        {
            throw new FormatException(errorReason ?? "Неверный формат строки прокси.");
        }

        return profile!;
    }

    public static bool TryParseLine(
        string line,
        ProxyProtocol defaultProtocol,
        out ProxyProfile? profile,
        out string? errorReason)
    {
        profile = null;
        errorReason = null;

        var trimmed = line?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed))
        {
            errorReason = "Пустая строка";
            return false;
        }

        // 1. URI format: scheme://[user[:pass]@]host:port
        if (trimmed.Contains("://", StringComparison.Ordinal))
        {
            return TryParseUriFormat(trimmed, out profile, out errorReason);
        }

        // 2. Colon-prefixed protocol: socks5:host:port[:user:pass], http:..., https:...
        if (TryStripColonProtocol(trimmed, out var colonProtocol, out var restAfterProtocol))
        {
            return TryParseWithoutScheme(restAfterProtocol, colonProtocol, out profile, out errorReason);
        }

        // 3. Formats without scheme: user:pass@host:port, host:port:user:pass, host:port, [ipv6]:port
        return TryParseWithoutScheme(trimmed, defaultProtocol, out profile, out errorReason);
    }

    public static string Export(
        IEnumerable<ProxyProfile> profiles,
        ProxyExportFormat format,
        bool includePasswords)
    {
        ArgumentNullException.ThrowIfNull(profiles);

        var sb = new StringBuilder();
        foreach (var profile in profiles)
        {
            if (format == ProxyExportFormat.Uri)
            {
                var scheme = ProtocolToScheme(profile.Protocol);
                var auth = BuildUriAuthPart(profile, includePasswords);
                sb.Append(scheme).Append("://").Append(auth).AppendLine(profile.DisplayEndpoint);
            }
            else
            {
                sb.Append(profile.DisplayEndpoint);
                if (includePasswords && !string.IsNullOrEmpty(profile.Username))
                {
                    sb.Append(':').Append(profile.Username);
                    sb.Append(':').Append(profile.Password ?? string.Empty);
                }
                sb.AppendLine();
            }
        }

        return sb.ToString().TrimEnd('\r', '\n');
    }

    private static string BuildUriAuthPart(ProxyProfile profile, bool includePasswords)
    {
        if (!includePasswords || string.IsNullOrEmpty(profile.Username))
        {
            return string.Empty;
        }

        var user = Uri.EscapeDataString(profile.Username);
        if (string.IsNullOrEmpty(profile.Password))
        {
            return $"{user}@";
        }

        var pass = Uri.EscapeDataString(profile.Password);
        return $"{user}:{pass}@";
    }

    private static bool TryParseUriFormat(string input, out ProxyProfile? profile, out string? errorReason)
    {
        profile = null;
        errorReason = null;

        var schemeSep = input.IndexOf("://", StringComparison.Ordinal);
        var scheme = input[..schemeSep].ToLowerInvariant();
        if (!TryParseScheme(scheme, out var protocol))
        {
            errorReason = $"Неподдерживаемый протокол: {scheme}";
            return false;
        }

        var rest = input[(schemeSep + 3)..];
        var slashIndex = rest.IndexOf('/');
        if (slashIndex >= 0)
        {
            rest = rest[..slashIndex];
        }

        return TryParseWithoutScheme(rest, protocol, out profile, out errorReason, unescapeCredentials: true);
    }

    private static bool TryParseWithoutScheme(
        string input,
        ProxyProtocol protocol,
        out ProxyProfile? profile,
        out string? errorReason,
        bool unescapeCredentials = false)
    {
        profile = null;
        errorReason = null;

        string? username = null;
        string? password = null;
        string hostPortPart = input;

        // user:pass@host:port (use LastIndexOf so '@' inside password works if unescaped)
        var atIndex = input.LastIndexOf('@');
        if (atIndex >= 0)
        {
            var credsPart = input[..atIndex];
            hostPortPart = input[(atIndex + 1)..];

            if (string.IsNullOrEmpty(credsPart))
            {
                errorReason = "Пустой блок логина/пароля перед '@'";
                return false;
            }

            var colonInCreds = credsPart.IndexOf(':');
            if (colonInCreds >= 0)
            {
                username = credsPart[..colonInCreds];
                password = credsPart[(colonInCreds + 1)..];
            }
            else
            {
                username = credsPart;
            }

            if (unescapeCredentials)
            {
                username = Uri.UnescapeDataString(username);
                if (password is not null)
                {
                    password = Uri.UnescapeDataString(password);
                }
            }

            if (!TryParseHostAndPort(hostPortPart, out var host, out var port, out errorReason))
            {
                return false;
            }

            profile = CreateProfile(protocol, host, port, username, password);
            return true;
        }

        // [ipv6]:port[:user:pass]
        if (hostPortPart.StartsWith('['))
        {
            var closeBracket = hostPortPart.IndexOf(']');
            if (closeBracket <= 1 || closeBracket + 1 >= hostPortPart.Length || hostPortPart[closeBracket + 1] != ':')
            {
                errorReason = "Неверный формат IPv6 адреса (ожидается [ipv6]:port)";
                return false;
            }

            var ipv6Host = hostPortPart[1..closeBracket];
            var afterBracket = hostPortPart[(closeBracket + 2)..];
            var parts = afterBracket.Split(':', 3);
            if (!TryParsePort(parts[0], out var port, out errorReason))
            {
                return false;
            }

            if (parts.Length >= 2 && !string.IsNullOrEmpty(parts[1]))
            {
                username = parts[1];
                password = parts.Length == 3 ? parts[2] : string.Empty;
            }

            profile = CreateProfile(protocol, ipv6Host, port, username, password);
            return true;
        }

        // host:port or host:port:user:pass (preserve ':' inside password using max count = 4)
        var colonParts = hostPortPart.Split(':', 4);
        if (colonParts.Length < 2)
        {
            errorReason = "Не указан порт (ожидается host:port)";
            return false;
        }

        var parsedHost = colonParts[0].Trim();
        if (string.IsNullOrWhiteSpace(parsedHost))
        {
            errorReason = "Не указан хост/IP прокси";
            return false;
        }

        if (!TryParsePort(colonParts[1], out var parsedPort, out errorReason))
        {
            return false;
        }

        if (colonParts.Length == 3)
        {
            username = colonParts[2];
        }
        else if (colonParts.Length == 4)
        {
            username = colonParts[2];
            password = colonParts[3];
        }

        profile = CreateProfile(protocol, parsedHost, parsedPort, username, password);
        return true;
    }

    private static bool TryStripColonProtocol(string input, out ProxyProtocol protocol, out string rest)
    {
        protocol = ProxyProtocol.Http;
        rest = input;

        var firstColon = input.IndexOf(':');
        if (firstColon <= 0 || firstColon == input.Length - 1)
        {
            return false;
        }

        var prefix = input[..firstColon].ToLowerInvariant();
        if (!TryParseScheme(prefix, out protocol))
        {
            return false;
        }

        rest = input[(firstColon + 1)..];
        return true;
    }

    private static bool TryParseScheme(string scheme, out ProxyProtocol protocol)
    {
        switch (scheme)
        {
            case "http":
                protocol = ProxyProtocol.Http;
                return true;
            case "https":
                protocol = ProxyProtocol.Https;
                return true;
            case "socks5":
            case "socks5h":
                protocol = ProxyProtocol.Socks5;
                return true;
            default:
                protocol = ProxyProtocol.Http;
                return false;
        }
    }

    private static bool TryParseHostAndPort(string hostPort, out string host, out int port, out string? errorReason)
    {
        host = string.Empty;
        port = 0;
        errorReason = null;

        if (string.IsNullOrWhiteSpace(hostPort))
        {
            errorReason = "Пустой адрес прокси";
            return false;
        }

        if (hostPort.StartsWith('['))
        {
            var closeBracket = hostPort.IndexOf(']');
            if (closeBracket <= 1 || closeBracket + 1 >= hostPort.Length || hostPort[closeBracket + 1] != ':')
            {
                errorReason = "Неверный формат IPv6 адреса (ожидается [ipv6]:port)";
                return false;
            }

            host = hostPort[1..closeBracket].Trim();
            return TryParsePort(hostPort[(closeBracket + 2)..], out port, out errorReason);
        }

        var lastColon = hostPort.LastIndexOf(':');
        if (lastColon <= 0 || lastColon == hostPort.Length - 1)
        {
            errorReason = "Не указан порт (ожидается host:port)";
            return false;
        }

        host = hostPort[..lastColon].Trim();
        if (string.IsNullOrWhiteSpace(host))
        {
            errorReason = "Не указан хост/IP прокси";
            return false;
        }

        return TryParsePort(hostPort[(lastColon + 1)..], out port, out errorReason);
    }

    private static bool TryParsePort(string portStr, out int port, out string? errorReason)
    {
        if (!int.TryParse(portStr.Trim(), out port) || port < 1 || port > 65535)
        {
            errorReason = $"Недопустимый порт: '{portStr}' (допустимо 1–65535)";
            return false;
        }

        errorReason = null;
        return true;
    }

    private static ProxyProfile CreateProfile(
        ProxyProtocol protocol,
        string host,
        int port,
        string? username,
        string? password)
    {
        var label = protocol switch
        {
            ProxyProtocol.Https => "HTTPS",
            ProxyProtocol.Socks5 => "SOCKS5",
            _ => "HTTP"
        };

        var endpoint = host.Contains(':') && !host.StartsWith('[') ? $"[{host}]:{port}" : $"{host}:{port}";
        return new ProxyProfile
        {
            Id = Guid.NewGuid(),
            Name = $"{label} {endpoint}",
            Protocol = protocol,
            Host = host,
            Port = port,
            Username = string.IsNullOrEmpty(username) ? null : username,
            Password = string.IsNullOrEmpty(password) ? null : password,
            CreatedAt = DateTimeOffset.UtcNow
        };
    }

    private static string ProtocolToScheme(ProxyProtocol protocol) => protocol switch
    {
        ProxyProtocol.Https => "https",
        ProxyProtocol.Socks5 => "socks5",
        _ => "http"
    };
}
