using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using ProxyManager.Core.Models;
using ProxyManager.Core.Storage;

namespace ProxyManager.App.Views;

public partial class ImportExportWindow : Window
{
    private readonly IReadOnlyList<ProxyProfile> _existingProfiles;
    private readonly Action<IReadOnlyList<ProxyProfile>> _onImported;

    public ImportExportWindow(
        IReadOnlyList<ProxyProfile> existingProfiles,
        Action<IReadOnlyList<ProxyProfile>> onImported)
    {
        InitializeComponent();
        _existingProfiles = existingProfiles ?? throw new ArgumentNullException(nameof(existingProfiles));
        _onImported = onImported ?? throw new ArgumentNullException(nameof(onImported));

        DefaultProtocolCombo.ItemsSource = new[]
        {
            new ProtocolItem(ProxyProtocol.Http, "HTTP"),
            new ProtocolItem(ProxyProtocol.Https, "HTTPS"),
            new ProtocolItem(ProxyProtocol.Socks5, "SOCKS5")
        };
        DefaultProtocolCombo.DisplayMemberPath = nameof(ProtocolItem.Label);
        DefaultProtocolCombo.SelectedValuePath = nameof(ProtocolItem.Value);
        DefaultProtocolCombo.SelectedValue = ProxyProtocol.Http;

        ExportFormatCombo.ItemsSource = new[]
        {
            new FormatItem(ProxyExportFormat.ColonDelimited, "ip:port:user:pass"),
            new FormatItem(ProxyExportFormat.Uri, "protocol://user:pass@ip:port")
        };
        ExportFormatCombo.DisplayMemberPath = nameof(FormatItem.Label);
        ExportFormatCombo.SelectedValuePath = nameof(FormatItem.Value);
        ExportFormatCombo.SelectedValue = ProxyExportFormat.ColonDelimited;

        RefreshExportPreview();
    }

    private void OpenImportFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выберите файл со списком прокси",
            Filter = "Текстовые файлы (*.txt;*.csv)|*.txt;*.csv|Все файлы (*.*)|*.*"
        };

        if (dialog.ShowDialog(this) == true)
        {
            ImportTextBox.Text = File.ReadAllText(dialog.FileName);
            ImportStatusText.Text = $"Загружен файл: {Path.GetFileName(dialog.FileName)}";
            ImportStatusText.Foreground = Brushes.SlateGray;
        }
    }

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        var defaultProtocol = DefaultProtocolCombo.SelectedValue is ProxyProtocol p ? p : ProxyProtocol.Http;
        var result = ProxyListSerializer.ParseText(ImportTextBox.Text, defaultProtocol);

        if (result.Profiles.Count == 0 && result.Errors.Count == 0)
        {
            ImportStatusText.Text = "Нет строк для импорта.";
            ImportStatusText.Foreground = Brushes.SlateGray;
            return;
        }

        if (result.Profiles.Count > 0)
        {
            _onImported(result.Profiles);
            RefreshExportPreview();
        }

        if (result.Errors.Count == 0)
        {
            ImportStatusText.Text = $"Добавлено профилей: {result.Profiles.Count}.";
            ImportStatusText.Foreground = Brushes.SeaGreen;
        }
        else
        {
            var firstError = result.Errors.First();
            ImportStatusText.Text =
                $"Добавлено: {result.Profiles.Count}, пропущено с ошибками: {result.Errors.Count} " +
                $"(стр. {firstError.LineNumber}: {firstError.Reason}).";
            ImportStatusText.Foreground = Brushes.DarkOrange;
        }
    }

    private void ExportOption_Changed(object sender, RoutedEventArgs e) => RefreshExportPreview();

    private void ExportOption_Changed(object sender, SelectionChangedEventArgs e) => RefreshExportPreview();

    private void CopyExport_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(ExportTextBox.Text))
        {
            return;
        }

        Clipboard.SetText(ExportTextBox.Text);
        MessageBox.Show("Список прокси скопирован в буфер обмена.", "Экспорт", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void SaveExportFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Сохранить список прокси",
            Filter = "Текстовый файл (*.txt)|*.txt|Все файлы (*.*)|*.*",
            FileName = IncludePasswordsCheck.IsChecked == true ? "proxies-with-auth.txt" : "proxies.txt"
        };

        if (dialog.ShowDialog(this) == true)
        {
            File.WriteAllText(dialog.FileName, ExportTextBox.Text);
            MessageBox.Show($"Экспорт сохранён в {dialog.FileName}.", "Экспорт", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void RefreshExportPreview()
    {
        if (ExportFormatCombo is null || ExportTextBox is null || IncludePasswordsCheck is null)
        {
            return;
        }

        var format = ExportFormatCombo.SelectedValue is ProxyExportFormat f ? f : ProxyExportFormat.ColonDelimited;
        var includePasswords = IncludePasswordsCheck.IsChecked == true;
        ExportTextBox.Text = ProxyListSerializer.Export(_existingProfiles, format, includePasswords);
    }

    private sealed record ProtocolItem(ProxyProtocol Value, string Label);
    private sealed record FormatItem(ProxyExportFormat Value, string Label);
}
