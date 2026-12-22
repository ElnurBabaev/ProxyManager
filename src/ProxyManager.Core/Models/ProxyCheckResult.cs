namespace ProxyManager.Core.Models;

public sealed class ProxyCheckResult
{
    public ProxyHealthStatus Status { get; init; }
    public int? LatencyMs { get; init; }
    public string? ExternalIp { get; init; }
    public string? ErrorMessage { get; init; }
    public DateTimeOffset CheckedAt { get; init; } = DateTimeOffset.UtcNow;
}
