using System.Net;
using System.Net.Sockets;
using System.Text;
using ProxyManager.Core.Models;
using ProxyManager.Core.Network;
using Xunit;

namespace ProxyManager.Core.Tests;

public sealed class LocalProxyBridgeTests
{
    [Fact]
    public async Task HttpGetAndPost_ThroughHttpProxyWithAuth_InjectsCredentialsTransparently()
    {
        await using var target = new TestProxyServers.MockHttpTargetServer((header, body) =>
        {
            if (header.StartLine.StartsWith("POST ", StringComparison.Ordinal))
            {
                return (200, $"{{\"echo\":\"{body}\"}}");
            }
            return (200, "{\"ip\":\"203.0.113.10\"}");
        });

        await using var upstream = new TestProxyServers.MockHttpProxyServer("demoUser", "demoSecretPass");
        var profile = new ProxyProfile
        {
            Name = "Mock HTTP",
            Protocol = ProxyProtocol.Http,
            Host = "127.0.0.1",
            Port = upstream.Port,
            Username = "demoUser",
            Password = "demoSecretPass"
        };

        await using var bridge = new LocalProxyBridge(profile, bypassList: string.Empty);
        bridge.Start(0);

        using var client = CreateBridgeClient(bridge.BoundPort);
        var getResponse = await client.GetStringAsync($"http://127.0.0.1:{target.Port}/ip");
        Assert.Contains("203.0.113.10", getResponse);

        using var postContent = new StringContent("payload-data-123", Encoding.UTF8, "text/plain");
        var postResponse = await client.PostAsync($"http://127.0.0.1:{target.Port}/echo", postContent);
        Assert.Equal(HttpStatusCode.OK, postResponse.StatusCode);
        var postBody = await postResponse.Content.ReadAsStringAsync();
        Assert.Contains("payload-data-123", postBody);

        Assert.True(upstream.HitCount >= 2);
        var stats = bridge.GetStats();
        Assert.True(stats.TotalConnections >= 2);
        Assert.True(stats.TotalBytesSent > 0);
        Assert.True(stats.TotalBytesReceived > 0);
    }

