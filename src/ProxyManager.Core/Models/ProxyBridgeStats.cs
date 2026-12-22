namespace ProxyManager.Core.Models;

public readonly record struct ProxyBridgeStats(
    long ActiveConnections,
    long TotalConnections,
    long TotalBytesSent,
    long TotalBytesReceived);
