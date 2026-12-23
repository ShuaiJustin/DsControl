using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DsControl.Contracts;
using DsControl.Core.Devices;

namespace DsControl.Desktop.ViewModels;

public sealed class DeviceConfigurationViewModel : ObservableObject
{
    private readonly IDsControlRpc _rpc;
    private readonly SessionContext _session;
    private readonly Func<DeviceDto, Task> _saved;
    private DeviceDto? _currentDevice;
    private (string Name, string Address, int Port, string Username, int DoorNumber, int TimeoutSeconds)? _savedForm;
    private Guid? _id;
    private string _name = string.Empty;
    private string _address = string.Empty;
    private int _port = 443;
    private string _username = string.Empty;
    private int _doorNumber = 1;
    private int _timeoutSeconds = 8;
    private bool _isBusy;
    private string _errorMessage = string.Empty;
    private string _statusMessage = string.Empty;
    private string? _observedCertificateSha256;
    private bool _certificateTrusted;
    private bool _testSucceeded;
    private string? _deviceModel;
    private string? _firmwareVersion;
    private int? _doorCount;
    private string? _supportedCommandsText;
    private string? _currentStateText;

    public DeviceConfigurationViewModel(
        IDsControlRpc rpc,
        SessionContext session,
        DeviceDto? device,
        Func<DeviceDto, Task> saved)
    {
        _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _saved = saved ?? throw new ArgumentNullException(nameof(saved));
        _currentDevice = device;
        if (device is not null)
        {
            _id = device.Id;
            _name = device.Name;
            if (Uri.TryCreate(device.BaseUri, UriKind.Absolute, out var uri))
            {
                _address = uri.Host;
                _port = uri.Port;
            }

            _doorNumber = device.DoorNumber;
            _username = device.Username ?? string.Empty;
            _timeoutSeconds = device.TimeoutSeconds;
            _certificateTrusted = !string.IsNullOrEmpty(device.CertificateSha256);
            _deviceModel = device.Model;
            _firmwareVersion = device.FirmwareVersion;
            _savedForm = CaptureForm();
        }

        ObserveCertificateCommand = new AsyncRelayCommand(
            ObserveCertificateAsync,
            () => CanObserveCertificate);
        TrustCertificateCommand = new AsyncRelayCommand(
            TrustCertificateAsync,
            () => CanTrustCertificate);
        TestConnectionCommand = new AsyncRelayCommand(
            TestConnectionAsync,
            () => CanTestConnection);
        ReadDeviceInformationCommand = new AsyncRelayCommand(
            ReadDeviceInformationAsync,
            () => CanReadDeviceInformation);
    }

    public Guid? Id => _id;

    public bool IsExisting => _id.HasValue;

    public string PasswordHint => IsExisting
        ? "留空将保留现有设备凭据；系统不会读取或回填原密码。"
        : "新设备必须输入密码；保存后不会在界面中保留。";

    public string Name
    {
        get => _name;
        set { if (SetProperty(ref _name, value)) NotifyFormChanged(); }
    }

    public string Address
    {
        get => _address;
        set { if (SetProperty(ref _address, value)) NotifyFormChanged(); }
    }

    public int Port
    {
        get => _port;
        set { if (SetProperty(ref _port, value)) NotifyFormChanged(); }
    }

    public string Username
    {
        get => _username;
        set { if (SetProperty(ref _username, value)) NotifyFormChanged(); }
    }

    public int DoorNumber
    {
        get => _doorNumber;
        set { if (SetProperty(ref _doorNumber, value)) NotifyFormChanged(); }
    }

