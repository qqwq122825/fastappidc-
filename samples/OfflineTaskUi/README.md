# 离线任务 UI 接入说明

这里交付可注入的 WinForms 面板、网页和 SQLite v1 建库脚本。两个界面共用一个由宿主提供的 `Node.Contracts.Ui.ITaskFacade`。UI 项目只引用 `Node.Contracts`，不依赖执行器。测试用内存实现固定返回合成结果。已发布的单进程程序 0.7.3 仍可独立使用，旧任务库不会迁移。

## 宿主提供什么

```csharp
var panel = new OfflineTaskUi.TaskPanel(facade, desktopOwner);
form.Controls.Add(panel);
OfflineTaskUi.TaskWeb.Map(app, facade, resolveAuthenticatedOwner, stageSyntheticUpload);
```

`resolveAuthenticatedOwner` 从已经验证的宿主会话取得所有者，浏览器不能指定所有者或服务器文件路径。桌面与网页要控制同一个任务时，宿主为同一操作者解析出同一个 owner，并向客户端提供该任务的句柄。桌面组件可用 `AttachTask(id)` 连接已存在的任务；网页可用 `/offline/#task=<guid>` 查看同一任务。链接本身不授予读取权限。上传回调可不提供；提供时由宿主负责检查合成 TXT 并保留临时文件，返回有所有者限制的 sourceId。网页组件不自行打开监听端口。面板和 API 均可脱离旧预览程序使用，Web 请求无需派发给 WinForms 消息循环。

| 操作 | 返回与约定 |
| --- | --- |
| StartLocal / StartSimulation | 先分配句柄再排入后台。StartLocal 的路径仅来自本地选择器或可信的上传暂存器。准备中的 sourceId 也可启动模拟，错误通过快照呈现。 |
| Pause / Cancel | 暂停关闭新领号。取消后可先返回 Draining，等已领行完成交接、单写入者收尾后再进入最终状态。 |
| Snapshot | 一份不可变的内存快照，无文件扫描和 SQLite 查询。客户端每秒读取。 |
| Page | 页码从 0 起，单页 1–100 行，按源行号升序。分类总数来自已提交结果，100 条是单页大小。 |
| ExportAsync | 传入输出流。返回和报告的都是行数。取消令牌可终止导出；输出流的生命周期归调用方。全部分类导出 ZIP，单分类导出 TXT。 |

## 运行状态与写入

建议一个任务状态对象和一个 SQLite 写入者。领号、暂停、停止、确定某行的终态只在很短的临界区更新内存，临界区内没有文件 I/O、数据库调用或等待。每领一行即预留一个结果位置，同一行的重试不消耗新位置。

`HandedOff` 为内存写入者已接收的结果数，包括用户停止占位。`Committed` 为已完成事务的行数，`Pending = HandedOff - Committed`。`Checkpoint` 为恢复时可相信的最大连续行号。它与 SQLite 自身的 WAL checkpoint 是两件事。由于序号从 1 开始且连续，新库每批同时提交结果与恢复位置，正常提交后 Committed 与 Checkpoint 可相等。

前冲窗口按 **最后已领行号 − 已提交的连续行号** 限制，涵盖在飞和已交接两部分。达到上限只停领新行，已有行仍能把结果放入自己的位置。写入者按连续行号分批提交。举例说，2、3 已返回而 1 仍在运行时，已交接可为 2，已提交和 checkpoint 仍为 0。Worker 取得内存交接回执后可继续，不等待比自己靠前的慢行。断电时尚未确认的内存结果可以丢失。恢复只认数据库里已确认的前缀。

## SQLite v1

在每个**新建**的任务目录使用 [OfflineResults.v1.sql](../SingleProcessPreview/Contracts/OfflineResults.v1.sql) 创建 `results.sqlite`。使用 WAL，每个写连接开启 `synchronous=FULL` 和 `foreign_keys=ON`。每一批在同一个事务中写结果、写展示计数、更新 checkpoint。失败时回滚，不发布提交数。

`results` 保留约定的 25 列。因原清单无法还原准确的尝试次数和入口切换次数，`result_view_counts` 使用相同的行号保存这两项。任务级查询和导出读取 `checkpointed_results` 并显式按行号排序。0 代表已领取但无结论的用户停止占位，1–8 为模拟结果分类。未领取的行没有终态。协议原文、真实代理和设备身份列预留为空，库只接受合成测试标识。不要对既有任务库执行本脚本。不会扫描历史文件或自动恢复已有任务。

## 验证

```sh
python samples/SingleProcessPreview/Contracts/Test-OfflineResults.py -v
dotnet run --project tests/OfflineTaskUi.Tests -c Release
```

第二条在 Windows 和仓库要求的 .NET SDK 上运行。测试使用人造数据，在桌面消息循环暂停响应时通过真实回环 HTTP 提交操作。它验证 UI 与接口的隔离，不能代表待接入后台的实际吞吐量。
