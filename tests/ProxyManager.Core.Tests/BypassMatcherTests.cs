using ProxyManager.Core.Network;
using Xunit;

namespace ProxyManager.Core.Tests;

public sealed class BypassMatcherTests
{
    [Fact]
    public void NormalizeForWindowsRegistry_SplitsAndDeduplicates()
    {
        var raw = "localhost, 127.0.0.1\n*.local;LOCALHOST;\r\n 10.* ";
        var normalized = BypassMatcher.NormalizeForWindowsRegistry(raw);
        Assert.Equal("localhost;127.0.0.1;*.local;10.*", normalized);
    }

    [Theory]
    [InlineData("localhost", true)]
    [InlineData("LOCALHOST:8080", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("[::1]", true)]
    [InlineData("[::1]:443", true)]
    [InlineData("intranet", true)]
    [InlineData("printer.local", true)]
    [InlineData("API.CORP.LOCAL", true)]
    [InlineData("192.168.1.50", true)]
    [InlineData("10.25.0.10", true)]
    [InlineData("172.16.4.2", true)]
    [InlineData("172.20.4.2", true)]
    [InlineData("example.com", false)]
    [InlineData("8.8.8.8", false)]
    public void ShouldBypass_MatchesExpectedRules(string host, bool expected)
    {
        var matcher = new BypassMatcher("localhost;127.0.0.1;[::1];*.local;192.168.*;10.0.0.0/8;172.16.0.0/12;<local>");
        Assert.Equal(expected, matcher.ShouldBypass(host));
    }

    [Fact]
    public void ShouldBypass_EmptyRules_ReturnsFalse()
    {
        var matcher = new BypassMatcher(string.Empty);
        Assert.False(matcher.ShouldBypass("localhost"));
        Assert.False(matcher.ShouldBypass("example.com"));
    }
}
