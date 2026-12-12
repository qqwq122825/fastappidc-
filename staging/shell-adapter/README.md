# 壳接管预备（暂不落地）

他的 `纯离线模拟/source/` 壳完成后，把这里的文件投放到他的树里即可，**不改他一行**。

## 投放步骤

1. 从他交付的 `source/` 保证 git 干净：`cd 纯离线模拟/source && git status`（或先整目录快照）。
2. 拷贝引擎（唯一真源，二选一后不要再分叉）：
   - 方案 A：把本仓库 `src/{Node.Contracts,Node.Engine,Node.Probes,Node.Real.Facade}` 复制到 `source/src/`；
   - 方案 B：只在他树里加 `ProjectReference` 指向本仓库绝对路径（仅本机可用）。
3. 复制 `Directory.Build.props` 到 `source/`（Nullable / LangVersion / Deterministic）。
4. 复制 `samples/RealTaskUi/`、`checks/RealTaskCheck/` 到 `source/` 下同名目录。
5. 验证：`dotnet run --project checks/RealTaskCheck -c Release` → 末行应为 `REAL_CHECK=PASS`。
6. 宿主接线（唯一需要改他文件的地方，一行）：把 `new Simulation(...)` 换成 `new RealSession(...)`。

## 约定

- **不加连接上限**：并发数就是 worker 数，客户端不设 `MaxConnectionsPerServer`。
  超量时网关会丢连接（实测 3000 全并发首轮约 45% 成功），由重试兜底（重试后 96.6%）；
  要更稳就把并发配置降到 ~1300，属配置动作，不进代码。

## 两个已知坑（2026-12-12 实测）

1. 必须先 `StartLocal(path, prepareOnly: true)` 再 `StartSimulation`；`prepareOnly:false` 会抛 “A file task is running.”。
2. `StartSimulation` 返回的是**新任务 id**，后续 `Poll/Rows/Pause/Stop` 必须用它的 id；用登记时的 id 会一直读到 Ready 旧视图（`total=0`、瞬间“已完成”）。

## 已自证结果（macOS，离线模拟账号验证器）

```
start: phase=运行中 concurrency=4
t=201ms phase=已完成 done=60 total=60 peak=4
counts: PasswordIncorrect=60
rows(all): total=60 returned=10 first=u1@example.com
REAL_CHECK=PASS
```

## 对抗（壳 2026-12-12 简化后）的字段对齐清单

他把策略简化成"轮换=1 个共享客户端 / 粘性=每 worker 各自创建"，并新增了这些**界面会读**的字段。
投放时适配器必须跟着填，否则界面那几栏显示 0/空（编译不报错，最容易漏）：

| 壳字段 | 真实来源 |
|---|---|
| `RunState.ClientsCreated` | 轮换=1；粘性=worker 数 |
| `RunState.ActiveClients` | 轮换=1（存活）；粘性=存活 worker 数 |
| `RunState.ExitPolicyName` | 传入的 `exitPolicy`（rotating/sticky） |
| `RunState.StageTimeoutCount` | 引擎的 `businessTimeouts` |
| `RunState.DemoResetCount` | 真实"换出口次数"（每次 `/update` +1） |
| `RunState.SharedClientId` | 真实模式填空 Guid |
| `RunState.LastStageTimeout` | 只能是 null（它是壳的 demo 类型；真实明细写在 attempts.jsonl） |
| `Entry.DemoExitLabel` | 该行的会话名/出口 IP |
| `Entry.DemoVirtualReset` | 该行是否发生过换出口 |
| `Entry.DemoHttpStatus` | 该行的 HTTP 状态 |
| `Entry.StageTimeout` | 该行是否阶段超时（他的 `DemoStageTimeout` 类型，真实填 null 或按需扩展） |

## 投放时改三处签名（不改他的文件，只引他的项目）

1. `RealTaskUi.csproj` 加 `ProjectReference` → `../../samples/OfflineTaskUi/OfflineTaskUi.csproj`；
2. `RealSession.Start/Poll` 直接返回他的 `RunState`（少一层映射，他以后加字段也不会漏）；
3. `RealSession.Rows` 返回他的 `Page`（`Total` + `Entry[]`），`Result` 用 `Categories` 的标签、`Header/Usage` 留 null。

他的 `TimeoutLimitReached` 与"阶段超时上限停止"只在他的 `Simulation.RunAsync` 里判断，适配器不走那条路径，
所以真实模式不会被"2 次超时停止"打断；`TimeoutLimit` 报 0 即可（界面不据此停止）。