    public int TimeoutSeconds
    {
        get => _timeoutSeconds;
        set { if (SetProperty(ref _timeoutSeconds, value)) NotifyFormChanged(); }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                NotifyActions();
            }
        }
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        private set => SetProperty(ref _errorMessage, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public string? ObservedCertificateSha256
    {
        get => _observedCertificateSha256;
        private set
        {
            if (SetProperty(ref _observedCertificateSha256, value))
            {
                OnPropertyChanged(nameof(CanTrustCertificate));
                NotifyActions();
            }
        }
    }

    public bool CertificateTrusted
    {
        get => _certificateTrusted;
        private set
        {
            if (SetProperty(ref _certificateTrusted, value))
            {
                OnPropertyChanged(nameof(CanTrustCertificate));
                OnPropertyChanged(nameof(CanTestConnection));
                NotifyActions();
            }
        }
    }

    public bool TestSucceeded
    {
        get => _testSucceeded;
        private set
        {
            if (SetProperty(ref _testSucceeded, value))
            {
                NotifyActions();
            }
        }
    }

    public string NextStepText
    {
        get
        {
            if (!_id.HasValue)
            {
                return "下一步：填写并保存设备信息。";
            }

            if (HasUnsavedChanges)
            {
                return "下一步：配置已修改，请先点击“保存设备”。";
            }

            if (CertificateTrusted)
            {
                if (!TestSucceeded && ObservedCertificateSha256 is null)
                {
                    return "下一步：如果服务刚刚重启，请先重新观察 HTTPS 证书，再测试设备连接。";
                }

                return TestSucceeded
                    ? "下一步：读取设备信息。"
                    : "下一步：测试设备连接。";
            }

            return string.IsNullOrEmpty(ObservedCertificateSha256)
                ? "下一步：观察设备 HTTPS 证书。"
                : "下一步：确认并信任已观察证书。";
        }
    }

    public string? DeviceModel
    {
        get => _deviceModel;
        private set => SetProperty(ref _deviceModel, value);
    }

    public string? FirmwareVersion
    {
        get => _firmwareVersion;
        private set => SetProperty(ref _firmwareVersion, value);
    }

    public int? DoorCount
    {
        get => _doorCount;
        private set => SetProperty(ref _doorCount, value);
    }

    public string? SupportedCommandsText
    {
        get => _supportedCommandsText;
        private set => SetProperty(ref _supportedCommandsText, value);
    }

    public string? CurrentStateText
    {
        get => _currentStateText;
        private set => SetProperty(ref _currentStateText, value);
    }

    public bool CanObserveCertificate =>
        !IsBusy && _session.IsAuthenticated && _id.HasValue && !HasUnsavedChanges;

    public bool CanTrustCertificate =>
        CanObserveCertificate
        && !CertificateTrusted
        && !string.IsNullOrEmpty(ObservedCertificateSha256);

    public bool CanTestConnection => CanObserveCertificate && CertificateTrusted;

    public bool CanReadDeviceInformation => CanTestConnection;

    public IAsyncRelayCommand ObserveCertificateCommand { get; }

    public IAsyncRelayCommand TrustCertificateCommand { get; }

    public IAsyncRelayCommand TestConnectionCommand { get; }

    public IAsyncRelayCommand ReadDeviceInformationCommand { get; }

    public async Task<bool> SaveAsync(string password)
    {
        if (IsBusy || !_session.IsAuthenticated)
        {
            return false;
        }

        StatusMessage = string.Empty;
        if (!TryValidate(password, out var validationError))
        {
            ErrorMessage = validationError;
            return false;
        }

        var token = _session.Token;
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        IsBusy = true;
        ErrorMessage = string.Empty;
        var submittedForm = CaptureForm();
        try
        {
            var device = await _session.InvokeAsync(token, () => _rpc.SaveDeviceAsync(
                new SaveDeviceRequest(
                    token,
                    _id,
                    submittedForm.Name,
                    "https",
                    submittedForm.Address,
                    submittedForm.Port,
                    submittedForm.Username,
                    password,
                    submittedForm.DoorNumber,
                    submittedForm.TimeoutSeconds),
                CancellationToken.None));
            var wasNew = !_id.HasValue;
            _currentDevice = device;
            _savedForm = submittedForm;
            _id = device.Id;
            OnPropertyChanged(nameof(Id));
            OnPropertyChanged(nameof(IsExisting));
            OnPropertyChanged(nameof(PasswordHint));
            CertificateTrusted = !string.IsNullOrEmpty(device.CertificateSha256);
            ObservedCertificateSha256 = null;
            TestSucceeded = false;
            DeviceModel = device.Model;
            FirmwareVersion = device.FirmwareVersion;
            ClearDeviceDetails();
            OnPropertyChanged(nameof(HasUnsavedChanges));
            StatusMessage = HasUnsavedChanges
                ? "已保存提交时的配置，当前修改尚未保存。"
                : wasNew
                    ? "设备已保存。请观察并确认服务器证书。"
                    : CertificateTrusted
                        ? "设备配置已更新。"
                        : "设备配置已更新。设备端点或证书状态已变更，请重新观察并信任证书。";
            await _saved(device);
            return true;
        }
        catch (Exception)
        {
            ErrorMessage = "保存设备失败，请检查输入或服务状态。";
            return false;
        }
        finally
        {
            IsBusy = false;
            NotifyActions();
        }
    }

    public async Task ObserveCertificateAsync()
    {
        var token = _session.Token;
        if (!CanObserveCertificate || string.IsNullOrEmpty(token) || _id is null)
        {
            return;
        }

        IsBusy = true;
        ErrorMessage = string.Empty;
        try
        {
            StatusMessage = string.Empty;
            ResetObservation();
            var observation = await _session.InvokeAsync(token, () => _rpc.ObserveCertificateAsync(
                token,
                _id.Value,
                CancellationToken.None));
            ObservedCertificateSha256 = observation.ObservedCertificateSha256;
            CertificateTrusted = observation.TrustDecision == CertificateTrustDecision.Trusted;
            StatusMessage = CertificateTrusted
                ? "观察到的证书与已信任证书一致。"
                : "已观察证书指纹，请核对后明确点击信任。";
        }
        catch (Exception)
        {
            ErrorMessage = "无法观察设备证书。此步骤不会发送设备凭据。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task TrustCertificateAsync()
    {
        var token = _session.Token;
        if (!CanTrustCertificate
            || string.IsNullOrEmpty(token)
            || _id is null
            || ObservedCertificateSha256 is null)
        {
            return;
        }

        IsBusy = true;
        ErrorMessage = string.Empty;
        try
        {
            StatusMessage = string.Empty;
            var fingerprint = ObservedCertificateSha256;
            await _session.InvokeAsync(token, () => _rpc.TrustCertificateAsync(
                new TrustCertificateRequest(
                    token,
                    _id.Value,
                    fingerprint),
                CancellationToken.None));
            CertificateTrusted = true;
            if (_currentDevice is not null)
            {
                _currentDevice = _currentDevice with { CertificateSha256 = fingerprint };
                await _saved(_currentDevice);
            }

            StatusMessage = "证书已明确设为信任。现在可以执行只读连接测试。";
        }
        catch (Exception)
        {
            ResetObservation();
            ErrorMessage = "信任证书失败，请重新观察并核对证书。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task TestConnectionAsync()
    {
        var token = _session.Token;
        if (!CanTestConnection || string.IsNullOrEmpty(token) || _id is null)
        {
            return;
        }

        IsBusy = true;
        ErrorMessage = string.Empty;
        try
        {
            StatusMessage = string.Empty;
            var response = await _session.InvokeAsync(token, () => _rpc.TestDeviceConnectionAsync(
                token,
                _id.Value,
                CancellationToken.None));
            TestSucceeded = response.Succeeded && response.NetworkState == "Online";
            if (!TestSucceeded)
            {
                ErrorMessage = FormatOperationError(response.Error, "连接测试失败。");
                return;
            }

            StatusMessage = response.LatencyMilliseconds is { } latency
                ? $"连接测试成功，延迟 {latency} ms。"
                : "连接测试成功。";
        }
        catch (Exception)
        {
            TestSucceeded = false;
            ErrorMessage = "连接测试失败。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ReadDeviceInformationAsync()
    {
        var token = _session.Token;
        if (!CanReadDeviceInformation || string.IsNullOrEmpty(token) || _id is null)
        {
            return;
        }

        IsBusy = true;
        ErrorMessage = string.Empty;
        try
        {
            StatusMessage = string.Empty;
            ClearDeviceDetails();
            var response = await _session.InvokeAsync(token, () => _rpc.ReadDeviceInformationAsync(
                token,
                _id.Value,
                CancellationToken.None));
            if (!response.Succeeded
                || response.Identity is null
                || response.Capabilities is null)
            {
                ErrorMessage = FormatOperationError(response.Error, "读取设备信息失败。");
                return;
            }

            DeviceModel = response.Identity.Model;
            FirmwareVersion = response.Identity.FirmwareVersion;
            DoorCount = response.Identity.DoorCount;
            SupportedCommandsText = string.Join(
                "、",
                response.Capabilities.Commands
                    .Order(StringComparer.Ordinal)
                    .Select(DesktopDisplayTexts.Action));
            CurrentStateText = FormatDoorStatus(response.DoorStatus);
            if (_currentDevice is not null)
            {
                _currentDevice = _currentDevice with
                {
                    Model = response.Identity.Model,
                    FirmwareVersion = response.Identity.FirmwareVersion,
                };
                await _saved(_currentDevice);
            }

            StatusMessage = "设备信息已更新。";
        }
        catch (Exception)
        {
            ErrorMessage = "读取设备信息失败。";
        }
        finally
        {
            IsBusy = false;
        }
    }


    private void ClearDeviceDetails()
    {
        DoorCount = null;
        SupportedCommandsText = null;
        CurrentStateText = null;
    }

    private void ResetObservation()
    {
        ObservedCertificateSha256 = null;
        CertificateTrusted = false;
        TestSucceeded = false;
        ClearDeviceDetails();
    }

    private string FormatOperationError(string? error, string fallback)
    {
        if (error is "CERTIFICATE_OBSERVATION_REQUIRED" or "CERTIFICATE_OBSERVATION_MISMATCH" or "CERTIFICATE_NOT_TRUSTED")
        {
            ResetObservation();
            return $"{fallback}请重新观察并核对设备证书。";
        }

        var mapped = DesktopDisplayTexts.SafeError(error);
        if (string.IsNullOrWhiteSpace(mapped))
        {
            return fallback;
        }

        var baseText = fallback.TrimEnd('。', '.', ' ');
        return $"{baseText}：{mapped}。";
    }

    private static string FormatDoorStatus(DoorStatus? status)
    {
        if (status is null)
        {
            return "状态不可用";
        }

        var mode = status.Mode switch
        {
            DoorMode.Normal => "常闭（授权通行）",
            DoorMode.RemainOpen => "常开（门保持开启）",
            DoorMode.RemainClosed => "锁闭（禁止通行）",
            _ => "未知",
        };
        var magnetic = status.Magnetic switch
        {
            MagneticState.Open => "门已打开",
            MagneticState.Closed => "门已关闭",
            _ => "门磁未知"
        };
        return $"{mode} / {magnetic}";
    }

    private bool TryValidate(string password, out string error)
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Trim().Length > 128)
        {
            error = "请输入有效的设备名称。";
            return false;
        }

        if (Port is < 1 or > 65_535)
        {
            error = "端口必须在 1 到 65535 之间。";
            return false;
        }

        var host = Address.Trim();
        if (host.Length == 0
            || host.IndexOfAny(['@', '/', '\\', '?', '#']) >= 0
            || (IPAddress.TryParse(host, out _) is false
                && Uri.CheckHostName(host) != UriHostNameType.Dns))
        {
            error = "请输入不含协议和路径的有效设备地址。";
            return false;
        }

        if (string.IsNullOrWhiteSpace(Username) || Username.Trim().Length > 128)
        {
            error = "请输入有效的设备用户名。";
            return false;
        }

        if (DoorNumber < 1)
        {
            error = "门编号必须大于 0。";
            return false;
        }

        if (TimeoutSeconds is < 2 or > 30)
        {
            error = "超时时间必须在 2 到 30 秒之间。";
            return false;
        }

        if (!IsExisting && string.IsNullOrWhiteSpace(password))
        {
            error = "新设备必须输入密码。";
            return false;
        }

        if (password.Length > 255 || (password.Length > 0 && string.IsNullOrWhiteSpace(password)))
        {
            error = "设备密码无效。";
            return false;
        }

        error = string.Empty;
        return true;
    }

    public bool HasUnsavedChanges => _savedForm is { } saved && saved != CaptureForm();

    private (string Name, string Address, int Port, string Username, int DoorNumber, int TimeoutSeconds) CaptureForm() =>
        (Name.Trim(), Address.Trim().ToLowerInvariant(), Port, Username.Trim(), DoorNumber, TimeoutSeconds);

    private void NotifyFormChanged()
    {
        StatusMessage = string.Empty;
        OnPropertyChanged(nameof(HasUnsavedChanges));
        NotifyActions();
    }

    private void NotifyActions()
    {
        OnPropertyChanged(nameof(NextStepText));
        OnPropertyChanged(nameof(CanObserveCertificate));
        OnPropertyChanged(nameof(CanTrustCertificate));
        OnPropertyChanged(nameof(CanTestConnection));
        OnPropertyChanged(nameof(CanReadDeviceInformation));
        ObserveCertificateCommand?.NotifyCanExecuteChanged();
        TrustCertificateCommand?.NotifyCanExecuteChanged();
        TestConnectionCommand?.NotifyCanExecuteChanged();
        ReadDeviceInformationCommand?.NotifyCanExecuteChanged();
    }
}
