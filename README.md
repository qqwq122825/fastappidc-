# 并发c单进程

唯一工作目录：`/Users/xxx/Documents/并发c单进程`。

## 核心入口

- `samples/OfflineTaskUiHost/`：单进程 Windows 桌面宿主（DataVerifier）。
- `samples/OfflineTaskUi/`：同进程共用网页界面。
- `src/`：业务库及兼容代码；`tests/`：测试；`tools/`：工具。
- 命名约定：单进程线统一叫 **DataVerifier**（进程名 `DataVerifier.exe`、交付 `DataVerifier-<版本>-win-x64.exe`、设置目录 `C:\DataVerifier\settings`、自更新目标 `DataVerifier.exe`）。`src/Node.Host` 产出的 `NodeController.exe` 属旧服务端线，仅作历史/兼容，不再打包交付。
- `docs/ASYNC_REVIEW.md`、`docs/MEMORY_NOTES.md`：当前实现说明。
- `docs/性能优化回迁说明.md`：从离线副本回迁的性能/资源/诊断改动清单与实测；`tests/PerfPort.Tests` 为对应回归，已进入本地门禁。

## Windows 一键打包

安装 .NET 10 SDK，双击 `一键打包.cmd`。入口调用 `scripts/Package-SingleProcess.ps1`，仅发布 `samples/OfflineTaskUiHost/OfflineTaskUiHost.csproj`，不走旧服务端 `Package-Server.ps1`，不构建整个解决方案。

输出：`artifacts/dist/DataVerifier-<版本>-win-x64.exe`（Windows x64、自包含、单文件；版本取自 `samples/OfflineTaskUiHost/OfflineTaskUiHost.csproj` 的单进程版本线，自 **1.0.0** 起；构建日期由 `Directory.Build.props` 的 `BuildDateUtc8` 自动注入）及 `SHA256SUMS.txt`。启动时桌面与业务服务在同一进程，不需要旁边放 SDK、运行时或业务 DLL；原生依赖由 .NET 单文件机制自动提取。

脚本先在临时目录发布，再运行不触碰真实业务接口的 `--local-ui-check`；全部成功后才替换现有 EXE，并清理临时目录。失败返回非零状态，现有交付 EXE 不因发布或测试失败而被替换。

需要自定义输出时，在 Windows PowerShell 运行：

```powershell
.\scripts\Package-SingleProcess.ps1 -OutputDirectory C:\DataVerifier-release
```

macOS 可检查代码与交叉编译，但不能执行 Windows 原生界面验收；一键脚本必须在 Windows 运行。

## 验证与版本管理

- 打包入口静态契约：`python3 tests/Packaging.Tests/package_contract_test.py`（含"交付文件名带版本号"）。
- 本地完整验证：`python3 scripts/verify_local_single_process.py`（会重新生成编译产物）。
- 源码以本地 Git 提交保存，不再保留 `docs/history/` 历史备份或缓存恢复压缩包。
- `bin/`、`obj/`、NuGet 缓存和 `artifacts/` 是可再生成内容，不提交到 Git。构建后体积会增长。
- 不调用真实业务接口、不推送、不发布；Windows 原生界面、慢盘和内存曲线仍需在目标系统实际验收。
