using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Drawing = System.Drawing;
using Drawing2D = System.Drawing.Drawing2D;
using Forms = System.Windows.Forms;
using ProxyManager.Core.Models;

namespace ProxyManager.App.Services;

public sealed class TrayIconService : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Forms.ContextMenuStrip _menu;
    private readonly Forms.ToolStripMenuItem _statusItem;
    private readonly Forms.ToolStripMenuItem _profilesMenu;
    private readonly Forms.ToolStripMenuItem _disconnectItem;
    private readonly Drawing.Icon _connectedIcon;
    private readonly Drawing.Icon _disconnectedIcon;
    private readonly IntPtr _connectedHicon;
    private readonly IntPtr _disconnectedHicon;

    private bool _disposed;

    public TrayIconService()
    {
        (_connectedIcon, _connectedHicon) = CreateBadgeIcon(Drawing.Color.FromArgb(22, 163, 74));
        (_disconnectedIcon, _disconnectedHicon) = CreateBadgeIcon(Drawing.Color.FromArgb(100, 116, 139));

        _menu = new Forms.ContextMenuStrip();
        _statusItem = new Forms.ToolStripMenuItem("Отключено") { Enabled = false };
        var openItem = new Forms.ToolStripMenuItem("Открыть Proxy Manager");
        openItem.Click += (_, _) => OpenRequested?.Invoke();

        _profilesMenu = new Forms.ToolStripMenuItem("Профили");
        _disconnectItem = new Forms.ToolStripMenuItem("Отключить прокси") { Enabled = false };
        _disconnectItem.Click += (_, _) => DisconnectRequested?.Invoke();

        var exitItem = new Forms.ToolStripMenuItem("Выход");
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        _menu.Items.Add(_statusItem);
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add(openItem);
        _menu.Items.Add(_profilesMenu);
        _menu.Items.Add(_disconnectItem);
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add(exitItem);

        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _disconnectedIcon,
            Text = "Proxy Manager — Отключено",
            ContextMenuStrip = _menu,
            Visible = true
        };

        _notifyIcon.DoubleClick += (_, _) => OpenRequested?.Invoke();
    }

    public event Action? OpenRequested;
    public event Action<Guid>? SwitchProfileRequested;
    public event Action? DisconnectRequested;
    public event Action? ExitRequested;

    public void UpdateState(bool isConnected, string? activeProfileName, int localPort, IReadOnlyList<ProxyProfile> profiles, Guid? activeProfileId)
    {
        if (_disposed)
        {
            return;
        }

        _notifyIcon.Icon = isConnected ? _connectedIcon : _disconnectedIcon;

        var tooltip = isConnected
            ? $"Proxy Manager: {activeProfileName ?? "Активно"} (127.0.0.1:{localPort})"
            : "Proxy Manager — Отключено";
        // NotifyIcon.Text limit is 63 characters in WinForms.
        _notifyIcon.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip;

        _statusItem.Text = isConnected
            ? $"Активно: {activeProfileName} (:{localPort})"
            : "Прокси отключён";
        _disconnectItem.Enabled = isConnected;

        _profilesMenu.DropDownItems.Clear();
        if (profiles.Count == 0)
        {
            _profilesMenu.DropDownItems.Add(new Forms.ToolStripMenuItem("Нет сохранённых профилей") { Enabled = false });
        }
        else
        {
            foreach (var profile in profiles)
            {
                var id = profile.Id;
                var label = $"{profile.Name} ({profile.Protocol.ToString().ToUpperInvariant()} {profile.DisplayEndpoint})";
                var item = new Forms.ToolStripMenuItem(label)
                {
                    Checked = isConnected && activeProfileId == id
                };
                item.Click += (_, _) => SwitchProfileRequested?.Invoke(id);
                _profilesMenu.DropDownItems.Add(item);
            }
        }
    }

    public void ShowBalloon(string title, string message, bool isError = false)
    {
        if (_disposed)
        {
            return;
        }

        _notifyIcon.ShowBalloonTip(
            3000,
            title,
            message,
            isError ? Forms.ToolTipIcon.Error : Forms.ToolTipIcon.Info);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
        _connectedIcon.Dispose();
        _disconnectedIcon.Dispose();
        DestroyIcon(_connectedHicon);
        DestroyIcon(_disconnectedHicon);
    }

    private static (Drawing.Icon Icon, IntPtr Hicon) CreateBadgeIcon(Drawing.Color fillColor)
    {
        using var bitmap = new Drawing.Bitmap(32, 32);
        using (var graphics = Drawing.Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = Drawing2D.SmoothingMode.AntiAlias;
            graphics.Clear(Drawing.Color.Transparent);

            using var brush = new Drawing.SolidBrush(fillColor);
            graphics.FillEllipse(brush, 1, 1, 30, 30);

            using var pen = new Drawing.Pen(Drawing.Color.White, 1.5f);
            graphics.DrawEllipse(pen, 2, 2, 28, 28);

            using var font = new Drawing.Font("Segoe UI", 16f, Drawing.FontStyle.Bold, Drawing.GraphicsUnit.Pixel);
            using var textBrush = new Drawing.SolidBrush(Drawing.Color.White);
            using var format = new Drawing.StringFormat
            {
                Alignment = Drawing.StringAlignment.Center,
                LineAlignment = Drawing.StringAlignment.Center
            };
            graphics.DrawString("P", font, textBrush, new Drawing.RectangleF(0, 0, 32, 32), format);
        }

        var hicon = bitmap.GetHicon();
        var icon = Drawing.Icon.FromHandle(hicon);
        return (icon, hicon);
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
