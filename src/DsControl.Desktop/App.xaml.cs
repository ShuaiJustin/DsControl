using System.Windows;
using DsControl.Desktop.Services;
using DsControl.Desktop.ViewModels;
using DsControl.Desktop.Updates;

namespace DsControl.Desktop;

public partial class App : Application
{
    private const string InstanceName = "DsControl.Desktop";

    private ShellViewModel? _shell;
    private SingleInstanceCoordinator? _singleInstance;
    internal PendingInstall? PendingUpdate { get; set; }

    protected override async void OnStartup(StartupEventArgs e)
    {
        _singleInstance = new SingleInstanceCoordinator(InstanceName);
        if (!_singleInstance.IsPrimary)
        {
            try
            {
                _singleInstance.SignalPrimary();
            }
            finally
            {
                Shutdown();
            }

            return;
        }

        base.OnStartup(e);
        _shell = new ShellViewModel(
            new DsControlRpcConnectionFactory(),
            new WpfConfirmationService(),
            fileSave: new WpfFileSaveService());
        var window = new MainWindow(_shell);
        MainWindow = window;
        window.Show();
        _ = window.CheckOnStartupAsync();
        _singleInstance.StartListening(() =>
            Dispatcher.BeginInvoke(ActivateMainWindow));
        await _shell.InitializeAsync(CancellationToken.None);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _shell?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _singleInstance?.Dispose();
        base.OnExit(e);
        if (PendingUpdate is { } update)
        {
            using (update)
            {
                try { update.Start(); }
                catch (Exception)
                {
                    MessageBox.Show("无法启动 Windows 安装程序。请重新打开客户端，在“检查更新”中重试。",
                        "软件更新", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }
    }

    private void ActivateMainWindow()
    {
        if (MainWindow is null)
        {
            return;
        }

        if (MainWindow.WindowState == WindowState.Minimized)
        {
            MainWindow.WindowState = WindowState.Normal;
        }

        MainWindow.Show();
        MainWindow.Activate();
        MainWindow.Topmost = true;
        MainWindow.Topmost = false;
        MainWindow.Focus();
    }
}
