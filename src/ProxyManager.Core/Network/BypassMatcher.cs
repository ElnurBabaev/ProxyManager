using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace ProxyManager.Core.Network;

public sealed class BypassMatcher
{
    private readonly bool _bypassLocalShortNames;
    private readonly HashSet<string> _exactHosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Regex> _wildcards = new();
    private readonly List<Ipv4Cidr> _cidrs = new();

    public BypassMatcher(string? rawBypassList)
    {
        NormalizedList = NormalizeForWindowsRegistry(rawBypassList);
        if (string.IsNullOrEmpty(NormalizedList))
        {
            return;
        }

        foreach (var token in NormalizedList.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (token.Equals("<local>", StringComparison.OrdinalIgnoreCase))
            {
                _bypassLocalShortNames = true;
                continue;
            }

            if (TryParseIpv4Cidr(token, out var cidr))
            {
                _cidrs.Add(cidr);
                continue;
            }

            var cleaned = StripBracketsAndPort(token);
            if (string.IsNullOrEmpty(cleaned))
            {
                continue;
            }

            if (cleaned.Contains('*') || cleaned.Contains('?'))
            {
                var pattern = "^" + Regex.Escape(cleaned).Replace("\\*", ".*").Replace("\\?", ".") + "$";
                _wildcards.Add(new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled));
            }
            else
            {
                _exactHosts.Add(cleaned);
            }
        }
    }

    public string NormalizedList { get; }

    public static string NormalizeForWindowsRegistry(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var parts = raw.Split([';', ',', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordered = new List<string>();
        foreach (var part in parts)
        {
            if (seen.Add(part))
            {
                ordered.Add(part);
            }
        }

        return string.Join(';', ordered);
    }

    public bool ShouldBypass(string? hostOrHostPort)
    {
        if (string.IsNullOrWhiteSpace(hostOrHostPort))
        {
            return false;
        }

        var host = StripBracketsAndPort(hostOrHostPort);
        if (string.IsNullOrEmpty(host))
        {
            return false;
        }

        if (_exactHosts.Contains(host))
        {
            return true;
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            if (ip.IsIPv4MappedToIPv6)
            {
                ip = ip.MapToIPv4();
            }

            var ipText = ip.ToString();
            if (_exactHosts.Contains(ipText))
            {
                return true;
            }

            if (_bypassLocalShortNames && IPAddress.IsLoopback(ip))
            {
                return true;
            }

            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                var value = ToUInt32(ip);
                foreach (var cidr in _cidrs)
                {
                    if ((value & cidr.Mask) == cidr.Network)
                    {
                        return true;
                    }
                }
            }

            host = ipText;
        }
        else if (_bypassLocalShortNames)
        {
            if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                (!host.Contains('.') && !host.Contains(':')))
            {
                return true;
            }
        }

        foreach (var regex in _wildcards)
        {
            if (regex.IsMatch(host))
            {
                return true;
            }
        }

        return false;
    }

    private static string StripBracketsAndPort(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.StartsWith('['))
        {
            var closeIdx = trimmed.IndexOf(']');
            if (closeIdx > 1)
            {
                return trimmed[1..closeIdx].Trim();
            }
        }

        // Only strip ':port' when there is a single colon (not an IPv6 literal)
        var firstColon = trimmed.IndexOf(':');
        if (firstColon > 0 && trimmed.IndexOf(':', firstColon + 1) < 0)
        {
            var possiblePort = trimmed[(firstColon + 1)..];
            if (int.TryParse(possiblePort, out _))
            {
                return trimmed[..firstColon].Trim();
            }
        }

        return trimmed;
    }

    private static bool TryParseIpv4Cidr(string token, out Ipv4Cidr cidr)
    {
        cidr = default;
        var slash = token.IndexOf('/');
        if (slash <= 0 || slash == token.Length - 1)
        {
            return false;
        }

        var ipPart = token[..slash].Trim();
        var prefixPart = token[(slash + 1)..].Trim();

        if (!IPAddress.TryParse(ipPart, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        if (!int.TryParse(prefixPart, out var prefixLength) || prefixLength < 0 || prefixLength > 32)
        {
            return false;
        }

        var mask = prefixLength == 0 ? 0u : uint.MaxValue << (32 - prefixLength);
        var network = ToUInt32(ip) & mask;
        cidr = new Ipv4Cidr(network, mask);
        return true;
    }

    private static uint ToUInt32(IPAddress ip)
    {
        var bytes = ip.GetAddressBytes();
        return ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
    }

    private readonly record struct Ipv4Cidr(uint Network, uint Mask);
}
