using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using ProxyManager.Core.Models;
using ProxyManager.Core.Storage;

namespace ProxyManager.App.Views;

public partial class ProfileEditorWindow : Window
{
    private readonly Func<ProxyProfile, CancellationToken, Task<ProxyCheckResult>> _checkHandler;
    private readonly Guid _profileId;
    private readonly DateTimeOffset _createdAt;
    private bool _passwordVisible;
    private ProxyCheckResult? _lastCheckResult;

    public ProfileEditorWindow(
        ProxyProfile? existingProfile,
        Func<ProxyProfile, CancellationToken, Task<ProxyCheckResult>> checkHandler)
    {
        _checkHandler = checkHandler ?? throw new ArgumentNullException(nameof(checkHandler));
        InitializeComponent();

        ProtocolCombo.ItemsSource = new[]
        {
            new ProtocolOption(ProxyProtocol.Http, "HTTP"),
            new ProtocolOption(ProxyProtocol.Https, "HTTPS"),
            new ProtocolOption(ProxyProtocol.Socks5, "SOCKS5")
        };
        ProtocolCombo.DisplayMemberPath = nameof(ProtocolOption.Label);
        ProtocolCombo.SelectedValuePath = nameof(ProtocolOption.Value);

        if (existingProfile is not null)
        {
            Title = "Редактирование профиля прокси";
            _profileId = existingProfile.Id;
            _createdAt = existingProfile.CreatedAt;
            NameBox.Text = existingProfile.Name;
            ProtocolCombo.SelectedValue = existingProfile.Protocol;
            HostBox.Text = existingProfile.Host;
            PortBox.Text = existingProfile.Port.ToString();
            UsernameBox.Text = existingProfile.Username ?? string.Empty;
            PasswordInput.Password = existingProfile.Password ?? string.Empty;
            PasswordVisibleBox.Text = existingProfile.Password ?? string.Empty;
            NotesBox.Text = existingProfile.Notes ?? string.Empty;
        }
        else
        {
            Title = "Новый профиль прокси";
            _profileId = Guid.NewGuid();
            _createdAt = DateTimeOffset.UtcNow;
            ProtocolCombo.SelectedValue = ProxyProtocol.Http;
            PortBox.Text = "8080";
        }
    }

    public ProxyProfile? ResultProfile { get; private set; }

    private void QuickParse_Click(object sender, RoutedEventArgs e)
    {
        var input = QuickParseBox.Text?.Trim();
        if (string.IsNullOrEmpty(input))
        {
            return;
        }

        var defaultProtocol = ProtocolCombo.SelectedValue is ProxyProtocol p ? p : ProxyProtocol.Http;
        if (!ProxyListSerializer.TryParseLine(input, defaultProtocol, out var parsed, out var error) || parsed is null)
        {
            SetTestStatus($"Не удалось разобрать строку: {error}", Brushes.Crimson);
            return;
        }

        ProtocolCombo.SelectedValue = parsed.Protocol;
        HostBox.Text = parsed.Host;
        PortBox.Text = parsed.Port.ToString();
        UsernameBox.Text = parsed.Username ?? string.Empty;
        SetPasswordValue(parsed.Password ?? string.Empty);

        if (string.IsNullOrWhiteSpace(NameBox.Text))
        {
            NameBox.Text = parsed.Name;
        }

        SetTestStatus("Поля успешно заполнены из строки.", Brushes.SeaGreen);
    }

    private void TogglePassword_Click(object sender, RoutedEventArgs e)
    {
        if (_passwordVisible)
        {
            PasswordInput.Password = PasswordVisibleBox.Text;
            PasswordVisibleBox.Visibility = Visibility.Collapsed;
            PasswordInput.Visibility = Visibility.Visible;
            TogglePasswordButton.Content = "Показать";
            _passwordVisible = false;
        }
        else
        {
            PasswordVisibleBox.Text = PasswordInput.Password;
            PasswordInput.Visibility = Visibility.Collapsed;
            PasswordVisibleBox.Visibility = Visibility.Visible;
            TogglePasswordButton.Content = "Скрыть";
            _passwordVisible = true;
        }
    }

    private async void TestProxy_Click(object sender, RoutedEventArgs e)
    {
        if (!TryBuildProfile(out var candidate, out var validationError))
        {
            SetTestStatus(validationError!, Brushes.Crimson);
            return;
        }

        TestButton.IsEnabled = false;
        SetTestStatus("Проверка подключения к прокси...", Brushes.SlateGray);

        try
        {
            var result = await _checkHandler(candidate!, CancellationToken.None);
            _lastCheckResult = result;

            switch (result.Status)
            {
                case ProxyHealthStatus.Online:
                    var ipPart = string.IsNullOrEmpty(result.ExternalIp) ? string.Empty : $", внешний IP: {result.ExternalIp}";
                    SetTestStatus($"Успешно! Задержка: {result.LatencyMs} мс{ipPart}", Brushes.SeaGreen);
                    break;
                case ProxyHealthStatus.AuthFailed:
                    SetTestStatus($"Ошибка авторизации: {result.ErrorMessage}", Brushes.DarkOrange);
                    break;
                default:
                    SetTestStatus($"Недоступен: {result.ErrorMessage}", Brushes.Crimson);
                    break;
            }
        }
        catch (Exception ex)
        {
            SetTestStatus($"Ошибка проверки: {ex.Message}", Brushes.Crimson);
        }
        finally
        {
            TestButton.IsEnabled = true;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!TryBuildProfile(out var profile, out var validationError))
        {
            MessageBox.Show(validationError, "Проверка данных", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (_lastCheckResult is not null)
        {
            profile!.LastStatus = _lastCheckResult.Status;
            profile.LastCheckedAt = _lastCheckResult.CheckedAt;
            profile.LastLatencyMs = _lastCheckResult.LatencyMs;
            profile.LastExternalIp = _lastCheckResult.ExternalIp;
        }

        ResultProfile = profile;
        DialogResult = true;
    }

    private bool TryBuildProfile(out ProxyProfile? profile, out string? error)
    {
        profile = null;
        error = null;

        var host = HostBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(host))
        {
            error = "Укажите хост или IP-адрес прокси.";
            return false;
        }

        if (!int.TryParse(PortBox.Text.Trim(), out var port) || port is < 1 or > 65535)
        {
            error = "Порт должен быть числом от 1 до 65535.";
            return false;
        }

        var protocol = ProtocolCombo.SelectedValue is ProxyProtocol p ? p : ProxyProtocol.Http;
        var username = UsernameBox.Text.Trim();
        var password = GetPasswordValue();
        var name = NameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            name = $"{protocol.ToString().ToUpperInvariant()} {host}:{port}";
        }

        profile = new ProxyProfile
        {
            Id = _profileId,
            Name = name,
            Protocol = protocol,
            Host = host,
            Port = port,
            Username = string.IsNullOrEmpty(username) ? null : username,
            Password = string.IsNullOrEmpty(password) ? null : password,
            Notes = string.IsNullOrWhiteSpace(NotesBox.Text) ? null : NotesBox.Text.Trim(),
            CreatedAt = _createdAt
        };
        return true;
    }

    private string GetPasswordValue() => _passwordVisible ? PasswordVisibleBox.Text : PasswordInput.Password;

    private void SetPasswordValue(string value)
    {
        PasswordInput.Password = value;
        PasswordVisibleBox.Text = value;
    }

    private void SetTestStatus(string message, Brush color)
    {
        TestStatusText.Text = message;
        TestStatusText.Foreground = color;
    }

    private sealed record ProtocolOption(ProxyProtocol Value, string Label);
}
