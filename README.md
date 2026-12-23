# DsControl

Windows 门禁控制中心：通过 HTTPS ISAPI 与海康门禁终端交互，并由 Windows Service 负责本机计划执行、审计和告警。

[下载 Windows x64 安装包](https://github.com/ShuaiJustin/DsControl/releases/latest) · [快速开始](docs/user/quick-start.md) · [数据备份与恢复](docs/user/备份恢复.md)

1.1.0 起，启动时自动检查稳定版，标题栏提供“检查更新”。确认下载后优先复用本机安装文件，还原失败时回退完整 MSI。首次从早期版本升级请手动安装。升级前请在维护时段完成冷备，安装时本机计划执行会短暂中断。

> 当前仓库面向开发、测试和受控现场验证。上线前必须完成真实设备只读验证、安装/升级演练、备份恢复演练及现场通行验收；测试全绿不等于已完成生产验收。

## 功能

- 本机管理员登录与一次性首次初始化
- HTTPS、证书指纹固定和设备连通性验证
- 常闭、常开、锁闭禁行及门控状态确认
- 周计划、特殊日期、法定节假日和 DST 边界处理
- 设备计划同步、本机计划执行、异常隔离和告警对账
- 审计记录、操作历史和 CSV 导出（含公式注入防护）
- SQLite 数据持久化、数据库迁移及 MSI 安装包

## 技术栈

- .NET 8 / C# / WPF
- CommunityToolkit.Mvvm
- Windows Service + Named Pipe RPC
- SQLite / Entity Framework Core
- WiX Toolset 6
- xUnit v3

## 构建与测试

在 Windows x64 上安装 `global.json` 指定的 .NET 8 SDK（8.0.419），使用锁定还原获取匹配的构建依赖。升级 SDK 时需同步核对两个单文件项目的 ILLink 锁定版本。

```powershell
dotnet restore DsControl.sln -p:Configuration=Release --locked-mode
dotnet build DsControl.sln -c Release --no-restore -warnaserror
dotnet test DsControl.sln -c Release --no-build --no-restore
```

项目自带阶段验证脚本：

```powershell
./scripts/test-phase2.ps1
```

只生成发布物和 MSI（版本必须是 `major.minor.build`）：

```powershell
./scripts/publish.ps1 -Version 1.1.0 -VersionedOutput
```

发布产物位于 `artifacts/publish-1.1.0/`。下列命令仅解包核验，完整安装测试需在隔离的管理员测试机执行。

```powershell
./scripts/test-installer.ps1 -Version 1.1.0 -VersionedOutput
```

## 安全边界

- 设备仅支持 HTTPS；生产环境必须先观察并明确确认设备证书指纹。
- 不要把设备密码、证书指纹、`%ProgramData%\\DsControl` 数据或真实设备地址提交到仓库。
- 首次管理员创建依赖服务生成的一次性 bootstrap token；服务无法保护数据目录时会 fail-closed，不接受预置凭据。
- 命名管道只允许受控本机客户端连接；不要把服务改造成网络监听端口。
- HTTP 接受命令不等于物理门状态已确认；现场操作必须结合门磁和设备状态复核。
- 审计数据库触发器防止普通 UPDATE/DELETE，但不能抵御拥有数据库文件写权限者直接替换 SQLite 文件。高保证场景需部署独立只追加日志或远端日志汇聚。

## 发布前检查

1. `dotnet restore --locked-mode`、Release 构建和全量测试全部通过。
2. 在无真实业务数据的隔离虚拟机执行 MSI 安装、服务启动、升级和卸载保留数据验证。
3. 停止服务后冷备 `%ProgramData%\\DsControl\\data`，并在另一台隔离环境完成恢复演练；不要只依赖数据库迁移回退。
4. 使用 `tools/DsControl.ReadOnlyProbe` 对真实设备仅执行证书观察和认证读取，禁止把探针改成写操作。
5. 由现场授权人员验证“关门/常闭 → 授权临时开门 → 自动锁回”，并核对时区、夏令时、节假日和断电恢复策略。
6. 审核 Git 历史和发布包，确认没有凭据、内部地址、数据库、日志或生成目录。

## 文档

- [快速开始](docs/user/quick-start.md)
- [真实设备只读验证](docs/testing/live-device-safety.md)
- [设备计划测试矩阵](docs/testing/device-plan-test-matrix.md)
- [GitHub Releases 和增量更新发布步骤](docs/user/发布更新.md)

## 许可证

本项目采用 MIT License，详见 [LICENSE](LICENSE)。
