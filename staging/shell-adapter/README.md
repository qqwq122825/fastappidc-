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
