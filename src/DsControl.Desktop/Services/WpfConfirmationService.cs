using System.Windows;
using DsControl.Contracts;
using DsControl.Core.Devices;

namespace DsControl.Desktop.Services;

public sealed class WpfConfirmationService : IConfirmationService
{
    public Task<bool> ConfirmDoorStateChangeAsync(
        DeviceDto device,
        DoorCommand command,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var impact = command switch
        {
            DoorCommand.AlwaysOpen => "常开（门锁保持开启）",
            DoorCommand.AlwaysClosed => "锁闭禁行（禁止普通刷卡/刷脸通行）",
            _ => throw new ArgumentOutOfRangeException(nameof(command)),
        };
        var message =
            $"设备：{device.Name}{Environment.NewLine}" +
            $"门编号：{device.DoorNumber}{Environment.NewLine}" +
            $"目标状态：{impact}{Environment.NewLine}{Environment.NewLine}" +
            "该状态会持续生效，是否确认执行？";
        var owner = Application.Current?.MainWindow;
        var result = owner is null
            ? MessageBox.Show(message, "确认门状态变更", MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No)
            : MessageBox.Show(owner, message, "确认门状态变更", MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No);
        return Task.FromResult(result == MessageBoxResult.Yes);
    }

    public Task<bool> ConfirmScheduleSyncAsync(
        ScheduleDto schedule,
        bool adoptionRequired,
        CancellationToken cancellationToken,
        string? deviceName = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var deviceDisplay = string.IsNullOrWhiteSpace(deviceName)
            ? schedule.DeviceId.ToString()
            : deviceName;
        var message = adoptionRequired
            ? $"计划：{schedule.Name}{Environment.NewLine}" +
              $"设备：{deviceDisplay}{Environment.NewLine}" +
              $"门：{schedule.DoorNumber}{Environment.NewLine}{Environment.NewLine}" +
              "接管可能替换当前门绑定或覆盖已有的周计划、节假日和节假日组，也可能影响共用这些资源的其他模板。确认已核对影响并继续接管？"
            : $"计划：{schedule.Name}{Environment.NewLine}" +
              $"设备：{deviceDisplay}{Environment.NewLine}" +
              $"门：{schedule.DoorNumber}{Environment.NewLine}{Environment.NewLine}" +
              "将把计划写入设备并执行回读校验。常闭及未覆盖时段允许授权刷卡/刷脸；锁闭禁行时段禁止普通认证通行。是否继续？";
        return Task.FromResult(Show(message, "确认同步设备计划") == MessageBoxResult.Yes);
    }

    public Task<bool> ConfirmLocalScheduleActivationAsync(
        ScheduleDto schedule,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var message =
            $"计划：{schedule.Name}{Environment.NewLine}{Environment.NewLine}" +
            "本机计划仅在 DsControl 后台服务运行时执行。常闭时段允许授权刷卡/刷脸临时开门后锁回；锁闭禁行时段禁止普通认证通行。是否启用？";
        return Task.FromResult(Show(message, "确认启用本机计划") == MessageBoxResult.Yes);
    }

    public Task<bool> ConfirmScheduleDeleteAsync(
        ScheduleDto schedule,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var message =
            $"计划：{schedule.Name}{Environment.NewLine}{Environment.NewLine}" +
            "删除后无法恢复。已同步到设备的计划必须先解除设备分配，是否继续？";
        return Task.FromResult(Show(message, "确认删除定时计划") == MessageBoxResult.Yes);
    }

    public Task<bool> ConfirmDiscardScheduleChangesAsync(
        string scheduleName,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var message =
            $"计划：{scheduleName}{Environment.NewLine}{Environment.NewLine}" +
            "当前编辑内容尚未保存，返回后将丢失。是否放弃修改？";
        return Task.FromResult(Show(message, "放弃未保存的修改") == MessageBoxResult.Yes);
    }

    private static MessageBoxResult Show(string message, string title)    {
        var owner = Application.Current?.MainWindow;
        return owner is null
            ? MessageBox.Show(
                message,
                title,
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No)
            : MessageBox.Show(
                owner,
                message,
                title,
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
    }
}
