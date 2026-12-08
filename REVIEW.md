# feature/real-facade 评审说明

本分支以 `feature/offline-task-ui-contracts`（单进程 UI + `ITaskFacade` 契约）为基线，
把契约的实现委托给引擎，删除全部离线/模拟实现，并把桌面与网页界面统一成单页布局。
净改动 84 个文件（+1271 / −17196 行）。

## 改动概述

| 部分 | 内容 |
| --- | --- |
| `src/Node.Real.Facade/RealTaskFacade.cs` | `ITaskFacade` 实现：owner/id 映射、分类映射、代理提取（1 节点启动 + 引擎补池）、快照/分页/导出投影 |
| `src/Node.Real.Facade/ProviderSettings.cs` | 任务与代理设置模型 + 校验 + JSON 持久化 |
| `samples/OfflineTaskUiHost/DashboardPanel.cs` | 单页桌面壳：左设置列 + 右进度表格（对齐主界面） |
| `samples/OfflineTaskUiHost/ProviderWeb.cs` | 网页端点：设置、测试、分类计数 |
| `samples/OfflineTaskUi/task.html` | 网页单页布局，调 `/offline/*` |
| `src/Node.Engine/DataFileWorkspace.cs` | 构造不再回退到占位实现，缺参即抛 |
| 删除 | 模拟 UI/facade/契约/Mock 验证器/fixtures/脚本（详见提交历史） |

## 请重点评审的潜在问题

### 1. 适配层的正确性（RealTaskFacade）

- **owner/id 映射**：`owner` 用 `Guid.ToString("N")` 映射为引擎的字符串 owner；
  任务句柄 `Guid` ↔ 引擎 `DataFileView.Id`（guid 字符串）互转。是否有碰撞或生命周期问题？
- **分类映射**：`ResultCategory`（13 类）↔ 引擎分类字符串（`PasswordCorrect` 等）双向映射是否完整、无遗漏？
  特别确认 `All` → `"all"` 这个字符串是否是引擎分页/导出的合法值。
- **快照映射**：`DataFileView.State/Paused` → `TaskPhase`，
  `TotalRows/RowsCommitted/RowsFinished` → `Total/Committed/HandedOff`。
  `Checkpoint` 用 `RowsCommitted` 近似——引擎没有独立的 checkpoint 游标，这个近似是否可接受？
  有没有 `State` 的取值（例如 "Finalizing"/"Saving"）没被 switch 覆盖，导致阶段显示错误？
- **行映射**：`DataFileRow` → `RowView`。`EntrySwitchCount` 恒 0、`AttemptCount` 恒 1 是占位，
  引擎侧是否有对应字段可以取真实值？`Reason` 直接透传，经过 `RowView` 的显示白名单后会不会被归成"其他"？

### 2. 启动与资源

- 启动时同步提取 1 个节点（`ImportAsync(...).GetAwaiter().GetResult()`）以通过引擎的"池非空"校验，
  再由引擎的 refill 补到目标。这个同步提取在单进程下**会不会阻塞 UI 线程**？
  `StartSimulation` 是同步签名（返回 `TaskHandle`），但内部做了网络 I/O。
- `RefillAsync` 失败/取消时返回空数组，引擎是否会在空池下卡住或反复重试？
- 每个 owner 一个 `ProxyPoolService`，`DisposeAsync` 时释放；有没有泄漏或并发访问问题？

### 3. 删除后的引用完整性

- 删除了 3 个 Mock 验证器、simulate 模式、`OfflineFixtureInput` 等。生产代码（`src/`、`samples/`）
  是否还有残留引用？`tests/` 中依赖 Mock 的离线用例已知会编译失败（本次未处理）。
- `DataFileWorkspace` 缺参即抛（构造改为必需参数），是否还有遗漏的无参调用点会在运行期才暴露？

### 4. 单进程并发安全

- 之前引擎由独立 HTTP 服务进程承载（双进程），现在是进程内直调。引擎内部的锁
  （`scanGate`/`exportGate`/`workspaceLock`）在单进程 + UI 线程下是否安全？
  UI 的轮询 `Snapshot` 与引擎的写入是否可能互相阻塞？

### 5. 网页与导出

- `/offline/settings`、`/offline/settings/probe`、`/offline/tasks/{id}/counts` 与 `TaskWeb`
  的 owner 解析（`ctx.Items[OwnerKey]`）是否一致？会不会出现 owner 不一致导致越权/取不到数据？
- 网页导出直接写 `ctx.Response.Body`，引擎的 `ExportAsync` 里 ZIP 归档是否涉及同步写
  （在禁止同步响应 I/O 的宿主上会失败）？
- 运行中的任务是否应该拒绝导出（当前没有显式终态检查）？

## 验证

```bash
dotnet build src/Node.Real.Facade/Node.Real.Facade.csproj
dotnet build samples/OfflineTaskUiHost/OfflineTaskUiHost.csproj -p:EnableWindowsTargeting=true
```

两者当前 0 警告 0 错误。

## 未做 / 已知

- 运行时验收需真实环境（Windows 实机、外部服务、真实样本），本分支只保证编译与结构。
- `tests/Node.Tests` 的 Mock 离线用例未适配，留待后续。
- 网页未实现：登录面板、历史任务列表、精确账号查询（桌面有）、测试代理的出口 IP 回显。
