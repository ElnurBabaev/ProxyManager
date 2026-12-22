using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using ProxyManager.Core.Models;
using ProxyManager.Core.Network;
using ProxyManager.Core.Services;
using ProxyManager.Core.Storage;

namespace ProxyManager.App.Services;

public sealed class WindowsSystemProxyService : ISystemProxyService
{
    private const string InternetSettingsKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const int InternetOptionSettingsChanged = 39;
    private const int InternetOptionRefresh = 37;

    private readonly ProxyProfileStore _store;

    public WindowsSystemProxyService(ProxyProfileStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public void ApplyProxy(string host, int port, string bypassList)
    {
        // Save the original proxy state once per active session so crash recovery restores cleanly.
        if (_store.LoadOriginalProxySnapshot() is null)
        {
            var snapshot = CaptureCurrentSnapshot();
            _store.SaveOriginalProxySnapshot(snapshot);
        }

        using var key = Registry.CurrentUser.CreateSubKey(InternetSettingsKeyPath, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть ключ реестра Internet Settings.");

        var normalizedBypass = BypassMatcher.NormalizeForWindowsRegistry(bypassList);
        key.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
        key.SetValue("ProxyServer", $"{host}:{port}", RegistryValueKind.String);
        if (string.IsNullOrEmpty(normalizedBypass))
        {
            key.DeleteValue("ProxyOverride", throwOnMissingValue: false);
        }
        else
        {
            key.SetValue("ProxyOverride", normalizedBypass, RegistryValueKind.String);
        }

        NotifySystemProxyChanged();
    }

    public void RestoreOriginalProxy()
    {
        var snapshot = _store.LoadOriginalProxySnapshot();
        if (snapshot is null)
        {
            return;
        }

        ApplySnapshot(snapshot);
        _store.DeleteOriginalProxySnapshot();
    }

    public void ForceDisableProxy()
    {
        using var key = Registry.CurrentUser.CreateSubKey(InternetSettingsKeyPath, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть ключ реестра Internet Settings.");

        key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
        _store.DeleteOriginalProxySnapshot();
        NotifySystemProxyChanged();
    }

    public bool RestoreFromCrashBackupIfNeeded()
    {
        var snapshot = _store.LoadOriginalProxySnapshot();
        if (snapshot is null)
        {
            return false;
        }

        ApplySnapshot(snapshot);
        _store.DeleteOriginalProxySnapshot();
        return true;
    }

    public string GetCurrentSystemProxySummary()
    {
        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKeyPath, writable: false);
        if (key is null)
        {
            return "Недоступно";
        }

        var enabled = Convert.ToInt32(key.GetValue("ProxyEnable", 0)) != 0;
        var server = key.GetValue("ProxyServer") as string;
        if (!enabled)
        {
            return "Системный прокси выключен";
        }

        return string.IsNullOrWhiteSpace(server)
            ? "Системный прокси включён"
            : $"Системный прокси: {server}";
    }

    private static SystemProxySnapshot CaptureCurrentSnapshot()
    {
        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKeyPath, writable: false);
        return new SystemProxySnapshot
        {
            ProxyEnable = key is null ? 0 : Convert.ToInt32(key.GetValue("ProxyEnable", 0)),
            ProxyServer = key?.GetValue("ProxyServer") as string,
            ProxyOverride = key?.GetValue("ProxyOverride") as string,
            AutoConfigUrl = key?.GetValue("AutoConfigURL") as string,
            CapturedAt = DateTimeOffset.UtcNow
        };
    }

    private static void ApplySnapshot(SystemProxySnapshot snapshot)
    {
        using var key = Registry.CurrentUser.CreateSubKey(InternetSettingsKeyPath, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть ключ реестра Internet Settings.");

        key.SetValue("ProxyEnable", snapshot.ProxyEnable, RegistryValueKind.DWord);
        SetOrDeleteString(key, "ProxyServer", snapshot.ProxyServer);
        SetOrDeleteString(key, "ProxyOverride", snapshot.ProxyOverride);
        SetOrDeleteString(key, "AutoConfigURL", snapshot.AutoConfigUrl);

        NotifySystemProxyChanged();
    }

    private static void SetOrDeleteString(RegistryKey key, string name, string? value)
    {
        if (value is null)
        {
            key.DeleteValue(name, throwOnMissingValue: false);
        }
        else
        {
            key.SetValue(name, value, RegistryValueKind.String);
        }
    }

    private static void NotifySystemProxyChanged()
    {
        InternetSetOption(IntPtr.Zero, InternetOptionSettingsChanged, IntPtr.Zero, 0);
        InternetSetOption(IntPtr.Zero, InternetOptionRefresh, IntPtr.Zero, 0);
    }

    [DllImport("wininet.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InternetSetOption(
        IntPtr hInternet,
        int dwOption,
        IntPtr lpBuffer,
        int dwBufferLength);
}
