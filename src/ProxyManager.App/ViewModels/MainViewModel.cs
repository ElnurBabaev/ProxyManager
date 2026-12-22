using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using ProxyManager.App.Services;
using ProxyManager.Core.Models;
using ProxyManager.Core.Network;
using ProxyManager.Core.Services;
using ProxyManager.Core.Storage;

namespace ProxyManager.App.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private const int MaxLogEntries = 500;

    private readonly ProxyProfileStore _store;
    private readonly ISystemProxyService _systemProxyService;
    private readonly WindowsStartupService _startupService;
    private readonly ProxyHealthChecker _healthChecker = new();
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _statsTimer;
    private readonly LinkedList<string> _logEntries = new();
    private readonly object _logLock = new();

    private AppSettings _settings;
    private LocalProxyBridge? _bridge;
    private ProxyProfileItemViewModel? _selectedProfile;
    private Guid? _activeConnectedProfileId;
    private string _searchQuery = string.Empty;
    private bool _isConnected;
    private bool _isCheckingAll;
    private string _statusMessage = "Отключено";
    private string _trafficSummary = "Соединений: 0 | ↓ 0 Б | ↑ 0 Б";
    private string _systemProxySummary = string.Empty;
    private string _logText = string.Empty;

    // Editable settings fields
    private int _localPort;
    private string _bypassList = AppSettings.DefaultBypassList;
    private bool _minimizeToTrayOnClose = true;
    private bool _autoConnectLastProfile;
    private bool _startWithWindows;
    private string _healthCheckUrl = AppSettings.DefaultHealthCheckUrl;
    private int _healthCheckTimeoutSeconds = 10;

    public MainViewModel(
        ProxyProfileStore store,
        ISystemProxyService systemProxyService,
        WindowsStartupService startupService)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _systemProxyService = systemProxyService ?? throw new ArgumentNullException(nameof(systemProxyService));
        _startupService = startupService ?? throw new ArgumentNullException(nameof(startupService));
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

        _store.WarningOccurred += AppendLog;

        Profiles = new ObservableCollection<ProxyProfileItemViewModel>();
        ProfilesView = CollectionViewSource.GetDefaultView(Profiles);
        ProfilesView.Filter = FilterProfile;

        ToggleConnectionCommand = new AsyncRelayCommand(ToggleConnectionAsync);
        ConnectSelectedCommand = new AsyncRelayCommand(ConnectSelectedAsync, () => SelectedProfile is not null);
        DisconnectCommand = new AsyncRelayCommand(DisconnectAsync, () => IsConnected);
        DeleteProfileCommand = new RelayCommand(DeleteSelectedProfile, () => SelectedProfile is not null);
        DuplicateProfileCommand = new RelayCommand(DuplicateSelectedProfile, () => SelectedProfile is not null);
        CheckSelectedCommand = new AsyncRelayCommand(CheckSelectedAsync, () => SelectedProfile is not null && !SelectedProfile.IsChecking);
        CheckAllCommand = new AsyncRelayCommand(CheckAllAsync, () => Profiles.Count > 0 && !IsCheckingAll);
        SaveSettingsCommand = new RelayCommand(SaveSettings);
        ResetBypassDefaultCommand = new RelayCommand(() => BypassList = AppSettings.DefaultBypassList);
        AddLocalNetworksBypassCommand = new RelayCommand(AddLocalNetworksToBypass);
        ForceDisableSystemProxyCommand = new RelayCommand(ForceDisableSystemProxy);
        ClearLogCommand = new RelayCommand(ClearLog);

        _settings = _store.LoadSettings();
        LoadSettingsIntoFields(_settings);

        foreach (var profile in _store.LoadProfiles())
        {
            Profiles.Add(new ProxyProfileItemViewModel(profile));
        }

        if (_settings.ActiveProfileId.HasValue)
        {
            SelectedProfile = Profiles.FirstOrDefault(p => p.Id == _settings.ActiveProfileId.Value);
        }
        SelectedProfile ??= Profiles.FirstOrDefault();

        RefreshSystemProxySummary();
        RaiseSelectionDependentCommands();
        CheckAllCommand.RaiseCanExecuteChanged();

        _statsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _statsTimer.Tick += (_, _) => UpdateStats();
        _statsTimer.Start();

        AppendLog("Proxy Manager запущен.");
    }

    public ObservableCollection<ProxyProfileItemViewModel> Profiles { get; }
    public ICollectionView ProfilesView { get; }

    public event Action? StateChanged;

    public ProxyProfileItemViewModel? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (SetProperty(ref _selectedProfile, value))
            {
                RaiseSelectionDependentCommands();
            }
        }
    }

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetProperty(ref _searchQuery, value))
            {
                ProfilesView.Refresh();
            }
        }
    }

    public bool IsConnected
    {
        get => _isConnected;
        private set
        {
            if (SetProperty(ref _isConnected, value))
            {
                OnPropertyChanged(nameof(ConnectButtonText));
                OnPropertyChanged(nameof(BridgeEndpointDisplay));
                DisconnectCommand?.RaiseCanExecuteChanged();
                StateChanged?.Invoke();
            }
        }
    }

    public bool IsCheckingAll
    {
        get => _isCheckingAll;
        private set
        {
            if (SetProperty(ref _isCheckingAll, value))
            {
                CheckAllCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    public Guid? ActiveConnectedProfileId => _activeConnectedProfileId;

    public ProxyProfileItemViewModel? ActiveProfile =>
        _activeConnectedProfileId.HasValue
            ? Profiles.FirstOrDefault(p => p.Id == _activeConnectedProfileId.Value)
            : null;

    public string ConnectButtonText => IsConnected ? "Отключить" : "Подключить";

    public string BridgeEndpointDisplay => IsConnected
        ? $"127.0.0.1:{_bridge?.BoundPort ?? LocalPort}"
        : "Не запущен";

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public string TrafficSummary
    {
        get => _trafficSummary;
        private set => SetProperty(ref _trafficSummary, value);
    }

    public string SystemProxySummary
    {
        get => _systemProxySummary;
        private set => SetProperty(ref _systemProxySummary, value);
    }

    public string LogText
    {
        get => _logText;
        private set => SetProperty(ref _logText, value);
    }

    public int LocalPort
    {
        get => _localPort;
        set => SetProperty(ref _localPort, value);
    }

    public string BypassList
    {
        get => _bypassList;
        set => SetProperty(ref _bypassList, value);
    }

    public bool MinimizeToTrayOnClose
    {
        get => _minimizeToTrayOnClose;
        set => SetProperty(ref _minimizeToTrayOnClose, value);
    }

    public bool AutoConnectLastProfile
    {
        get => _autoConnectLastProfile;
        set => SetProperty(ref _autoConnectLastProfile, value);
    }

    public bool StartWithWindows
    {
        get => _startWithWindows;
        set => SetProperty(ref _startWithWindows, value);
    }

    public string HealthCheckUrl
    {
        get => _healthCheckUrl;
        set => SetProperty(ref _healthCheckUrl, value);
    }

    public int HealthCheckTimeoutSeconds
    {
        get => _healthCheckTimeoutSeconds;
        set => SetProperty(ref _healthCheckTimeoutSeconds, value);
    }

    public AppSettings CurrentSettings => _settings;

    public AsyncRelayCommand ToggleConnectionCommand { get; }
    public AsyncRelayCommand ConnectSelectedCommand { get; }
    public AsyncRelayCommand DisconnectCommand { get; }
    public RelayCommand DeleteProfileCommand { get; }
    public RelayCommand DuplicateProfileCommand { get; }
    public AsyncRelayCommand CheckSelectedCommand { get; }
    public AsyncRelayCommand CheckAllCommand { get; }
    public RelayCommand SaveSettingsCommand { get; }
    public RelayCommand ResetBypassDefaultCommand { get; }
    public RelayCommand AddLocalNetworksBypassCommand { get; }
    public RelayCommand ForceDisableSystemProxyCommand { get; }
    public RelayCommand ClearLogCommand { get; }

    public async Task InitializeStartupAsync()
    {
        try
        {
            if (_systemProxyService.RestoreFromCrashBackupIfNeeded())
            {
                AppendLog("Обнаружен сбой прошлого сеанса — системный прокси Windows восстановлен.");
                RefreshSystemProxySummary();
            }
        }
        catch (Exception ex)
        {
            AppendLog($"Не удалось восстановить системный прокси после сбоя: {ex.Message}");
        }

        if (_settings.AutoConnectLastProfile && _settings.ActiveProfileId.HasValue)
        {
            var profile = Profiles.FirstOrDefault(p => p.Id == _settings.ActiveProfileId.Value);
            if (profile is not null)
            {
                await ActivateProfileAsync(profile);
            }
        }
    }

    public void AddProfile(ProxyProfile profile)
    {
        var item = new ProxyProfileItemViewModel(profile);
        Profiles.Add(item);
        SelectedProfile = item;
        PersistProfiles();
        CheckAllCommand.RaiseCanExecuteChanged();
        StateChanged?.Invoke();
        AppendLog($"Добавлен профиль \"{profile.Name}\" ({profile.ToMaskedUri()}).");
    }

    public void UpdateProfile(ProxyProfileItemViewModel item, ProxyProfile updated)
    {
        item.Model.Name = updated.Name;
        item.Model.Protocol = updated.Protocol;
        item.Model.Host = updated.Host;
        item.Model.Port = updated.Port;
        item.Model.Username = updated.Username;
        item.Model.Password = updated.Password;
        item.Model.Notes = updated.Notes;
        item.Model.LastStatus = updated.LastStatus;
        item.Model.LastLatencyMs = updated.LastLatencyMs;
        item.Model.LastExternalIp = updated.LastExternalIp;
        item.Model.LastCheckedAt = updated.LastCheckedAt;
        item.RefreshFromModel();

        if (IsConnected && _activeConnectedProfileId == item.Id && _bridge is not null)
        {
            _bridge.UpdateProfile(item.Model);
            StatusMessage = $"Подключено: {item.Name} ({item.ProtocolDisplay} {item.EndpointDisplay})";
        }

        PersistProfiles();
        StateChanged?.Invoke();
        AppendLog($"Обновлён профиль \"{item.Name}\" ({item.Model.ToMaskedUri()}).");
    }

    public void AddImportedProfiles(IEnumerable<ProxyProfile> profiles)
    {
        var added = 0;
        foreach (var profile in profiles)
        {
            Profiles.Add(new ProxyProfileItemViewModel(profile));
            added++;
        }

        if (added > 0)
        {
            SelectedProfile ??= Profiles.FirstOrDefault();
            PersistProfiles();
            CheckAllCommand.RaiseCanExecuteChanged();
            StateChanged?.Invoke();
            AppendLog($"Импортировано профилей: {added}.");
        }
    }

    public List<ProxyProfile> GetAllProfileModels() => Profiles.Select(p => p.Model).ToList();

    public async Task ActivateProfileByIdAsync(Guid profileId)
    {
        var target = Profiles.FirstOrDefault(p => p.Id == profileId);
        if (target is not null)
        {
            SelectedProfile = target;
            await ActivateProfileAsync(target);
        }
    }

    public async Task ActivateProfileAsync(ProxyProfileItemViewModel target)
    {
        ArgumentNullException.ThrowIfNull(target);

        try
        {
            if (IsConnected && _bridge is not null)
            {
                _bridge.UpdateProfile(target.Model);
                SetActiveProfileMarker(target.Id);
                _settings.ActiveProfileId = target.Id;
                _store.SaveSettings(_settings);
                StatusMessage = $"Подключено: {target.Name} ({target.ProtocolDisplay} {target.EndpointDisplay})";
                StateChanged?.Invoke();
                return;
            }

            if (LocalPort is < 1024 or > 65535)
            {
                throw new InvalidOperationException("Локальный порт должен быть в диапазоне 1024–65535.");
            }

            var bridge = new LocalProxyBridge(target.Model, BypassList);
            bridge.LogReceived += AppendLog;
            bridge.Start(LocalPort);
            _bridge = bridge;

            try
            {
                _systemProxyService.ApplyProxy("127.0.0.1", bridge.BoundPort, BypassList);
            }
            catch
            {
                await bridge.DisposeAsync();
                _bridge = null;
                throw;
            }

            _activeConnectedProfileId = target.Id;
            SetActiveProfileMarker(target.Id);
            _settings.ActiveProfileId = target.Id;
            _settings.LocalPort = LocalPort;
            _store.SaveSettings(_settings);

            IsConnected = true;
            StatusMessage = $"Подключено: {target.Name} ({target.ProtocolDisplay} {target.EndpointDisplay})";
            RefreshSystemProxySummary();
            AppendLog($"Системный прокси Windows переключён на 127.0.0.1:{bridge.BoundPort}.");
        }
        catch (Exception ex)
        {
            AppendLog($"Ошибка подключения к \"{target.Name}\": {ex.Message}");
            StatusMessage = $"Ошибка подключения: {ex.Message}";
            MessageBox.Show(
                $"Не удалось запустить прокси-мост:\n{ex.Message}",
                "Proxy Manager",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    public async Task ToggleConnectionAsync()
    {
        if (IsConnected)
        {
            await DisconnectAsync();
            return;
        }

        if (SelectedProfile is null)
        {
            MessageBox.Show(
                "Добавьте или выберите профиль прокси перед подключением.",
                "Proxy Manager",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        await ActivateProfileAsync(SelectedProfile);
    }

    public async Task DisconnectAsync()
    {
        if (!IsConnected && _bridge is null)
        {
            return;
        }

        try
        {
            _systemProxyService.RestoreOriginalProxy();
        }
        catch (Exception ex)
        {
            AppendLog($"Не удалось восстановить системный прокси: {ex.Message}");
        }

        if (_bridge is not null)
        {
            var bridge = _bridge;
            _bridge = null;
            await bridge.DisposeAsync();
        }

        _activeConnectedProfileId = null;
        SetActiveProfileMarker(null);
        IsConnected = false;
        StatusMessage = "Отключено";
        TrafficSummary = "Соединений: 0 | ↓ 0 Б | ↑ 0 Б";
        RefreshSystemProxySummary();
    }

    public void ShutdownSynchronously()
    {
        try
        {
            _systemProxyService.RestoreOriginalProxy();
        }
        catch
        {
            // Best-effort restore during shutdown/crash.
        }

        if (_bridge is not null)
        {
            try
            {
                _bridge.StopAsync().GetAwaiter().GetResult();
            }
            catch
            {
                // Ignore shutdown exceptions.
            }
            _bridge = null;
        }
    }

    public Task<ProxyCheckResult> CheckProfileRawAsync(ProxyProfile profile, CancellationToken ct = default)
    {
        var timeout = TimeSpan.FromSeconds(Math.Clamp(HealthCheckTimeoutSeconds, 2, 60));
        return _healthChecker.CheckAsync(profile, HealthCheckUrl, timeout, ct);
    }

    public void AppendLog(string message)
    {
        message ??= string.Empty;
        var formatted = message.StartsWith('[') ? message : $"[{DateTime.Now:HH:mm:ss}] {message}";

        void Apply()
        {
            lock (_logLock)
            {
                _logEntries.AddLast(formatted);
                while (_logEntries.Count > MaxLogEntries)
                {
                    _logEntries.RemoveFirst();
                }

                LogText = string.Join(Environment.NewLine, _logEntries);
            }
        }

        if (_dispatcher.CheckAccess())
        {
            Apply();
        }
        else
        {
            _dispatcher.BeginInvoke(Apply);
        }
    }

    public void Dispose()
    {
        _statsTimer.Stop();
        ShutdownSynchronously();
    }

    private async Task ConnectSelectedAsync()
    {
        if (SelectedProfile is not null)
        {
            await ActivateProfileAsync(SelectedProfile);
        }
    }

    private async void DeleteSelectedProfile()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        var target = SelectedProfile;
        var confirm = MessageBox.Show(
            $"Удалить профиль \"{target.Name}\" ({target.EndpointDisplay})?",
            "Подтверждение удаления",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        if (IsConnected && _activeConnectedProfileId == target.Id)
        {
            await DisconnectAsync();
        }

        Profiles.Remove(target);
        SelectedProfile = Profiles.FirstOrDefault();
        PersistProfiles();
        CheckAllCommand.RaiseCanExecuteChanged();
        StateChanged?.Invoke();
        AppendLog($"Удалён профиль \"{target.Name}\".");
    }

    private void DuplicateSelectedProfile()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        var copy = SelectedProfile.Model.Clone();
        copy.Id = Guid.NewGuid();
        copy.Name = $"{SelectedProfile.Name} (копия)";
        copy.CreatedAt = DateTimeOffset.UtcNow;
        AddProfile(copy);
    }

    private async Task CheckSelectedAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        await CheckSingleItemAsync(SelectedProfile, CancellationToken.None);
        PersistProfiles();
    }

    private async Task CheckAllAsync()
    {
        if (Profiles.Count == 0)
        {
            return;
        }

        IsCheckingAll = true;
        AppendLog($"Запущена проверка {Profiles.Count} профилей...");
        try
        {
            using var semaphore = new SemaphoreSlim(5);
            var snapshot = Profiles.ToList();
            var tasks = snapshot.Select(async item =>
            {
                await semaphore.WaitAsync();
                try
                {
                    await CheckSingleItemAsync(item, CancellationToken.None);
                }
                finally
                {
                    semaphore.Release();
                }
            });

            await Task.WhenAll(tasks);
            PersistProfiles();
            AppendLog("Проверка всех профилей завершена.");
        }
        finally
        {
            IsCheckingAll = false;
        }
    }

    private async Task CheckSingleItemAsync(ProxyProfileItemViewModel item, CancellationToken ct)
    {
        item.IsChecking = true;
        item.Model.LastStatus = ProxyHealthStatus.Checking;
        CheckSelectedCommand.RaiseCanExecuteChanged();

        var result = await CheckProfileRawAsync(item.Model, ct);
        item.ApplyCheckResult(result);
        CheckSelectedCommand.RaiseCanExecuteChanged();

        var summary = result.Status switch
        {
            ProxyHealthStatus.Online => $"OK, {result.LatencyMs} мс, IP: {result.ExternalIp ?? "—"}",
            ProxyHealthStatus.AuthFailed => $"Ошибка авторизации ({result.ErrorMessage})",
            _ => $"Недоступен ({result.ErrorMessage})"
        };
        AppendLog($"Проверка \"{item.Name}\": {summary}");
    }

    private void SaveSettings()
    {
        if (LocalPort is < 1024 or > 65535)
        {
            MessageBox.Show("Локальный порт должен быть в диапазоне 1024–65535.", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (HealthCheckTimeoutSeconds is < 2 or > 60)
        {
            MessageBox.Show("Таймаут проверки должен быть от 2 до 60 секунд.", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        BypassList = BypassMatcher.NormalizeForWindowsRegistry(BypassList);

        _settings.LocalPort = LocalPort;
        _settings.BypassList = BypassList;
        _settings.MinimizeToTrayOnClose = MinimizeToTrayOnClose;
        _settings.AutoConnectLastProfile = AutoConnectLastProfile;
        _settings.StartWithWindows = StartWithWindows;
        _settings.HealthCheckUrl = HealthCheckUrl.Trim();
        _settings.HealthCheckTimeoutSeconds = HealthCheckTimeoutSeconds;

        try
        {
            _store.SaveSettings(_settings);
            _startupService.SetEnabled(StartWithWindows);

            if (IsConnected && _bridge is not null)
            {
                _bridge.UpdateBypassRules(BypassList);
                _systemProxyService.ApplyProxy("127.0.0.1", _bridge.BoundPort, BypassList);
                RefreshSystemProxySummary();
            }

            AppendLog("Настройки сохранены.");
            MessageBox.Show("Настройки успешно сохранены.", "Proxy Manager", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            AppendLog($"Ошибка сохранения настроек: {ex.Message}");
            MessageBox.Show($"Ошибка сохранения настроек:\n{ex.Message}", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void AddLocalNetworksToBypass()
    {
        BypassList = BypassMatcher.NormalizeForWindowsRegistry($"{BypassList};{AppSettings.DefaultBypassList}");
    }

    private void ForceDisableSystemProxy()
    {
        try
        {
            _systemProxyService.ForceDisableProxy();
            RefreshSystemProxySummary();
            AppendLog("Системный прокси Windows принудительно отключён.");
        }
        catch (Exception ex)
        {
            AppendLog($"Ошибка отключения системного прокси: {ex.Message}");
        }
    }

    private void ClearLog()
    {
        lock (_logLock)
        {
            _logEntries.Clear();
            LogText = string.Empty;
        }
    }

    private void LoadSettingsIntoFields(AppSettings settings)
    {
        _localPort = settings.LocalPort is >= 1024 and <= 65535 ? settings.LocalPort : 18080;
        _bypassList = string.IsNullOrWhiteSpace(settings.BypassList) ? AppSettings.DefaultBypassList : settings.BypassList;
        _minimizeToTrayOnClose = settings.MinimizeToTrayOnClose;
        _autoConnectLastProfile = settings.AutoConnectLastProfile;
        _startWithWindows = settings.StartWithWindows;
        _healthCheckUrl = string.IsNullOrWhiteSpace(settings.HealthCheckUrl) ? AppSettings.DefaultHealthCheckUrl : settings.HealthCheckUrl;
        _healthCheckTimeoutSeconds = settings.HealthCheckTimeoutSeconds is >= 2 and <= 60 ? settings.HealthCheckTimeoutSeconds : 10;
    }

    private void PersistProfiles()
    {
        try
        {
            _store.SaveProfiles(Profiles.Select(p => p.Model));
        }
        catch (Exception ex)
        {
            AppendLog($"Ошибка сохранения профилей: {ex.Message}");
        }
    }

    private void SetActiveProfileMarker(Guid? activeId)
    {
        _activeConnectedProfileId = activeId;
        foreach (var item in Profiles)
        {
            item.IsActive = activeId.HasValue && item.Id == activeId.Value;
        }
    }

    private bool FilterProfile(object obj)
    {
        if (string.IsNullOrWhiteSpace(SearchQuery))
        {
            return true;
        }

        if (obj is not ProxyProfileItemViewModel item)
        {
            return false;
        }

        var query = SearchQuery.Trim();
        return (item.Name?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
               (item.EndpointDisplay?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
               (item.ProtocolDisplay?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
               (item.Model.Username?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
               (item.Model.LastExternalIp?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private void UpdateStats()
    {
        if (_bridge is null || !IsConnected)
        {
            return;
        }

        var stats = _bridge.GetStats();
        TrafficSummary = $"Соединений: {stats.ActiveConnections} (всего {stats.TotalConnections}) | ↓ {FormatBytes(stats.TotalBytesReceived)} | ↑ {FormatBytes(stats.TotalBytesSent)}";
    }

    private void RefreshSystemProxySummary()
    {
        try
        {
            SystemProxySummary = _systemProxyService.GetCurrentSystemProxySummary();
        }
        catch
        {
            SystemProxySummary = "Статус системного прокси недоступен";
        }
    }

    private void RaiseSelectionDependentCommands()
    {
        ConnectSelectedCommand?.RaiseCanExecuteChanged();
        DeleteProfileCommand?.RaiseCanExecuteChanged();
        DuplicateProfileCommand?.RaiseCanExecuteChanged();
        CheckSelectedCommand?.RaiseCanExecuteChanged();
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} Б";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.0} КБ";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.0} МБ";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} ГБ";
    }
}
