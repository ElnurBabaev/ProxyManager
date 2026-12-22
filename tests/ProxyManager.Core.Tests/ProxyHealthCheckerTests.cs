using ProxyManager.Core.Models;
using ProxyManager.Core.Network;
using Xunit;

namespace ProxyManager.Core.Tests;

public sealed class ProxyHealthCheckerTests
{
    [Fact]
    public async Task CheckAsync_HttpProxyWithValidCredentials_ReturnsOnlineWithIp()
    {
        await using var ipServer = new TestProxyServers.MockHttpTargetServer((_, _) => (200, "{\"ip\":\"198.51.100.42\"}"));
        await using var httpProxy = new TestProxyServers.MockHttpProxyServer("u", "p");

        var profile = new ProxyProfile
        {
            Name = "HTTP Check",
            Protocol = ProxyProtocol.Http,
            Host = "127.0.0.1",
            Port = httpProxy.Port,
            Username = "u",
            Password = "p"
        };

        var checker = new ProxyHealthChecker();
        var result = await checker.CheckAsync(profile, $"http://127.0.0.1:{ipServer.Port}/", TimeSpan.FromSeconds(5));

        Assert.Equal(ProxyHealthStatus.Online, result.Status);
        Assert.Equal("198.51.100.42", result.ExternalIp);
        Assert.NotNull(result.LatencyMs);
    }

    [Fact]
    public async Task CheckAsync_HttpProxyWithWrongCredentials_ReturnsAuthFailed()
    {
        await using var ipServer = new TestProxyServers.MockHttpTargetServer((_, _) => (200, "{\"ip\":\"198.51.100.42\"}"));
        await using var httpProxy = new TestProxyServers.MockHttpProxyServer("u", "correct");

        var profile = new ProxyProfile
        {
            Name = "HTTP Bad Auth",
            Protocol = ProxyProtocol.Http,
            Host = "127.0.0.1",
            Port = httpProxy.Port,
            Username = "u",
            Password = "wrong"
        };

        var checker = new ProxyHealthChecker();
        var result = await checker.CheckAsync(profile, $"http://127.0.0.1:{ipServer.Port}/", TimeSpan.FromSeconds(5));

        Assert.Equal(ProxyHealthStatus.AuthFailed, result.Status);
    }

    [Fact]
    public async Task CheckAsync_Socks5WithValidAndInvalidCredentials()
    {
        await using var ipServer = new TestProxyServers.MockHttpTargetServer((_, _) => (200, "{\"ip\":\"203.0.113.77\"}"));
        await using var socks = new TestProxyServers.MockSocks5ProxyServer("suser", "spass");

        var checker = new ProxyHealthChecker();
        var validProfile = new ProxyProfile
        {
            Name = "SOCKS5 Good",
            Protocol = ProxyProtocol.Socks5,
            Host = "127.0.0.1",
            Port = socks.Port,
            Username = "suser",
            Password = "spass"
        };

        var ok = await checker.CheckAsync(validProfile, $"http://127.0.0.1:{ipServer.Port}/", TimeSpan.FromSeconds(5));
        Assert.Equal(ProxyHealthStatus.Online, ok.Status);
        Assert.Equal("203.0.113.77", ok.ExternalIp);

        var badProfile = validProfile.Clone();
        badProfile.Password = "wrong";
        var failed = await checker.CheckAsync(badProfile, $"http://127.0.0.1:{ipServer.Port}/", TimeSpan.FromSeconds(5));
        Assert.Equal(ProxyHealthStatus.AuthFailed, failed.Status);
    }
}
