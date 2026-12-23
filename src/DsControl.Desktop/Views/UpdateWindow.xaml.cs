using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using DsControl.Desktop.Updates;

namespace DsControl.Desktop.Views;

public partial class UpdateWindow : Window
{
    private readonly UpdateFeed _feed;
    private readonly Func<Task<bool>> _confirmClose;
    private readonly CancellationTokenSource _closed = new();
    private UpdateRelease? _release;
    private string? _path;
    private bool _busy;
    internal PendingInstall? Install { get; private set; }

    internal UpdateWindow(UpdateFeed feed, Func<Task<bool>> confirmClose)
    {
        InitializeComponent();
        _feed = feed;
        _confirmClose = confirmClose;
        Current.Text = $"当前版本 v{UpdateFeed.Current}   ·   GitHub Releases";
        ContentRendered += OnRendered;
        Closed += (_, _) => _closed.Cancel();
    }

    private async void OnRendered(object? sender, EventArgs e)
    {
        ContentRendered -= OnRendered;
        await AdvanceAsync();
    }

    private void Dismiss_Click(object sender, RoutedEventArgs e) => Close();

    private async void Action_Click(object sender, RoutedEventArgs e) => await AdvanceAsync();

    private async Task AdvanceAsync()
    {
        if (_busy || _closed.IsCancellationRequested) return;
        _busy = true;
        var token = _closed.Token;
        Action.Visibility = Visibility.Collapsed;
        Dismiss.Content = "取消";
        Progress.Visibility = Visibility.Visible;
        Progress.IsIndeterminate = true;
        var action = "重新检查";
        try
        {
            if (_release is null)
            {
                Status.Text = "正在连接 GitHub Releases…";
                _release = await _feed.CheckAsync(UpdateFeed.Current, token);
                if (_release is null)
                {
                    Heading.Text = "已是最新版本";
                    Status.Text = "当前没有更高版本的稳定版。";
                    action = "";
                    return;
                }
                Heading.Text = $"发现新版本 v{_release.Version}";
                Notes.Text = _release.Notes;
                Details.Visibility = Visibility.Visible;
                Status.Text = $"完整安装包 {_release.Size / 1048576d:F1} MB。";
                if (_release.Delta is { } patch && patch.From == UpdateFeed.Current.ToString(3))
                    Status.Text += $"已安装程序匹配时优先下载 {patch.Size / 1048576d:F1} MB 增量包，失败时自动下载完整包。";
                action = "下载更新";
                return;
            }
            if (_path is null)
            {
                Progress.IsIndeterminate = false;
                Progress.Value = 0;
                action = "重试下载";
                var status = new Progress<string>(text => { if (_busy && !token.IsCancellationRequested) Status.Text = text; });
                var progress = new Progress<double>(value => Progress.Value = value);
                _path = await UpdateDownload.ForUser(_feed).PrepareAsync(_release, status, progress, token);
                token.ThrowIfCancellationRequested();
                Heading.Text = $"v{_release.Version} 已校验";
                Status.Text = "请先保存工作、完成数据备份。安装将退出客户端，配套升级后台服务，可能需要 Windows 管理员授权。安装完成后请重新打开软件。";
                BackupConfirmed.Visibility = Visibility.Visible;
                action = "退出并安装";
                return;
            }

            action = "退出并安装";
            if (BackupConfirmed.IsChecked != true)
            {
                Status.Text = "请先备份数据，并勾选下方确认项。可稍后重新打开“检查更新”继续。";
                return;
            }
            Status.Text = "正在复核安装包…";
            var install = await PendingInstall.VerifyAsync(_path, _release, token);
            try
            {
                if (token.IsCancellationRequested || !await _confirmClose() || token.IsCancellationRequested)
                {
                    Status.Text = "已暂缓安装。请等待当前操作完成。若正在配置设备，请先保存并离开设备配置页，再检查更新。";
                    return;
                }
                Install = install;
                DialogResult = true;
            }
            finally
            {
                if (Install is null) install.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
            Status.Text = "连接或下载超时，请稍后重试。";
        }
        catch (Exception ex)
        {
            Status.Text = ex switch
            {
                InvalidDataException or CryptographicException or JsonException or FormatException =>
                    "更新信息或文件校验失败，已阻止安装。请重新检查。",
                IOException or UnauthorizedAccessException => "无法读写更新文件。请检查磁盘空间与目录权限后重试。",
                _ => "无法获取更新，请检查网络及 GitHub Releases 是否可用后重试。"
            };
            if (_path is not null)
            {
                _path = null;
                BackupConfirmed.Visibility = Visibility.Collapsed;
                BackupConfirmed.IsChecked = false;
                action = "重新下载";
            }
        }
        finally
        {
            _busy = false;
            Progress.Visibility = Visibility.Collapsed;
            Action.Content = action;
            Action.Visibility = action == "" ? Visibility.Collapsed : Visibility.Visible;
            Dismiss.Content = _path is null ? "关闭" : "稍后安装";
        }
    }
}
