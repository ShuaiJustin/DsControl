using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using DsControl.Desktop.ViewModels;
using DsControl.Desktop.Updates;

namespace DsControl.Desktop;

public partial class MainWindow : Window
{
    private bool _closeConfirmed;
    private readonly UpdateFeed _updates = new();
    private readonly CancellationTokenSource _closed = new();

    public MainWindow(ShellViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        Closing += Window_Closing;
        Closed += (_, _) => _closed.Cancel();
    }

    private ShellViewModel? Shell => DataContext as ShellViewModel;

    internal async Task CheckOnStartupAsync()
    {
        try
        {
            var release = await _updates.CheckAsync(UpdateFeed.Current, _closed.Token);
            if (release is not null && !_closed.IsCancellationRequested)
            {
                UpdateButton.Content = $"发现新版 v{release.Version}";
                UpdateButton.ToolTip = "查看更新说明和下载选项";
            }
        }
        catch (Exception)
        {
            // Offline operation is normal. A manual check reports failures and allows retry.
        }
    }

    private void Update_Click(object sender, RoutedEventArgs e)
    {
        if (Shell is not { } shell || Application.Current is not App app) return;
        var dialog = new Views.UpdateWindow(_updates, shell.ConfirmUpdateAsync) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Install is not { } install) return;
        app.PendingUpdate = install;
        _closeConfirmed = true;
        Close();
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            ToggleMaximized();
            return;
        }

        if (WindowState == WindowState.Normal)
        {
            DragMove();
        }
    }

    private void Backup_Click(object sender, RoutedEventArgs e)
    {
        if (Shell is not { ActiveRpc: { } rpc } shell || shell.Session.Token is not { } token) return;
        var window = new Views.BackupWindow(rpc, shell.Session, token) { Owner = this };
        window.ShowDialog();
        if (window.RecoveryRequired)
        {
            const string message = "数据库状态无法确认，服务已停止处理业务和本机计划。请保留数据及备份目录，联系管理员人工核验恢复。";
            if (shell.CurrentViewModel is LoginViewModel blocked) blocked.SetNotice(message);
            MessageBox.Show(this, message, "需要人工恢复", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        else if (window.Restored)
        {
            if (shell.CurrentViewModel is LoginViewModel login)
                login.SetNotice("数据库已恢复，请使用备份中的管理员账号重新登录。");
            MessageBox.Show(this, "已恢复数据库。请使用备份中的管理员账号重新登录，并核对设备、凭据和计划。",
                "恢复成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximized();

    private async void Close_Click(object sender, RoutedEventArgs e) => await TryCloseAsync();

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_closeConfirmed || Shell is null)
        {
            return;
        }

        // System-initiated closes (shutdown, logoff) cannot wait for a dialog; only the
        // user-initiated path runs the unsaved-changes confirmation.
        if (!Environment.HasShutdownStarted)
        {
            e.Cancel = true;
            _ = TryCloseAsync();
        }
    }

    private async Task TryCloseAsync()
    {
        if (Shell is not null && !await Shell.ConfirmCloseAsync())
        {
            return;
        }

        _closeConfirmed = true;
        Close();
    }

    private void ToggleMaximized() =>
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
}
