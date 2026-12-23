# Phase 2 device-plan test matrix

This matrix is the release gate for schedule execution, device synchronization, audit history, alerts, and desktop management. Automated device tests use the loopback fake HTTPS device. Real-device automation is read-only.

## Automated coverage

| Area | Required scenario | Primary automated evidence |
|---|---|---|
| Canonical schedule | Weekly boundaries, holiday replacement, overlap, invalid ranges, time zone, eight-segment limit | `ScheduleEvaluatorTests`, `ScheduleValidatorTests` |
| Cross-mode safety | Contradictory enabled schedules for one door are rejected | `ScheduleValidatorTests` |
| Local execution | Restart recovery executes only the current state | `LocalScheduleRunnerTests` |
| Local execution | Completed occurrence prevents duplicate command | `LocalScheduleRunnerTests` |
| Local execution | Failure retries exactly three times with 2/5/15-second delays | `LocalScheduleRunnerTests` |
| Local execution | Failed occurrence requires explicit retry | `LocalScheduleRunnerTests`, `ScheduleRpcTests` |
| Service hosting | Immediate reconciliation, 10-second polling, wake signal, health alert | `LocalScheduleBackgroundServiceTests` |
| Plan mapping | 56 ordered week slots, holiday override, gap filling, exact status values | `HikvisionPlanMapperTests` |
| Device adoption | Occupied single slot causes `PendingAdoption` before any write | `DevicePlanSyncServiceTests` |
| Device adoption | Declined adoption leaves device unchanged | `DevicePlanSyncServiceTests`, `ScheduleEditorViewModelTests` |
| Device synchronization | Snapshot precedes dependency-ordered writes and normalized read-back | `DevicePlanSyncServiceTests` |
| Write failure | Week, holiday, group, template, and door-assignment failures roll back | `DevicePlanSyncServiceTests` |
| Read-back mismatch | Each mismatched resource restores the snapshot in reverse order | `DevicePlanSyncServiceTests` |
| Rollback failure | Sync remains out of sync and activates a persistent critical alert | `DevicePlanSyncServiceTests` |
| Cancellation | Cancellation after a PUT rolls back before propagating | `DevicePlanSyncServiceTests` |
| Persistence | Weekly rules, holidays, occurrences, snapshots, and alerts round-trip | `ScheduleRepositoryTests`, `CoreStoreTests` |
| RPC | Draft save is separate from synchronization and adoption | `ScheduleRpcTests` |
| Overview | Network, service, today's plan, recent events, and alert summary form one snapshot | `ScheduleRpcTests`, `OverviewViewModelTests` |
| Device configuration | Certificate observation, trust, connection test, and information read are separate | `DsControlRpcServiceTests`, `DeviceConfigurationViewModelTests` |
| Audit | Server-side filtering/paging and RFC 4180 UTF-8 BOM export | `ManagementQueryStoreTests`, `ScheduleRpcTests`, `OperationHistoryViewModelTests` |
| Alerts | Active list, acknowledgement state, associated-plan action, status count | `AlertCenterViewModelTests`, `ShellViewModelTests` |
| Desktop | Schedule, history, alerts, overview, and configuration templates render at 1280x720 | `MainWindowWiringTests` |
| Read-only probe | Ten authenticated GETs, verified plan profile, zero command/write attempts | `ReadOnlyProbeApplicationTests` |

Run the complete gate from the repository root:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\test-phase2.ps1
```

Use `-SkipRestore` only after a successful locked restore in the same unchanged worktree.

## Real-device compatibility check

Follow [live-device-safety.md](live-device-safety.md). The approved probe must report:

- plan number range `1-1`;
- maximum `8` segments per day;
- states `remainOpen`, `remainClosed`, `normal`, and `invalid`;
- week plan `1`, holiday plan `1`, and holiday group `1`;
- plan template `1`;
- door `1` either unassigned (`0`) or assigned to template `1`.

An unassigned door is compatible and will require an explicit synchronization confirmation before DsControl assigns template 1. Any other mismatch is a compatibility failure. Stop without sending a PUT, door command, or SSH configuration change. Device writes require a separately supervised adoption/synchronization session.