    [Fact]
    public async Task ConnectTunnel_ThroughHttpProxyWithAuth_RelaysData()
    {
        await using var target = new TestProxyServers.MockHttpTargetServer((_, _) => (200, "TUNNEL_OK"));
        await using var upstream = new TestProxyServers.MockHttpProxyServer("tunUser", "tunPass");

        var profile = new ProxyProfile
        {
            Name = "HTTP Connect",
            Protocol = ProxyProtocol.Http,
            Host = "127.0.0.1",
            Port = upstream.Port,
            Username = "tunUser",
            Password = "tunPass"
        };

        await using var bridge = new LocalProxyBridge(profile, bypassList: string.Empty);
        bridge.Start(0);

        var response = await SendViaConnectTunnelAsync(bridge.BoundPort, "127.0.0.1", target.Port, "GET / HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
        Assert.Contains("TUNNEL_OK", response);
        Assert.Equal(1, upstream.HitCount);
    }

    [Fact]
    public async Task ConnectTunnel_ThroughHttpsTlsProxyWithAuth_RelaysData()
    {
        using var cert = TestProxyServers.CreateSelfSignedCert("127.0.0.1");
        await using var target = new TestProxyServers.MockHttpTargetServer((_, _) => (200, "HTTPS_PROXY_OK"));
        await using var upstream = new TestProxyServers.MockHttpProxyServer("tlsUser", "tlsPass", cert);

        var profile = new ProxyProfile
        {
            Name = "HTTPS Proxy",
            Protocol = ProxyProtocol.Https,
            Host = "127.0.0.1",
            Port = upstream.Port,
            Username = "tlsUser",
            Password = "tlsPass"
        };

        await using var bridge = new LocalProxyBridge(
            profile,
            bypassList: string.Empty,
            upstreamCertificateValidationCallback: (_, _, _, _) => true);
        bridge.Start(0);

        var response = await SendViaConnectTunnelAsync(bridge.BoundPort, "127.0.0.1", target.Port, "GET / HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
        Assert.Contains("HTTPS_PROXY_OK", response);
    }

    [Fact]
    public async Task HttpAndConnect_ThroughSocks5WithAuth_RelaysData()
    {
        await using var target = new TestProxyServers.MockHttpTargetServer((_, _) => (200, "SOCKS5_OK"));
        await using var socks = new TestProxyServers.MockSocks5ProxyServer("socksUser", "socksPass");

        var profile = new ProxyProfile
        {
            Name = "SOCKS5",
            Protocol = ProxyProtocol.Socks5,
            Host = "127.0.0.1",
            Port = socks.Port,
            Username = "socksUser",
            Password = "socksPass"
        };

        await using var bridge = new LocalProxyBridge(profile, bypassList: string.Empty);
        bridge.Start(0);

        using var client = CreateBridgeClient(bridge.BoundPort);
        var httpBody = await client.GetStringAsync($"http://127.0.0.1:{target.Port}/test");
        Assert.Contains("SOCKS5_OK", httpBody);

        var tunnelBody = await SendViaConnectTunnelAsync(bridge.BoundPort, "127.0.0.1", target.Port, "GET /tunnel HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
        Assert.Contains("SOCKS5_OK", tunnelBody);
        Assert.Equal(2, socks.HitCount);
    }

    [Theory]
    [InlineData(ProxyProtocol.Http)]
    [InlineData(ProxyProtocol.Socks5)]
    public async Task WrongCredentials_Returns502InsteadOf407_AndNeverLogsPassword(ProxyProtocol protocol)
    {
        const string wrongPassword = "SUPER_SECRET_WRONG_PASSWORD_999";
        await using var target = new TestProxyServers.MockHttpTargetServer((_, _) => (200, "SHOULD_NOT_REACH"));
        await using var httpProxy = new TestProxyServers.MockHttpProxyServer("realUser", "realPass");
        await using var socksProxy = new TestProxyServers.MockSocks5ProxyServer("realUser", "realPass");

        var profile = new ProxyProfile
        {
            Name = "Bad Auth",
            Protocol = protocol,
            Host = "127.0.0.1",
            Port = protocol == ProxyProtocol.Http ? httpProxy.Port : socksProxy.Port,
            Username = "realUser",
            Password = wrongPassword
        };

        var logs = new List<string>();
        await using var bridge = new LocalProxyBridge(profile, bypassList: string.Empty);
        bridge.LogReceived += logs.Add;
        bridge.Start(0);

        using var client = CreateBridgeClient(bridge.BoundPort);
        var resp = await client.GetAsync($"http://127.0.0.1:{target.Port}/fail");
        Assert.Equal(HttpStatusCode.BadGateway, resp.StatusCode);

        var combinedLogs = string.Join("\n", logs);
        Assert.DoesNotContain(wrongPassword, combinedLogs);
        Assert.DoesNotContain("Proxy-Authorization", combinedLogs, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BypassRule_ConnectsDirectlyWithoutHittingUpstream()
    {
        await using var target = new TestProxyServers.MockHttpTargetServer((_, _) => (200, "BYPASS_DIRECT"));
        await using var upstream = new TestProxyServers.MockHttpProxyServer("user", "pass");

        var profile = new ProxyProfile
        {
            Name = "Upstream",
            Protocol = ProxyProtocol.Http,
            Host = "127.0.0.1",
            Port = upstream.Port,
            Username = "user",
            Password = "pass"
        };

        await using var bridge = new LocalProxyBridge(profile, bypassList: "127.0.0.1");
        bridge.Start(0);

        using var client = CreateBridgeClient(bridge.BoundPort);
        var body = await client.GetStringAsync($"http://127.0.0.1:{target.Port}/direct");
        Assert.Contains("BYPASS_DIRECT", body);
        Assert.Equal(0, upstream.HitCount);
        Assert.Equal(1, target.RequestCount);
    }

    [Fact]
    public async Task UpdateProfile_HotSwitchesWithoutRestart()
    {
        await using var target = new TestProxyServers.MockHttpTargetServer((_, _) => (200, "HOT_SWITCH_OK"));
        await using var httpProxy = new TestProxyServers.MockHttpProxyServer("u1", "p1");
        await using var socksProxy = new TestProxyServers.MockSocks5ProxyServer("u2", "p2");

        var p1 = new ProxyProfile
        {
            Name = "P1",
            Protocol = ProxyProtocol.Http,
            Host = "127.0.0.1",
            Port = httpProxy.Port,
            Username = "u1",
            Password = "p1"
        };
        var p2 = new ProxyProfile
        {
            Name = "P2",
            Protocol = ProxyProtocol.Socks5,
            Host = "127.0.0.1",
            Port = socksProxy.Port,
            Username = "u2",
            Password = "p2"
        };

        await using var bridge = new LocalProxyBridge(p1, bypassList: string.Empty);
        bridge.Start(0);

        using var client = CreateBridgeClient(bridge.BoundPort);
        var r1 = await client.GetStringAsync($"http://127.0.0.1:{target.Port}/1");
        Assert.Contains("HOT_SWITCH_OK", r1);
        Assert.Equal(1, httpProxy.HitCount);
        Assert.Equal(0, socksProxy.HitCount);

        bridge.UpdateProfile(p2);

        var r2 = await client.GetStringAsync($"http://127.0.0.1:{target.Port}/2");
        Assert.Contains("HOT_SWITCH_OK", r2);
        Assert.Equal(1, httpProxy.HitCount);
        Assert.Equal(1, socksProxy.HitCount);
    }

    private static HttpClient CreateBridgeClient(int bridgePort)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = new WebProxy($"http://127.0.0.1:{bridgePort}") { BypassProxyOnLocal = false }
        };
        return new HttpClient(handler);
    }

    private static async Task<string> SendViaConnectTunnelAsync(int bridgePort, string targetHost, int targetPort, string rawHttpRequest)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", bridgePort);
        using var stream = tcp.GetStream();

        var connectReq = Encoding.ASCII.GetBytes($"CONNECT {targetHost}:{targetPort} HTTP/1.1\r\nHost: {targetHost}:{targetPort}\r\n\r\n");
        await stream.WriteAsync(connectReq);
        await stream.FlushAsync();

        var connectResp = await HttpHeaderReader.ReadAsync(stream, CancellationToken.None);
        Assert.NotNull(connectResp);
        Assert.Equal(200, connectResp!.ParseStatusCode());

        await stream.WriteAsync(Encoding.ASCII.GetBytes(rawHttpRequest));
        await stream.FlushAsync();

        using var ms = new MemoryStream();
        if (!connectResp.LeftoverBytes.IsEmpty)
        {
            ms.Write(connectResp.LeftoverBytes.Span);
        }
        await stream.CopyToAsync(ms);
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
