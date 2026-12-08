# 离线任务 UI 接入说明

这里交付可注入的 WinForms 面板、网页和 SQLite v2 建库脚本。两个界面共用一个由宿主提供的 `Node.Contracts.Ui.ITaskFacade`。UI 项目只引用 `Node.Contracts`，不依赖执行器。测试用内存实现固定返回合成结果。同一版本的 [SingleProcessPreview.exe](https://github.com/qqwq122825/fastappidc-/releases/download/offline-task-ui-0.9.2/SingleProcessPreview.exe) 可独立运行。旧任务库不会迁移。

## 宿主提供什么

```csharp
var reader = new OfflineTaskSqlite.SqliteDesktopRows(createReadConnection);
var panel = new OfflineTaskUi.TaskPanel(facade, desktopOwner, reader.ReadAsync);
form.Controls.Add(panel);
OfflineTaskUi.TaskWeb.Map(app, facade, resolveAuthenticatedOwner, stageSyntheticUpload);
```

`createReadConnection(owner, taskId)` 由宿主实现：验证所有者和任务，再返回本任务 v2 数据库的一条未打开的只读 `DbConnection`。适配器负责查询和释放；宿主继续使用已有的 SQLite 驱动。桌面默认显示当前分类行号最大的 100 条，不提供分页。精确查询接受 `demo001` 或 `demo001@example.test`，从该任务的已确认前缀返回最多 100 条，示例邮箱仅是离线账号的输入写法。清空输入或点击“返回最近”恢复实时预览。导出不会被查询条件缩小。

旧的双参数 `TaskPanel(facade, owner)` 构造函数仍可查看最近 100 条。它通过原有分页接口直接定位尾部，最多三次读取；由于冻结的接口没有全任务按账号检索的方法，只有注入读取器后才启用精确查询。网页保留原有分页。两端共用原有十字段 RowView。

`resolveAuthenticatedOwner` 从已经验证的宿主会话取得所有者，浏览器不能指定所有者或服务器文件路径。桌面与网页要控制同一个任务时，宿主为同一操作者解析出同一个 owner，并向客户端提供该任务的句柄。桌面组件可用 `AttachTask(id)` 连接已存在的任务；网页可用 `/offline/#task=<guid>` 查看同一任务。链接本身不授予读取权限。上传回调可不提供；提供时由宿主负责检查合成 TXT 并保留临时文件，返回有所有者限制的 sourceId。网页组件不自行打开监听端口。面板和 API 均可脱离旧预览程序使用，Web 请求无需派发给 WinForms 消息循环。

| 操作 | 返回与约定 |
| --- | --- |
| StartLocal / StartSimulation | 先分配句柄再排入后台。StartLocal 的路径仅来自本地选择器或可信的上传暂存器。准备中的 sourceId 也可启动模拟，错误通过快照呈现。 |
| Pause / Cancel | 暂停关闭新领号。取消后可先返回 Draining，等已领行完成交接、单写入者收尾后再进入最终状态。 |
| Snapshot | 一份不可变的内存快照，无文件扫描和 SQLite 查询。客户端每秒读取。 |
| PageAsync | 页码从 0 起，单页 1–100 行，按源行号升序。同一次查询中的分类总数和该页记录应取自同一已提交前缀。切换任务、筛选条件或翻页时可取消过期请求。 |
| ExportAsync | 传入输出流。返回和报告的都是行数。取消令牌可终止导出；输出流的生命周期归调用方。全部分类导出 ZIP，单分类导出 TXT。 |

## 运行状态与写入

建议一个任务状态对象和一个 SQLite 写入者。领号、暂停、停止、确定某行的终态只在很短的临界区更新内存，临界区内没有文件 I/O、数据库调用或等待。每领一行即预留一个结果位置，同一行的重试不消耗新位置。

`HandedOff` 为内存写入者已接收的结果数，包括用户停止占位。`Committed` 为已完成事务的行数，`Pending = HandedOff - Committed`。`Checkpoint` 为恢复时可相信的最大连续行号。它与 SQLite 自身的 WAL checkpoint 是两件事。由于序号从 1 开始且连续，新库每批同时提交结果与恢复位置，正常提交后 Committed 与 Checkpoint 可相等。

前冲窗口按 **最后已领行号 − 已提交的连续行号** 限制，涵盖在飞和已交接两部分。达到上限只停领新行，已有行仍能把结果放入自己的位置。写入者按连续行号分批提交。举例说，2、3 已返回而 1 仍在运行时，已交接可为 2，已提交和 checkpoint 仍为 0。Worker 取得内存交接回执后可继续，不等待比自己靠前的慢行。断电时尚未确认的内存结果可以丢失。恢复只认数据库里已确认的前缀。

## 从 0.8.0 接入

用 `Task<PagedRows> PageAsync(Guid owner, Guid id, ResultCategory category, int page, int size, CancellationToken ct = default)` 替换原同步 `Page`，并重新编译宿主。热页可以直接返回已完成的任务。如果 SQLite 驱动执行同步查询，宿主应在后台读连接上执行，并在驱动支持处取消查询。仅加上 `async` 关键字无法保证桌面响应。不要在 UI 上使用 `.Result` 或 `.Wait()`。运行中每次请求读取各自的一致快照，跨页请求不承诺数据库冻结。

`MaxUnacknowledged` 留空沿用宿主窗口，显式值允许 1–65,536。它限制单个运行中“已领但还没有连续提交”的总量，不额外创建 Worker。快照另可报告设备池项数、入口池项数、在飞行数和准备阶段累计重试次数。未报告用 `null`，实际观测为零才填 0。

`RowView` 仍为十字段。构造方传入的原因若与白名单文案完全一致就原样显示；未知值统一显示“其他”。这使旧离线模拟的文案和新的中性文案都能稳定显示。原始诊断字符串不下发。

## SQLite v2

在每个**新建**的任务目录使用 [OfflineResults.v2.sql](../SingleProcessPreview/Contracts/OfflineResults.v2.sql) 创建 `results.sqlite`。使用 WAL，每个写连接开启 `synchronous=FULL` 和 `foreign_keys=ON`。每一批在同一个事务中写结果、写展示计数、更新 checkpoint。失败时回滚，不发布提交数。

`results` 保留约定的 25 列。因原清单无法还原准确的尝试次数和入口切换次数，`result_view_counts` 使用相同的行号保存这两项。任务级查询和导出读取 `checkpointed_results` 并显式按行号排序。查询筛选项 `All=0` 表示所有分类；库内的 `result=0` 单独表示占位。其 `reason_code` 取 0 表示用户停止（沿用 v1），20 表示未验证，21 表示未回传。三者不计入验证超时。1–8 的分类编号保持不变。未领且没有导入分类的行不会被虚构成已验证结果。协议原文、真实代理和设备身份列预留为空，库只接受合成测试标识。不要对既有任务库执行本脚本。不会扫描历史文件或自动恢复已有任务。

| result | 新分类 | 入库含义 |
| --- | --- | --- |
| 9 | Parsed · 解析成功未验证 | 仅解析任务里的一条完成记录。 |
| 10 | Empty · 空行 | 保留源行号，内容可以是零字节。 |
| 11 | InvalidUtf8 · 编码非法 | 记录源位置，不保存无法解码的原始字节。 |
| 12 | TooLong · 超长行 | 记录源位置和长度，无需保存整行。 |
| 13 | Skipped · 已成功跳过 | 记录数据源给出的跳过分类。界面不会查找历史账号。 |

导入任务按物理源行编号，空行和异常行也占一个序号。9–13 的 `reason_code` 为 NULL，设备用量和超时次数为 0；只有 10（空行）、11（编码非法）、12（超长行）的账号和密码必须同时为 NULL，投影到行视图时使用空字符串。其他类别（含 9 和 13）必须同时保存合法的合成账号和密码。所有类别都限定为 `simulated=1`。

**同一行只交接一次。** 如果这次任务还要继续模拟验证，解析成功只是准备状态，等最终结果再落库。先把 Parsed 推进 checkpoint 再覆盖会违反已确认前缀不可变的约定。解析分类不能相加计作已验证数量。v1 脚本随包保留供旧接入使用，现有库不会自动升级。

## 验证

```sh
python samples/SingleProcessPreview/Contracts/Test-OfflineResults.py -v
python samples/SingleProcessPreview/Contracts/Test-OfflineResultsV2.py -v
dotnet run --project tests/OfflineTaskUi.Tests -c Release
```

最后一条在 Windows 和仓库要求的 .NET SDK 上运行。测试使用人造数据，在桌面消息循环暂停响应时通过真实回环 HTTP 提交操作。它验证 UI 与接口的隔离，不能代表待接入后台的实际吞吐量。
