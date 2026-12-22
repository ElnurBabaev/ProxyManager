namespace ProxyManager.Core.Models;

public enum ProxyHealthStatus
{
    Unknown,
    Checking,
    Online,
    AuthFailed,
    Unreachable
}
