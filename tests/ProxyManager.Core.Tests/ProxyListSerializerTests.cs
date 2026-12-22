using ProxyManager.Core.Models;
using ProxyManager.Core.Storage;
using Xunit;

namespace ProxyManager.Core.Tests;

public sealed class ProxyListSerializerTests
{
    [Fact]
    public void ParseText_ParsesAllSupportedFormatsAndSkipsComments()
    {
        const string input = """
            # Comment line
            // Another comment

            185.10.20.30:8080:myuser:pa:ss:word
            http://alice:p%40ss%3A123@proxy.example.com:3128
            https://secure.example.com:8443
            socks5://bob:secret@10.0.0.5:1080
            socks5h://charlie:pw@10.0.0.6:1080
            socks5:1.2.3.4:1081:u1:p1
            user2:pass2@5.6.7.8:9090
            9.9.9.9:8000
            [2001:db8::1]:1080:v6user:v6pass
            invalid-no-port
            bad.host:99999
            """;

        var result = ProxyListSerializer.ParseText(input, ProxyProtocol.Http);

        Assert.Equal(9, result.Profiles.Count);
        Assert.Equal(2, result.Errors.Count);

        Assert.Equal("185.10.20.30", result.Profiles[0].Host);
        Assert.Equal(8080, result.Profiles[0].Port);
        Assert.Equal("myuser", result.Profiles[0].Username);
        Assert.Equal("pa:ss:word", result.Profiles[0].Password);

        Assert.Equal(ProxyProtocol.Http, result.Profiles[1].Protocol);
        Assert.Equal("alice", result.Profiles[1].Username);
        Assert.Equal("p@ss:123", result.Profiles[1].Password);
        Assert.Equal("proxy.example.com", result.Profiles[1].Host);
        Assert.Equal(3128, result.Profiles[1].Port);

        Assert.Equal(ProxyProtocol.Https, result.Profiles[2].Protocol);
        Assert.Null(result.Profiles[2].Username);

        Assert.Equal(ProxyProtocol.Socks5, result.Profiles[3].Protocol);
        Assert.Equal("bob", result.Profiles[3].Username);
        Assert.Equal("secret", result.Profiles[3].Password);

        Assert.Equal(ProxyProtocol.Socks5, result.Profiles[4].Protocol);
        Assert.Equal("charlie", result.Profiles[4].Username);

        Assert.Equal(ProxyProtocol.Socks5, result.Profiles[5].Protocol);
        Assert.Equal("1.2.3.4", result.Profiles[5].Host);
        Assert.Equal(1081, result.Profiles[5].Port);
        Assert.Equal("u1", result.Profiles[5].Username);
        Assert.Equal("p1", result.Profiles[5].Password);

        Assert.Equal("user2", result.Profiles[6].Username);
        Assert.Equal("pass2", result.Profiles[6].Password);
        Assert.Equal("5.6.7.8", result.Profiles[6].Host);
        Assert.Equal(9090, result.Profiles[6].Port);

        Assert.Equal("9.9.9.9", result.Profiles[7].Host);
        Assert.Null(result.Profiles[7].Username);

        Assert.Equal("2001:db8::1", result.Profiles[8].Host);
        Assert.Equal(1080, result.Profiles[8].Port);
        Assert.Equal("v6user", result.Profiles[8].Username);
        Assert.Equal("v6pass", result.Profiles[8].Password);
    }

    [Fact]
    public void Export_RespectsIncludePasswordsFlag()
    {
        var profiles = new[]
        {
            new ProxyProfile
            {
                Protocol = ProxyProtocol.Socks5,
                Host = "proxy.local",
                Port = 1080,
                Username = "alice",
                Password = "s@cret:password"
            }
        };

        var colonNoPass = ProxyListSerializer.Export(profiles, ProxyExportFormat.ColonDelimited, includePasswords: false);
        Assert.Equal("proxy.local:1080", colonNoPass);

        var colonWithPass = ProxyListSerializer.Export(profiles, ProxyExportFormat.ColonDelimited, includePasswords: true);
        Assert.Equal("proxy.local:1080:alice:s@cret:password", colonWithPass);

        var uriNoPass = ProxyListSerializer.Export(profiles, ProxyExportFormat.Uri, includePasswords: false);
        Assert.Equal("socks5://proxy.local:1080", uriNoPass);

        var uriWithPass = ProxyListSerializer.Export(profiles, ProxyExportFormat.Uri, includePasswords: true);
        Assert.Equal("socks5://alice:s%40cret%3Apassword@proxy.local:1080", uriWithPass);
    }
}
