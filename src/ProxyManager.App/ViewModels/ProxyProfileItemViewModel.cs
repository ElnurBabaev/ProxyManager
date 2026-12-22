using System;
using ProxyManager.Core.Models;

namespace ProxyManager.App.ViewModels;

public sealed class ProxyProfileItemViewModel : ObservableObject
{
    private bool _isActive;
    private bool _isChecking;
    private string? _lastCheckError;

    public ProxyProfileItemViewModel(ProxyProfile model)
    {
        Model = model ?? throw new ArgumentNullException(nameof(model));
    }

    public ProxyProfile Model { get; }

    public Guid Id => Model.Id;

    public string Name
    {
        get => Model.Name;
        set
        {
            if (Model.Name != value)
            {
                Model.Name = value;
                OnPropertyChanged();
            }
        }
    }

    public ProxyProtocol Protocol
    {
        get => Model.Protocol;
        set
        {
            if (Model.Protocol != value)
            {
                Model.Protocol = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ProtocolDisplay));
            }
        }
    }

    public string ProtocolDisplay => Model.Protocol.ToString().ToUpperInvariant();

    public string EndpointDisplay => Model.DisplayEndpoint;

    public string AuthDisplay => string.IsNullOrEmpty(Model.Username)
        ? "Без пароля"
        : string.IsNullOrEmpty(Model.Password)
            ? Model.Username
            : $"{Model.Username} (••••)";

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (SetProperty(ref _isActive, value))
            {
                OnPropertyChanged(nameof(ActiveBadge));
            }
        }
    }

    public string ActiveBadge => IsActive ? "● Активен" : "";

    public bool IsChecking
    {
        get => _isChecking;
        set
        {
            if (SetProperty(ref _isChecking, value))
            {
                OnPropertyChanged(nameof(StatusDisplay));
            }
        }
    }

    public string StatusDisplay
    {
        get
        {
            if (IsChecking || Model.LastStatus == ProxyHealthStatus.Checking)
            {
                return "Проверка...";
            }

            return Model.LastStatus switch
            {
                ProxyHealthStatus.Online => Model.LastLatencyMs.HasValue
                    ? $"OK ({Model.LastLatencyMs} мс)"
                    : "OK",
                ProxyHealthStatus.AuthFailed => "Ошибка пароля",
                ProxyHealthStatus.Unreachable => "Недоступен",
                _ => "Не проверялся"
            };
        }
    }

    public string ExternalIpDisplay => string.IsNullOrWhiteSpace(Model.LastExternalIp) ? "—" : Model.LastExternalIp;

    public string? LastCheckError
    {
        get => _lastCheckError;
        set => SetProperty(ref _lastCheckError, value);
    }

    public ProxyHealthStatus Status => Model.LastStatus;

    public void RefreshFromModel()
    {
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Protocol));
        OnPropertyChanged(nameof(ProtocolDisplay));
        OnPropertyChanged(nameof(EndpointDisplay));
        OnPropertyChanged(nameof(AuthDisplay));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(StatusDisplay));
        OnPropertyChanged(nameof(ExternalIpDisplay));
    }

    public void ApplyCheckResult(ProxyCheckResult result)
    {
        Model.LastStatus = result.Status;
        Model.LastCheckedAt = result.CheckedAt;
        Model.LastLatencyMs = result.LatencyMs;
        if (!string.IsNullOrEmpty(result.ExternalIp))
        {
            Model.LastExternalIp = result.ExternalIp;
        }
        LastCheckError = result.ErrorMessage;
        IsChecking = false;
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(StatusDisplay));
        OnPropertyChanged(nameof(ExternalIpDisplay));
    }
}
