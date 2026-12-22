namespace ProxyManager.Core.Models;

public sealed class AppSettings
{
    public const string DefaultBypassList = "localhost;127.0.0.1;[::1];10.*;172.16.*;192.168.*;*.local;<local>";
    public const string DefaultHealthCheckUrl = "https://api.ipify.org?format=json";

    public int LocalPort { get; set; } = 18080;
    public Guid? ActiveProfileId { get; set; }
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool AutoConnectLastProfile { get; set; } = false;
    public bool StartWithWindows { get; set; } = false;
    public string BypassList { get; set; } = DefaultBypassList;
    public string HealthCheckUrl { get; set; } = DefaultHealthCheckUrl;
    public int HealthCheckTimeoutSeconds { get; set; } = 10;
}
