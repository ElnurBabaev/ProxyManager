using System.Text.Json.Serialization;

namespace ProxyManager.Core.Models;

public sealed class ProxyProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public ProxyProtocol Protocol { get; set; } = ProxyProtocol.Http;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 8080;
    public string? Username { get; set; }

    [JsonIgnore]
    public string? Password { get; set; }

    public string? EncryptedPassword { get; set; }
    public string? Notes { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastCheckedAt { get; set; }
    public int? LastLatencyMs { get; set; }
    public string? LastExternalIp { get; set; }
    public ProxyHealthStatus LastStatus { get; set; } = ProxyHealthStatus.Unknown;

    [JsonIgnore]
    public string DisplayEndpoint
    {
        get
        {
            var host = Host?.Trim() ?? string.Empty;
            if (host.Contains(':') && !host.StartsWith('[') && !host.EndsWith(']'))
            {
                return $"[{host}]:{Port}";
            }
            return $"{host}:{Port}";
        }
    }

    [JsonIgnore]
    public bool HasCredentials => !string.IsNullOrEmpty(Username) || !string.IsNullOrEmpty(Password);

    public ProxyProfile Clone()
    {
        return new ProxyProfile
        {
            Id = Id,
            Name = Name,
            Protocol = Protocol,
            Host = Host,
            Port = Port,
            Username = Username,
            Password = Password,
            EncryptedPassword = EncryptedPassword,
            Notes = Notes,
            CreatedAt = CreatedAt,
            LastCheckedAt = LastCheckedAt,
            LastLatencyMs = LastLatencyMs,
            LastExternalIp = LastExternalIp,
            LastStatus = LastStatus
        };
    }

    public string ToMaskedUri()
    {
        var scheme = Protocol switch
        {
            ProxyProtocol.Https => "https",
            ProxyProtocol.Socks5 => "socks5",
            _ => "http"
        };

        var userPart = string.IsNullOrEmpty(Username)
            ? string.Empty
            : string.IsNullOrEmpty(Password)
                ? $"{Uri.EscapeDataString(Username)}@"
                : $"{Uri.EscapeDataString(Username)}:***@";

        return $"{scheme}://{userPart}{DisplayEndpoint}";
    }
}
