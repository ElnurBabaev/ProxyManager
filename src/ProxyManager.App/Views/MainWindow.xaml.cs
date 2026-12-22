using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using ProxyManager.App.ViewModels;

namespace ProxyManager.App.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private bool _allowClose;

    public MainWindow(MainViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = _viewModel;
    }

    public event Action? HiddenToTray;
    public event Action? CloseExitRequested;

    public void AllowClose() => _allowClose = true;

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            if (_viewModel.MinimizeToTrayOnClose)
            {
                e.Cancel = true;
                Hide();
                HiddenToTray?.Invoke();
                return;
            }

            CloseExitRequested?.Invoke();
        }

        base.OnClosing(e);
    }

    private void AddProfile_Click(object sender, RoutedEventArgs e)
    {
        var editor = new ProfileEditorWindow(
            existingProfile: null,
            checkHandler: _viewModel.CheckProfileRawAsync)
        {
            Owner = this
        };

        if (editor.ShowDialog() == true && editor.ResultProfile is not null)
        {
            _viewModel.AddProfile(editor.ResultProfile);
        }
    }

    private void EditProfile_Click(object sender, RoutedEventArgs e)
    {
        var selected = _viewModel.SelectedProfile;
        if (selected is null)
        {
            return;
        }

        var editor = new ProfileEditorWindow(
            existingProfile: selected.Model.Clone(),
            checkHandler: _viewModel.CheckProfileRawAsync)
        {
            Owner = this
        };

        if (editor.ShowDialog() == true && editor.ResultProfile is not null)
        {
            _viewModel.UpdateProfile(selected, editor.ResultProfile);
        }
    }

    private async void ProfilesGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel.SelectedProfile is not null)
        {
            await _viewModel.ActivateProfileAsync(_viewModel.SelectedProfile);
        }
    }

    private void ImportExport_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ImportExportWindow(
            () => _viewModel.GetAllProfileModels(),
            imported => _viewModel.AddImportedProfiles(imported))
        {
            Owner = this
        };

        dialog.ShowDialog();
    }

    private void CopyLog_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_viewModel.LogText))
        {
            Clipboard.SetText(_viewModel.LogText);
        }
    }
}
