# ITaskFacade 实现 · 评审说明

本分支在冻结的 `OfflineTaskUi` 接入契约与 v2 结果库之上，提供可运行的后端实现、桌面/网页宿主与自检。
契约文件（`src/Node.Contracts/Ui/*`、`samples/SingleProcessPreview/Contracts/*`）除本文件第 2 节列出的两处
按 `BackendDecisions.md` 决议扩展外，未作其他改动；SQLite v2 的建库脚本与前缀触发器一行未改。

## 1. 实现范围

| 位置 | 内容 |
| --- | --- |
| `src/Node.Ui.Facade/AdmissionGate.cs` | 领号闸门：`TryClaim`/`Acknowledge`/`Pause`/`Resume`/`Stop`/`TryConclude` 共用单一线性化边界 |
| `src/Node.Ui.Facade/OrderedResultSink.cs` | 单写入者：连续批提交、每批一次 ack、缺口即失败、内存交接不等磁盘 |
| `src/Node.Ui.Facade/ResultsReader.cs` | 只读连接（WAL、`busy_timeout=250`、`query_only`）：分页、最近 100 条、精确查询、导出 |
| `src/Node.Ui.Facade/ResourceLeases.cs` | 设备/公共头/入口三套租约；三种退出分开计数；池子按容量补充 |
| `src/Node.Ui.Facade/TaskRun.cs` | Worker 四段（准备→领号→验证→交接）；有界前冲；停止占位；不占用调用线程 |
| `src/Node.Ui.Facade/TaskFacade.cs` | `ITaskFacade` 实现：owner 隔离、启动立即返回、`StartRow`、来源登记、桌面读写扩展 |
| `src/Node.Ui.Facade/ProviderSettings.cs` | 代理与任务设置模型、边界校验、临时文件替换持久化 |
| `src/Node.Ui.Facade/FacadeSelfCheck.cs` | 26 项离线自检 |
| `samples/OfflineTaskUiHost/*` | 单页桌面宿主、代理设置面板、任务 JSON API、网页页面 |
| `tests/FacadeSelfCheck.Runner` | 跨平台自检入口（不依赖 WinForms） |

## 2. 按决议扩展的两处契约

```csharp
// SimulationOptions
public int StartRow { get; init; } = 1;
public static int NormalizeStartRow(int value) => value < 1 ? 1 : value;

// Snapshot
public VerificationCounts? VerificationCounts { get; init; }

public sealed record VerificationCounts(long Correct, long Incorrect, long Inactive, long Locked,
    long TwoFactor, long Missing, long TimedOut, long Other);
```

`results.line` 仍从 1 连续编号，对外展示用 `FirstSourceLine + line - 1`；checkpoint 只保存任务内前缀。

## 3. 关键实现决策

1. **窗口与并发解耦**：窗口取 `MaxUnacknowledged ?? max(2048, 2×并发)`，实际 Worker 数取 `min(并发, 窗口)`。
   Worker 少了不会先备资源再等窗口；`WindowFull` 只关领号。
2. **提交与 ack**：连续可写达到 `min(1024, 窗口)` 立即提交；否则最多等 100 毫秒；窗口已满时立即提交尾批。
   内存里等批，不开着写事务等。`COMMIT` 成功后按批末行号 ack 一次，失败回滚且不发 ack。
3. **交接不阻塞**：`HandOff` 只入槽并唤醒写入者；`HandedOff`/`Committed`/`Checkpoint` 三个计数分开，
   `Pending` 派生，快照只读内存。
4. **八类计数**：仅在交接已确定的 1–8 类时计数，与 `HandedOff` 在同一把锁内发布；
   占位、导入分类、重试与重放都不计入。
5. **停止**：先冻结占位再排空写入。占位分类按源行类型映射（解析类保留 10/11/12，验证类为 0），
   避免无凭据行被写成 `result=0` 而触发 v2 的凭据约束。
6. **导出**：按决议第 5 节逐条实现；ZIP 的八个结果类固定保留（空为零字节），
   导入类与占位按 `reason_code` 有记录才加；UTF-8 无 BOM、无表头、每条 LF 结尾。

## 4. 自检覆盖（`--self-check`，26 项）

解析与 owner 隔离、启动立即返回、暂停只关领号、完成态与三计数相等、前缀不变式、
分页总数/分页大小/行号单调、分类过滤、TXT 与 ZIP 导出、停止后 checkpoint 连续且不伪造行、
窗口小于并发仍能完成、八类计数不超过已交接、`StartRow` 物理行号、精确查询与别名、
导出无 BOM/仅 LF/解析类只写行号、ZIP 固定八条目、恢复读取。

实测：5000 行输入 4.3 秒完成，26/26 通过。

## 5. 请重点评审的地方

以下是实现中由我裁量、可能与契约精神有偏差的点，欢迎逐条否定：

1. **`WorkerReadiness.Generation` 的比较方向**：契约只写"代次落后视为未就绪"。我实现为
   "每个 Worker 记录见过的最新代次，取较小值视为 stale"，并在 `Pause`/`Resume` 时递增代次、
   清空记录以强制重新就绪。这个语义是否符合预期？
2. **`AdmissionGate` 的窗口判定**：用 `next - 1 - acknowledged >= window` 判满。
   若 `Acknowledge` 重放更旧的确认，不缩小已开窗口；这是否正确？
3. **占位分类映射**：停止时为"已领取未出结论"的行写 `result=0`（用户停止）且携带账号密码。
   若该行原本是解析类（空行/非法编码/超长），我保留其 10/11/12 分类而非写 0，
   以同时满足"占位不伪造终态"和 v2 的凭据约束。这样处理是否可接受？
4. **`Stop` 与 `TryConclude` 竞争**：`Stop` 先赢则 `TryConclude` 返回 false 且不产生竞争结果；
   已封口的结果不被占位覆盖。`TryMarkAbandoned` 保留为兜底但当前路径未使用，是否需要删除？
5. **导出内存占用**：ZIP 的每个条目先写入 `MemoryStream` 再进 `ZipArchive`，为的是能判断"空类是否跳过"。
   千万行导出时这是明显的内存代价。是否有更好的做法（先计数再写流）？
6. **精确查询的匹配范围**：`account = query`、`= bare`、`= bare + "@example.test"` 三者取并集。
   是否需要更严格（只允许一种形态）？
7. **`PageAsync` 的并发上限**：宿主侧用 `SemaphoreSlim(4)` 限制并行分页。
   这个位置放在 facade 内是否合适，还是应由宿主决定？
8. **恢复未闭环**：当前只读取 checkpoint 作为可信前缀，未实现"启动时核对元数据与终态"的完整恢复流程。
   契约没有定义恢复入口，是否应补一个 `Resume`/`Recover`？

## 6. 已知限制

- 桌面窗口只在 macOS 上编译，未在 Windows 实机确认布局与 DPI。
- Web 端使用宿主自有的 `/api/*` 路由，未复用 `OfflineTaskUi.TaskWeb` 的 `/offline/*` 端点。
- 未提交任何真实外部请求能力；所有结果来自本地合成验证器 `SyntheticVerifier`。

## 7. 复现命令

```bash
dotnet build src/Node.Ui.Facade/Node.Ui.Facade.csproj
dotnet run --project tests/FacadeSelfCheck.Runner -c Release -- --rows 5000

# Windows x64 单文件产物（其他平台加 -p:EnableWindowsTargeting=true）
dotnet publish samples/OfflineTaskUiHost/OfflineTaskUiHost.csproj -c Release \
  -p:EnableWindowsTargeting=true -o dist
```
