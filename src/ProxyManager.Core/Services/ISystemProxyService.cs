namespace ProxyManager.Core.Services;

public interface ISystemProxyService
{
    void ApplyProxy(string host, int port, string bypassList);
    void RestoreOriginalProxy();
    void ForceDisableProxy();
    bool RestoreFromCrashBackupIfNeeded();
    string GetCurrentSystemProxySummary();
}
