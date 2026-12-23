using System.Globalization;

namespace DsControl.Desktop.ViewModels;

internal static class DesktopDisplayTexts
{
    public static string Source(string source) => source switch
    {
        "manual" => "手动控制",
        "local-schedule" => "本机计划",
        "device-schedule" => "设备计划",
        "system" => "系统",
        _ => source,
    };

    public static string Action(string action) => action switch
    {
        "Open" => "开门",
        "Close" => "关门",
        "AlwaysOpen" => "设为常开",
        "AlwaysClosed" => "锁闭禁行",
        "CreateBackup" => "创建备份",
        "RestoreBackup" => "恢复备份",
        "SaveSchedule" => "保存计划",
        "DeleteSchedule" => "删除计划",
        "SyncSchedule" => "同步计划",
        "UnassignSchedule" => "解除设备计划",
        "ManualCloseOverride" => "临时恢复授权通行",
        _ => action,
    };

    public static string Outcome(string outcome) => outcome switch
    {
        "Succeeded" => "成功",
        "Failed" => "失败",
        "Canceled" => "已取消",
        "AcceptedUnconfirmed" => "已受理，状态未确认",
        "Draft" => "草稿",
        "PendingAdoption" => "待接管确认",
        "Synced" => "已同步",
        "OutOfSync" => "同步异常",
        _ => outcome,
    };

    public static string SyncState(string state) => state switch
    {
        "Draft" => "草稿",
        "PendingAdoption" => "待接管确认",
        "Synced" => "已同步",
        "OutOfSync" => "同步异常",
        _ => state,
    };

    public static string ExecutionMode(string mode) => mode switch
    {
        "Device" => "设备执行",
        "Local" => "本机执行",
        _ => mode,
    };

    public static string DoorState(string? state) => state switch
    {
        null or "" => "-",
        "Normal" => "常闭（授权通行）",
        "RemainOpen" => "常开",
        "RemainClosed" => "锁闭（禁止通行）",
        _ => state,
    };

    public static string Severity(string? severity) => severity switch
    {
        null or "" => "未知",
        "Critical" => "严重",
        "Warning" => "警告",
        "Info" => "信息",
        _ => severity,
    };

    public static string SafeError(string? safeError)
    {
        if (string.IsNullOrWhiteSpace(safeError))
        {
            return string.Empty;
        }

        var category = safeError.Split(';', 2, StringSplitOptions.TrimEntries)[0];
        return category switch
        {
            "confirmation-required" => "需要操作确认",
            "invalid-request" => "请求无效",
            "device-not-found" => "设备不存在或已禁用",
            "credential-unavailable" => "设备凭据不可用",
            "device-rejected" => "设备拒绝执行命令",
            "accepted-unconfirmed" => "命令已受理，但未确认最终状态",
            "gateway-unavailable" => "设备通信不可用",
            "operation-canceled" => "操作已取消",
            "audit-unavailable" => "审计服务不可用",
            "command-expired" => "操作已过期，未发送门控命令",
            "DEVICE_PLAN_READBACK_MISMATCH" => "设备计划回读不一致",
            "DEVICE_PLAN_SYNC_FAILED" => "设备计划同步失败",
            "DEVICE_PLAN_WRITE_FORBIDDEN" => "设备账号无计划写入权限",
            "DEVICE_PLAN_WRITE_REJECTED" => "设备拒绝计划数据",
            "DEVICE_PLAN_ROLLBACK_FAILED" => "设备计划回滚失败",
            "DEVICE_PLAN_UNASSIGN_FAILED" => "解除设备计划失败",
            "DEVICE_PLAN_REQUIRES_RESYNC" => "设备计划需要重新同步",
            "DEVICE_PLAN_ASSIGNMENT_CHANGED" => "当前门绑定已改变，未接管其他计划；请检查并重新同步",
            "MANUAL_CLOSE_OVERRIDE_FAILED" => "临时常规通行未生效，未继续关门；请检查计划冲突、容量或归属",
            "MANUAL_CLOSE_OVERRIDE_EXPIRED" => "当前计划时段已结束，未继续关门；请刷新状态",
            "DEVICE_SCHEDULE_OUT_OF_SYNC" => "设备计划状态不一致",
            "DEVICE_SCHEDULE_ROLLBACK_FAILED" => "设备计划回滚失败",
            "DAILY_BACKUP_FAILED" => "每日备份失败，请检查可用空间与备份目录权限",
            "LOCAL_SCHEDULE_FAILED" => "本机计划执行失败",
            "LOCAL_SCHEDULE_UNCONFIRMED" => "本机计划门状态未确认",
            "LOCAL_SCHEDULE_RECONCILE_FAILED" => "本机计划对账失败，已跳过该计划",
            "LOCAL_SCHEDULE_CORRUPT" => "计划数据损坏，已停止执行该计划",
            "SCHEDULE_COMMAND_FAILED" => "计划门控命令执行失败",
            _ => safeError,
        };
    }

    public static string ErrorToolTip(string? errorCode, Guid correlationId) =>
        string.IsNullOrWhiteSpace(errorCode)
            ? $"关联编号：{correlationId:D}"
            : $"原始错误：{errorCode}{Environment.NewLine}关联编号：{correlationId:D}";

    public static string FormatDate(DateTimeOffset value) =>
        value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
}
