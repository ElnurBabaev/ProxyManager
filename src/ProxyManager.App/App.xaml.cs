using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using ProxyManager.App.Services;
using ProxyManager.App.ViewModels;
using ProxyManager.App.Views;
using ProxyManager.Core.Storage;

namespace ProxyManager.App;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\ProxyManager_SingleInstance_Mutex";

    private Mutex? _singleInstanceMutex;
    private MainViewModel? _mainViewModel;
    private MainWindow? _mainWindow;
    private TrayIconService? _trayIconService;
    private bool _isShuttingDown;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            MessageBox.Show(
                "Proxy Manager уже запущен. Проверьте значок в системном трее.",
                "Proxy Manager",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        SessionEnding += OnSessionEnding;

        var dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ProxyManager");

        var protector = new DpapiSecretProtector();
        var store = new ProxyProfileStore(dataDir, protector);
        var systemProxyService = new WindowsSystemProxyService(store);
        var startupService = new WindowsStartupService();

        _mainViewModel = new MainViewModel(store, systemProxyService, startupService);
        _mainWindow = new MainWindow(_mainViewModel);
        MainWindow = _mainWindow;

        _trayIconService = new TrayIconService();
        _trayIconService.OpenRequested += () => Dispatcher.Invoke(() => _mainWindow.ShowFromTray());
        _trayIconService.SwitchProfileRequested += id => Dispatcher.Invoke(async () =>
        {
            if (_mainViewModel is not null)
            {
                await _mainViewModel.ActivateProfileByIdAsync(id);
            }
        });
        _trayIconService.DisconnectRequested += () => Dispatcher.Invoke(async () =>
        {
            if (_mainViewModel is not null)
            {
                await _mainViewModel.DisconnectAsync();
            }
        });
        _trayIconService.ExitRequested += () => Dispatcher.Invoke(ExitApplication);

        _mainViewModel.StateChanged += UpdateTrayState;
        _mainWindow.HiddenToTray += () =>
        {
            _trayIconService?.ShowBalloon(
                "Proxy Manager",
                "Приложение продолжает работать в системном трее.");
        };
        _mainWindow.CloseExitRequested += ExitApplication;

        UpdateTrayState();

        var startMinimized = e.Args.Any(arg =>
            arg.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        if (!startMinimized)
        {
            _mainWindow.Show();
        }

        await _mainViewModel.InitializeStartupAsync();
        UpdateTrayState();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        CleanupResources();
        base.OnExit(e);
    }

    private void UpdateTrayState()
    {
        if (_trayIconService is null || _mainViewModel is null)
        {
            return;
        }

        _trayIconService.UpdateState(
            _mainViewModel.IsConnected,
            _mainViewModel.ActiveProfile?.Name,
            _mainViewModel.LocalPort,
            _mainViewModel.GetAllProfileModels(),
            _mainViewModel.ActiveConnectedProfileId);
    }

    private void ExitApplication()
    {
        if (_isShuttingDown)
        {
            return;
        }

        _isShuttingDown = true;
        CleanupResources();
        Shutdown();
    }

    private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e)
    {
        _isShuttingDown = true;
        CleanupResources();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _mainViewModel?.ShutdownSynchronously();
        var logPath = TryWriteCrashLog("DispatcherUnhandledException", e.Exception);
        var details = e.Exception.InnerException is not null
            ? $"{e.Exception.GetType().Name}: {e.Exception.Message}\nВнутренняя ошибка: {e.Exception.InnerException.GetType().Name}: {e.Exception.InnerException.Message}"
            : $"{e.Exception.GetType().Name}: {e.Exception.Message}";
        var logHint = logPath is not null ? $"\n\nПодробности записаны в:\n{logPath}" : string.Empty;

        MessageBox.Show(
            $"Произошла критическая ошибка:\n{details}{logHint}\n\nСистемный прокси Windows восстановлен.",
            "Proxy Manager",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
        ExitApplication();
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        _mainViewModel?.ShutdownSynchronously();
        if (e.ExceptionObject is Exception ex)
        {
            TryWriteCrashLog("DomainUnhandledException", ex);
        }
    }

    private static string? TryWriteCrashLog(string source, Exception exception)
    {
        try
        {
            var dataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ProxyManager");
            Directory.CreateDirectory(dataDir);
            var logPath = Path.Combine(dataDir, "crash.log");
            var entry = $"=== {DateTimeOffset.Now:O} [{source}] ==={Environment.NewLine}{exception}{Environment.NewLine}{Environment.NewLine}";
            File.AppendAllText(logPath, entry);
            return logPath;
        }
        catch
        {
            return null;
        }
    }

    private void CleanupResources()
    {
        if (_mainWindow is not null)
        {
            _mainWindow.AllowClose();
        }

        if (_mainViewModel is not null)
        {
            _mainViewModel.StateChanged -= UpdateTrayState;
            _mainViewModel.Dispose();
            _mainViewModel = null;
        }

        if (_trayIconService is not null)
        {
            _trayIconService.Dispose();
            _trayIconService = null;
        }

        if (_singleInstanceMutex is not null)
        {
            try
            {
                _singleInstanceMutex.ReleaseMutex();
            }
            catch
            {
                // Ignore if mutex was not owned.
            }
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
        }
    }
}
