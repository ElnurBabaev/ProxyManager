using System.Text;
using ProxyManager.Core.Models;
using ProxyManager.Core.Security;
using ProxyManager.Core.Storage;
using Xunit;

namespace ProxyManager.Core.Tests;

public sealed class ProxyProfileStoreTests : IDisposable
{
    private readonly string _tempDir;

    public ProxyProfileStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "ProxyManagerTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void SaveAndLoadProfiles_EncryptsPasswordAndNeverWritesPlaintext()
    {
        const string secretPassword = "UltraSecretPassword!123";
        var protector = new ReversibleTestProtector();
        var store = new ProxyProfileStore(_tempDir, protector);

        var profile = new ProxyProfile
        {
            Name = "Office Proxy",
            Protocol = ProxyProtocol.Socks5,
            Host = "proxy.corp.local",
            Port = 1080,
            Username = "corp_user",
            Password = secretPassword
        };

        store.SaveProfiles([profile]);

        // In-memory model remains intact
        Assert.Equal(secretPassword, profile.Password);

        // On-disk JSON must NOT contain the plaintext password
        var rawJson = File.ReadAllText(store.ProfilesFilePath);
        Assert.DoesNotContain(secretPassword, rawJson);
        Assert.Contains("testenc:", rawJson);

        // Loading decrypts password back
        var loaded = store.LoadProfiles();
        Assert.Single(loaded);
        Assert.Equal(secretPassword, loaded[0].Password);
        Assert.Equal("corp_user", loaded[0].Username);
    }

    [Fact]
    public void LoadProfiles_WhenDecryptFails_EmitsWarningAndLeavesPasswordNull()
    {
        var writer = new ProxyProfileStore(_tempDir, new ReversibleTestProtector());
        writer.SaveProfiles([
            new ProxyProfile
            {
                Name = "Broken",
                Host = "1.2.3.4",
                Port = 8080,
                Username = "u",
                Password = "secret"
            }
        ]);

        var reader = new ProxyProfileStore(_tempDir, new FailingProtector());
        var warnings = new List<string>();
        reader.WarningOccurred += warnings.Add;

        var loaded = reader.LoadProfiles();
        Assert.Single(loaded);
        Assert.Null(loaded[0].Password);
        Assert.NotEmpty(warnings);
    }

    [Fact]
    public void OriginalProxySnapshot_SaveLoadDeleteCycle()
    {
        var store = new ProxyProfileStore(_tempDir, new ReversibleTestProtector());
        Assert.Null(store.LoadOriginalProxySnapshot());

        var snapshot = new SystemProxySnapshot
        {
            ProxyEnable = 1,
            ProxyServer = "old-proxy:3128",
            ProxyOverride = "<local>"
        };
        store.SaveOriginalProxySnapshot(snapshot);

        var loaded = store.LoadOriginalProxySnapshot();
        Assert.NotNull(loaded);
        Assert.Equal(1, loaded!.ProxyEnable);
        Assert.Equal("old-proxy:3128", loaded.ProxyServer);
        Assert.Equal("<local>", loaded.ProxyOverride);

        store.DeleteOriginalProxySnapshot();
        Assert.Null(store.LoadOriginalProxySnapshot());
    }

    private sealed class ReversibleTestProtector : ISecretProtector
    {
        public string? Protect(string? plainText)
        {
            if (string.IsNullOrEmpty(plainText)) return null;
            return "testenc:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(plainText));
        }

        public string? Unprotect(string? protectedText)
        {
            if (string.IsNullOrEmpty(protectedText)) return null;
            var raw = protectedText["testenc:".Length..];
            return Encoding.UTF8.GetString(Convert.FromBase64String(raw));
        }
    }

    private sealed class FailingProtector : ISecretProtector
    {
        public string? Protect(string? plainText) => throw new InvalidOperationException("Cannot encrypt");
        public string? Unprotect(string? protectedText) => throw new InvalidOperationException("Different Windows user");
    }
}
