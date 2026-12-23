using CommunityToolkit.Mvvm.ComponentModel;
using DsControl.Contracts;

namespace DsControl.Desktop.ViewModels;

public sealed class LoginViewModel : ObservableObject
{
    private readonly IDsControlRpc _rpc;
    private readonly SessionContext _session;
    private readonly Func<Task> _authenticated;
    private readonly Func<string?> _readBootstrapToken;
    private string _username = string.Empty;
    private string _errorMessage = string.Empty;
    private bool _isBusy;
    private bool _secureInputPresent;

    public LoginViewModel(
        IDsControlRpc rpc,
        SessionContext session,
        bool administratorExists,
        Func<Task> authenticated,
        Func<string?>? readBootstrapToken = null)
    {
        _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _authenticated = authenticated ?? throw new ArgumentNullException(nameof(authenticated));
        _readBootstrapToken = readBootstrapToken ?? (() => BootstrapTokenFile.TryRead());
        IsCreateAdministrator = !administratorExists;
        IsBootstrapTokenMissing = IsCreateAdministrator && string.IsNullOrWhiteSpace(_readBootstrapToken());
    }

    public bool IsCreateAdministrator { get; }

    public bool IsBootstrapTokenMissing { get; }

    public string Title => IsCreateAdministrator ? "创建首位管理员" : "管理员登录";

    public string Subtitle => IsCreateAdministrator
        ? (IsBootstrapTokenMissing
            ? "未检测到管理员初始化凭据：请关闭本应用，右键选择“以管理员身份运行”后再创建首位管理员。"
            : "首次使用需以管理员身份运行本应用，并创建本机管理员账户。")
        : "登录后管理门禁设备与手动控制。";

    public string SubmitText => IsBusy
        ? (IsCreateAdministrator ? "创建中…" : "登录中…")
        : (IsCreateAdministrator ? "创建并登录" : "登录");

    public string Username
    {
        get => _username;
        set
        {
            if (SetProperty(ref _username, value))
            {
                OnPropertyChanged(nameof(CanSubmit));
            }
        }
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        private set => SetProperty(ref _errorMessage, value);
    }

    internal void SetNotice(string message)
    {
        if (!string.IsNullOrWhiteSpace(message))
        {
            ErrorMessage = message;
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(CanSubmit));
                OnPropertyChanged(nameof(SubmitText));
            }
        }
    }

    public bool CanSubmit =>
        !IsBusy && !string.IsNullOrWhiteSpace(Username) && _secureInputPresent;

    public void SetSecureInputPresent(bool present)
    {
        if (_secureInputPresent == present)
        {
            return;
        }

        _secureInputPresent = present;
        OnPropertyChanged(nameof(CanSubmit));
    }

    public async Task<bool> SubmitAsync(string password)
    {
        SetSecureInputPresent(!string.IsNullOrWhiteSpace(password));
        if (IsBusy)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(Username) || string.IsNullOrWhiteSpace(password))
        {
            ErrorMessage = "请输入用户名和密码。";
            return false;
        }

        IsBusy = true;
        ErrorMessage = string.Empty;
        try
        {
            var response = IsCreateAdministrator
                ? await _rpc.CreateAdministratorAsync(
                    new CreateAdministratorRequest(
                        Username.Trim(),
                        password,
                        _readBootstrapToken()),
                    CancellationToken.None)
                : await _rpc.LoginAsync(
                    new LoginRequest(Username.Trim(), password),
                    CancellationToken.None);
            if (!response.Succeeded || string.IsNullOrWhiteSpace(response.SessionToken))
            {
                ErrorMessage = MapAuthenticationError(response.Error);
                return false;
            }

            _session.Set(response.SessionToken, response.ExpiresAt);
            await _authenticated();
            return true;
        }
        catch (Exception)
        {
            _session.Clear();
            ErrorMessage = "无法连接到本机门禁服务，请稍后重试。";
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private string MapAuthenticationError(string? error) => error switch
    {
        "ADMINISTRATOR_EXISTS" => "管理员已创建，请返回登录。",
        "BOOTSTRAP_TOKEN_REQUIRED" =>
            "首次初始化需要管理员权限：请关闭本应用，右键选择“以管理员身份运行”后重试。",
        "INVALID_CREDENTIALS" => "用户名或密码错误。",
        _ => IsCreateAdministrator ? "创建管理员失败。" : "登录失败。",
    };
}
