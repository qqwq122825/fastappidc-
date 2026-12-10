# 桌面异步调用检查（2026-12-10）

范围：当前 `feature/real-facade` 的 `samples/OfflineTaskUiHost`，限定桌面 UI、进程内调用分发和新增网速显示。
未改动业务引擎、账号验证、代理补池、并发数、重试策略；没有执行真实账号或第三方服务请求。
这里的“协程”按 C# async/await 理解；源码检查不是已证明不存在死锁/竞态的压力测试。

## 发现的问题（保留原状，未声称已修复）

1. **桌面继续按钮缺少对应路由**：`Launcher/LauncherForm.Dashboard.cs` 的点击处理会选择 `/resume`，
   但 `HostRouting.cs` 只有 `/pause` 分支；未知路径直接抛出“未映射的进程内路由”。
   结论：桌面“继续”存在确定的调用/映射不一致，并非再走一次 HTTP。未实际运行 Windows 点击验收。
2. **桌面查询参数在适配层丢失**：`Launcher/LauncherForm.Files.cs` 传 `preview=true&query=...`，
   而 `HostRouting.cs` 的 `/rows` 只取 category/page/size，未读 query/preview。
   结论：桌面查询与网页功能不能据此认为等价；本轮不改变批量账号查询/验证能力。
3. **未映射功能不会自动回退 HTTP**：`LauncherForm.ApiAsync` 一旦注入 InProcessRoute，就直接等待其结果；
   路由抛错不会进入后面的 HttpClient 分支。历史选择/删除、更新状态等也有调用点未在当前路由表覆盖。
   部分轮询捕获异常后不展示细节，容易把适配缺项看作异步卡住。

## 异步方面已确认的边界

- 数据轮询与活动轮询已有 `filePolling` / `activityPolling` 防重入，不应直接断言“每个 Tick 都叠加任务”。
- async/await 不是自动切换到后台线程：进程内直接返回/查询的同步部分仍可能发生在调用线程。
  没有真实运行证据时，不能把某个同步调用认定为本次卡顿根因。
- 新增网速不依赖业务状态轮询：独立 1 秒 WinForms Timer，只读取锁保护的两个计数器状态，不发 HTTP、不启动后台业务任务。
- EventListener 回调仅保存计数和时间，不接触控件；UI 更新留在 UI 线程；关窗释放 Timer、Listener 和 ToolTip。
- 计数状态为固定大小；采样用 Stopwatch 单调时钟；首样本/重置重建基线，过期不显示旧速率。

## 网速计量口径

当前 .NET 进程的 System.Net.Sockets 累计 bytes-sent/bytes-received，差值除以真实采样时间。
包含回环和进程内网页服务；不含其他进程、原生网络库、包头和重传，不冒充整机带宽或操作系统全口径流量。
依据：[.NET 10 SocketsTelemetry](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Net.Sockets/src/System/Net/Sockets/SocketsTelemetry.cs)。

## 目录整理

37 份根目录历史文档/状态文件归档到 docs/history；原 README 原文也保存在 README.before-cleanup.md。
旧 scripts/transactions 证据移到 docs/history/transactions；过时的 verify_handoff.py 与 Organize-Workspace.ps1 一同归档，不再作为当前可执行入口。
删除 5 个硬编码到缺失历史 EXE/压缩包的冻结脚本：Build-Delivery.py、Commit-DevicePool.py、Commit-HistoryExport.py、Commit-SkipOption.py、Commit-TaskHistory.py。
保留 src、samples、tests、CI：旧 src/Node.Host 仍被测试/发布引用，不能只凭目录名删除。
原始工作区完全不改，整理结果在单独副本；本轮没有提交或推送。

## 已执行验证

- macOS ARM64、临时 .NET SDK 10.0.100（独立外部 cwd 选择该 SDK；仓库锁定的 10.0.404 未改）。
- 仅合成本机回环的独立网速测试：22/22 通过，覆盖实际收发、空闲、其他进程隔离、重订阅、重置、失效和单位转换。
- Windows 目标交叉编译：0 警告、0 错误；不是 Windows GUI/真实业务验收，不是已发布的单文件 EXE。
- 原始副本/修改副本/回滚副本采用同一检查程序与 synthetic-sockets 输入，逐字输出保存在 VERIFICATION.txt。
- ZIP 回滚恢复到 BASELINE.zip 的精确 SHA；源文件补丁在干净原始树上重建，并与整理版逐文件 SHA 一致。

## 后续修正范围

本轮移除翻页界面，并修正下载文件绑定与同源认证；没有修复本文所列第三方批量校验任务恢复、查询和详情生成问题。
