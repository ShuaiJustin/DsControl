using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using DsControl.Contracts;
using DsControl.Core.Backup;
using DsControl.Desktop.ViewModels;
using StreamJsonRpc;

namespace DsControl.Desktop.Views;

public partial class BackupWindow : Window
{
    private readonly IDsControlRpc _rpc;
    private readonly SessionContext _session;
    private readonly string _token;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _busy;
    private bool _writing;

    public BackupWindow(IDsControlRpc rpc, SessionContext session, string token)
    {
        InitializeComponent();
        _rpc = rpc;
        _session = session;
        _token = token;
        Loaded += Reload_Click;
        _session.PropertyChanged += SessionChanged;
        Closing += (_, e) => e.Cancel = _writing && _session.Token == _token;
        Closed += (_, _) =>
        {
            _session.PropertyChanged -= SessionChanged;
            Password.Clear();
            _lifetime.Cancel();
            _lifetime.Dispose();
        };
    }

    public bool Restored { get; private set; }
    public bool RecoveryRequired { get; private set; }

    private void SessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_session.Token != _token) Close();
    }

    private void Selection_Changed(object sender, SelectionChangedEventArgs e)
    {
        Password.Clear();
        Confirmation.Clear();
        RestoreButton.IsEnabled = !_busy && Copies.SelectedItem is BackupRow;
    }

    private async void Reload_Click(object sender, RoutedEventArgs e) =>
        await RunAsync("正在读取备份…", false, () => LoadAsync(null));

    private async void Create_Click(object sender, RoutedEventArgs e) =>
        await RunAsync("正在创建并验证备份…", true, async () =>
        {
            var copy = await _session.InvokeAsync(_token, () => _rpc.CreateBackupAsync(_token, _lifetime.Token));
            try { await LoadAsync(copy.FileName); }
            catch (Exception) { Status.Text = "备份已创建，列表刷新失败。请点击刷新。"; }
        });

    private async Task LoadAsync(string? created)
    {
        var files = await _session.InvokeAsync(_token, () => _rpc.ListBackupsAsync(_token, _lifetime.Token));
        if (_lifetime.IsCancellationRequested) return;
        Copies.ItemsSource = files.Select(file => new BackupRow(file)).ToArray();
        Status.Text = created is not null ? $"已创建并验证 {created}" :
            files.Count == 0 ? "暂无备份，可点击“立即备份”。" : "选择一份备份后，填写下方信息即可恢复。";
    }

    private async void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || Copies.SelectedItem is not BackupRow row) return;
        if (Confirmation.Text != "恢复" || string.IsNullOrWhiteSpace(Username.Text) || Password.SecurePassword.Length == 0)
        {
            Status.Text = "请填写当前管理员账号和密码，并输入“恢复”。";
            return;
        }
        var request = new RestoreBackupRequest(_token, row.FileName, Username.Text.Trim(), Password.Password, Confirmation.Text);
        Password.Clear();
        Confirmation.Clear();
        await RunAsync("正在等待当前操作结束并验证备份，请勿退出…", true, async () =>
        {
            await _session.InvokeAsync(_token, () => _rpc.RestoreBackupAsync(request, _lifetime.Token));
            Restored = true;
            _session.NotifyExpired();
        });
    }

    private async Task RunAsync(string message, bool writing, Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        _writing = writing;
        DismissButton.IsEnabled = !writing;
        CreateButton.IsEnabled = ReloadButton.IsEnabled = RestoreButton.IsEnabled = Copies.IsEnabled = false;
        Username.IsEnabled = Password.IsEnabled = Confirmation.IsEnabled = false;
        Status.Text = message;
        try { await action(); }
        catch (RemoteInvocationException ex) when (ex.ErrorCode == 1013)
        {
            RecoveryRequired = true;
            _session.NotifyExpired();
        }
        catch (RemoteInvocationException ex) when (ex.ErrorCode == 1012)
        {
            Status.Text = "当前管理员身份验证失败，请检查账号、密码或锁定状态。";
        }
        catch (RemoteInvocationException ex) when (ex.ErrorCode == 1011)
        {
            Status.Text = "服务正在恢复数据库，请稍后重新登录。";
        }
        catch (RemoteInvocationException ex) when (ex.ErrorCode == 1010)
        {
            Status.Text = "无法完成操作，请检查备份完整性、磁盘空间和服务权限。";
        }
        catch (Exception)
        {
            Status.Text = "未能确认操作结果。请检查服务连接和版本，重新登录后核对记录。";
        }
        finally
        {
            _busy = _writing = false;
            DismissButton.IsEnabled = CreateButton.IsEnabled = ReloadButton.IsEnabled = Copies.IsEnabled = true;
            Username.IsEnabled = Password.IsEnabled = Confirmation.IsEnabled = true;
            RestoreButton.IsEnabled = Copies.SelectedItem is BackupRow;
        }
    }

    private void Dismiss_Click(object sender, RoutedEventArgs e) => Close();

    private sealed record BackupRow(BackupInfo File)
    {
        public string FileName => File.FileName;
        public string Created => File.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        public string Size => $"{File.SizeBytes / 1024d:N1} KB";
        public string Reason => File.Reason switch
        {
            BackupReason.Daily => "每日",
            BackupReason.Manual => "手动",
            BackupReason.PreMigration => "升级前",
            BackupReason.PreRestore => "恢复前",
            _ => "其他"
        };
    }
}
