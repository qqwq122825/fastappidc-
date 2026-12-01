# 当前：Web网页协议与设备解耦

Web网页HTTP协议接口：无设备依赖（2026-12-02）
接口：D:\c#gsa\src\Node.Engine\Verification\IWebReviewVerifier.cs -> ReviewAsync(WebReviewRequest, CancellationToken)。
WebReviewRequest只含Record、ProxyAddress、Stages、Primary，不再封装AccountVerificationRequest，不接收RegisteredDevice、设备ID/baseid、Device.State或设备连接。Web CookieContainer/HTTP会话由Web实现逐次独立管理。
触发条件仍为结构化Au严格等于"reper"。默认NotConfiguredWebReviewVerifier不发真实HTTP、不读账号密码，显示“接口未接入”，保持TwoFactor；复核注释不是登录/MFA成功，不写入成功跳过索引。
主验证finally立即CompleteUse并开始设备冷却，随后关闭主验证TCP连接，再进入独立Web协议接口。Web不租借/注册/消耗设备，不额外计设备次数，不推迟冷却。原工作槽持续持有主设备以备下一次主验证的模型保留；设备列只代表主验证。
复用有界工作槽，但不是设备协议；每个Web HTTP请求分别用Stages.RunAsync，停止取消有效。新任务WebReviewContractVersion=2，原生/HTML与重启历史保持现有Web复核列。
102/102单元、81/81API及暂停停止继续回归通过。注入的本地假Web回调测试：1秒设备冷却与1.3秒回调等待重叠：下一次主验证在Web完成后0.038ms进入，没有再等1秒；两个主验证只计两次设备使用，Web不另计次数。
BASELINE：编译引擎接口反射可取得Device上下文，协议独立性探针退出2；EXE版本1。
MODIFIED：编译引擎仅四个协议字段、无Device上下文，探针退出0；同100条EXE版本2，7条TwoFactor复核占位，历史重启一致。
ROLLBACK：单独EXE及引擎副本经既有ROLLBACK.sh恢复，探针又退出2、EXE版本1；两个恢复SHA均与基线完全一致，修改版未覆盖。
未实现真实网站协议请求/验证码操作。之前两处I/O问题（慢下载锁、历史删除残留导出缓存/票据）本次未修；仍仅合成数据测试版。
EXE：D:\c#gsa\artifacts\web-protocol-win-x64\NodeController.exe
EXE_SHA256：5e5e97a701fba2dc816ca90bd2a91b62d953333fc21832ab649f4730fa40684b
ZIP：D:\c#gsa\artifacts\NodeController-server-win-x64.zip
ZIP_SHA256：406ce28a36c38aef3deaa5b2ea89b606b9f7566f389a74c991e5b4688c1f53d8

--- 以下为历史版本记录 ---

# 最新：Web二次复核接口（本地占位）

Web二次复核接口已预留（2026-12-02）
入口：D:\c#gsa\src\Node.Engine\Verification\IWebReviewVerifier.cs -> ReviewAsync(WebReviewRequest, CancellationToken)。
接入：new DataFileWorkspace(dataRoot, webReviewVerifier: new YourWebReviewVerifier())。
只有结构化AccountVerificationResult.Au严格等于"reper"才进入WebReviewCoordinator；不解析Reason子串。Mock随机TwoFactor分支生成该信号。
默认NotConfiguredWebReviewVerifier只返回“接口未接入”，没有真实HTTP/登录/验证码请求，不读账号密码。结果仍为TwoFactor；“已复核”也不能被当作密码正确/MFA成功，不能触发成功账号跳过。
复用同一个工作槽、设备、代理与Stages，每个独立Web请求单独设置阶段预算；完成复核后才冷却，只计一次设备使用。停止取消贯穿两阶段；不额外创建无界任务。
主HTTP/业务证据保留；Web复核状态/安全原因/准确超时阶段通过既有列和历史evidence持久化。新无设备验证48B/行，带设备仍60B/行；旧历史不补跑。
101/101单元、81/81API、100条实际EXE含7条二次验证、重启历史、暂停停止继续和默认关闭复选框回归通过。
BASELINE：7条TwoFactor的WebReview均“未执行”，版本0，退出2。
MODIFIED：同输入7条TwoFactor均“接口未接入”，版本1，主分类保留，退出0。
ROLLBACK：独立副本恢复同基线SHA后7条均“未执行”，版本0，退出2；修改版保持新逻辑。
两处已复现I/O问题仍未修：慢下载持有全局请求门闩、删除历史残留导出缓存/票据。当前仅合成数据测试版；通用ZIP本次已更新并核对内置EXE SHA，不再是旧版。
EXE：D:\c#gsa\artifacts\web-review-win-x64\NodeController.exe
EXE_SHA256：1237e3844ab3eae824880dcd573341a63a4bc8be5316df892d0327547725ea4e
ZIP：D:\c#gsa\artifacts\NodeController-server-win-x64.zip
ZIP_SHA256：371d2d677e1e505b9d5c63d359762f4ba60fa8bdd3cbfaccedcaac83208e4ce7

---

# 默认关闭的成功账号自动跳过与1GiB性能校验（2026-12-02）

EXE：`D:\c#gsa\artifacts\skip-option-win-x64\NodeController.exe`；SHA256 `3eae8ab4b7b3bc64e3c74df1028564b70de160a3316bdfe1a11962c35a47f313`。原生与HTML任务设置提供“成功账号自动跳过”，新启动默认不勾选，勾选后新任务启用，运行中不可修改；继续任务沿用原任务保存的Options，不受当前勾选变化影响。

实测1GiB=1,073,741,824字节、1,048,576行；两种分布各OFF/ON/ON/OFF，全8次完整完成且全源SHA一致。2000为异步工作槽，并非2000系统线程。为测本地上限，强制1ms延迟、冷却0、设备次数Int32Max，每次2000个合成设备；没有真实账号/代理/设备注册服务请求。

- unique: OFF 9.96s / ON 35.44s；吞吐变化-72.03%；整机CPU均值8.63% / 3.18%；峰值工作集242.1/273.6MiB。
- repeated1024: OFF 15.17s / ON 13.22s；吞吐变化+3.30%；整机CPU均值6.15% / 9.97%；峰值工作集249.1/217.5MiB。

50%不是固定损耗；账号不重复时索引没有跳过收益，重复账号成功命中时减少后续本地校验。重复场景OFF两次10.37s/19.98s波动明显，不能据此保证提速；本地1ms工作极轻，跳过查索引也有成本。数据大小不能替代行数/重复度。CPU为目标进程用户+内核时间除墙钟和20逻辑CPU；I/O计数含缓存/逻辑I/O，不是物理盘带宽；同机缓存/调度没有严格控制，结果不是硬件容量保证。

同进程多核：当前成品PID41732的独立CPU接口8路约7.83等效核；当前引擎源引用的真实工作槽流水线PID35484，8路约7.37等效核（非替换成品EXE）。C#不存在传统CPython的全局解释器锁，但单条串行计算不会自动拆分；async I/O也不意味着CPU并行。

详细逐次资源/设备使用与原始输出：`D:\c#gsa\artifacts\SKIP_OPTION_1G_PERFORMANCE.json`；四角色复用既有路径。旧版本保留，不强制关闭用户窗口。旧下载锁/历史导出缓存问题仍未修。

本轮93/93单元、81/81API及成功跳过/暂停停止继续回归通过；既有暂停重启/停止续跑连续已提交前缀、在途缺口37、64位偏移测试记录保留。本轮界面/API/继续任务结果见VERIFICATION.txt。

官方参考：https://learn.microsoft.com/en-us/dotnet/csharp/asynchronous-programming/async-scenarios 、https://learn.microsoft.com/en-us/dotnet/standard/threading/the-managed-thread-pool 、https://docs.python.org/3/library/threading.html 。

---

# 最新交付：成功账号跳过与原位断点继续

原TXT不移动不修改，暂停/停止保存连续已落盘行号和64位字节偏移；下次从下一条继续。不按最大完成行号或估算位置跳过缺口；少量未提交在途窗口可能补跑。主页面“继续任务”，原ID/结果目录追加，已完成历史只读，旧任务缺少续跑参数不自动迁移。

成功账号仅阻止新验证，在途2000请求不串行/不强取消。8MiB过滤器+有界缓存+批量私有索引；原生与HTML启用，Skipped可筛选/导出。93/93单元、81/81API和暂停重启/停止续跑、100并发缺第37条、超过2GiB定位均通过。10GiB仅有限热身窗口测量，并发2000，开关均值40741.5/81491.1行/s，相对-50.01%，非全量/真实接口性能保证。

EXE：`D:\c#gsa\artifacts\account-skip-win-x64\NodeController.exe`，SHA256 `dd7824863d31156b7b117d5c57548b8c50f9277660dbc55c269a27d61608f469`。升级关闭旧程序，覆盖原运行目录EXE并保留data。源码/同事入口见VERIFICATION_MODULES.txt；此前下载锁/历史导出缓存问题仍未修。

---

# 最新：独立阶段超时及界面文案（2026-12-01）

每个独立请求/步骤新建超时预算，注册与验证通过request.Stages.RunAsync逐次调用；20秒不是整个流程总时限，冷却/排队不计入。TCP连接与SOCKS5协商预算也已分开。验证超时记录具体阶段，注册超时不生成账号结果，主动终止不算超时。

登录说明、界面模拟字样已清理，仅改展示，原始账号密码与内部标记不变。持续持有设备及可调冷却保持。82/82单元、81/81API与网页回归通过。交接入口VERIFICATION_MODULES.txt。

EXE：`D:\c#gsa\artifacts\request-stages-win-x64\NodeController.exe`，SHA256 `a63537ae528cae78c49ba1c7969aaa6037a3476aeb186131ea9d2ef681a7f2f2`。升级关闭旧窗口，在原运行目录覆盖EXE并保留data。既有下载锁/历史导出缓存问题未修；新增阶段只做本地测试，无真实设备/账号请求。

---

# 最新：可调设备冷却（2026-12-01）

设备次数下方新增“设备冷却 / 秒（0关闭）”，默认3、整数0..3600；开始任务时锁定参数，原生/HTML同步。每次验证结束（含失败）后同设备冷却；异步等待不阻塞其他设备。终止取消等待，归还后不携带剩余冷却，但保留使用次数；暂停持有且不派发。

77/77单元、81/81API、网页回归及真实间隔测试通过。EXE：`D:\c#gsa\artifacts\device-cooldown-win-x64\NodeController.exe`，SHA256 `061b23bf2da735f4de8c78c17349378191e7d3523876b34f0e707f32a0cb87e9`。覆盖原运行目录并保留data，先关闭旧窗口。既有慢下载锁/历史导出缓存问题未修改。接口交接见VERIFICATION_MODULES.txt。

---

# 最新界面调整（2026-12-01）

已去掉原生顶栏“数据模拟校验 · SOCKS5”和“隐藏链接”勾选框；网页同步去掉D图标、标题、SOCKS5标签以及显示/隐藏按钮。API保持明文。验证逻辑不变。73/73单元测试和网页回归通过。新版：`D:\c#gsa\artifacts\ui-clean-win-x64\NodeController.exe`，SHA256 `581e312c7609b1401400da42161e298aba4751e6c00d7202317e35562f47bc8a`。旧EXE正在运行，未强制关闭/覆盖；升级关闭旧版后覆盖原运行目录并保留data。

---

# NodeController：本地开发与版本管理

Windows / C# / .NET 10。当前功能：数据流式模拟、SOCKS5握手、1000入口批次补池、真实网络超时、暂停/继续/终止、独立只读历史页与确认删除。Windows和HTML共用后端；不执行真实账号登录。

## 当前版本入口

- 程序：`D:/c#gsa/artifacts/account-skip-win-x64/NodeController.exe`
- 分发包：`D:/c#gsa/artifacts/NodeController-server-win-x64.zip`
- 最新项目状态：`D:/c#gsa/CURRENT_PROJECT.md`
- 历史存储说明：`D:/c#gsa/artifacts/HISTORY_STORAGE_DESIGN.txt`
- 清理明细：`D:/c#gsa/artifacts/WORKSPACE_CLEANUP.json`

默认运行数据在EXE旁的data中，不能和测试产物混删。历史明细预览/导出仍需原TXT原位且未修改；历史任务不支持重新校验。

## 目录约定

| 目录 | 用途 | 纳入Git |
|---|---|---|
| src / tests / scripts / fixtures | 源码、测试、构建与合成夹具 | 是 |
| 根目录文档、solution及构建配置 | 方案、状态与开发入口 | 是 |
| artifacts/account-skip-win-x64 | 当前唯一推荐运行版本及其数据 | 否 |
| artifacts/archive | 合并的旧日志及保留的旧版运行数据 | 否 |
| artifacts/transaction | 已验证交付包、补丁、证据及回滚基线依赖 | 否 |
| .dotnet / .nuget / bin / obj | SDK、依赖、可重建编译缓存 | 否 |

旧EXE、补丁验证副本及巨型合成性能测试数据已清理；保留报告和生成脚本，不再按功能保留大量运行版本。历史交接文档中的旧产物路径可能已失效，以本页和清理明细为准。

## 构建与测试

在PowerShell中：

```powershell
Set-Location -LiteralPath 'D:/c#gsa'
$env:DOTNET_CLI_HOME = Join-Path $PWD 'artifacts/cli-home'
$env:NUGET_PACKAGES = Join-Path $PWD '.nuget/packages'
& './.dotnet/dotnet.exe' build NodeController.slnx -c Release
& './.dotnet/dotnet.exe' run --project tests/Node.Tests/Node.Tests.csproj -c Release --no-build
```

打包：双击`D:/c#gsa/一键打包.cmd`，或运行`D:/c#gsa/scripts/Package-Server.ps1`。旧程序运行期间可能锁定EXE，打包前先关闭旧版本。性能夹具须按需重新生成，常规构建不生成10GiB数据集。

## 本地Git

仓库：`D:/c#gsa/.git`，主分支main。仅本地，没有配置远程、没有上传。

```powershell
git -C 'D:/c#gsa' status
git -C 'D:/c#gsa' log --oneline -5
git -C 'D:/c#gsa' diff
git -C 'D:/c#gsa' add -- src tests scripts fixtures README.md
git -C 'D:/c#gsa' commit -m '说明本次修改'
```

经用户同意，本仓库使用Local Developer <local@localhost>作为占位提交署名；未修改全局Git配置。日后可用git config --local user.name / user.email修改本仓库署名。

不要强制添加artifacts、运行数据库、接口密钥、证书或真实账号输入文件；Git保存源码版本，不保存运行数据和EXE副本。发布包与回滚证据保留在本地，不进入Git历史。

## 历史与主页面TXT导出

历史页面顶部“查看”旁为“导出TXT”。先查看一个任务，再按分类导出全部页；每行只有账号----密码，UTF-8无BOM、CRLF换行，不含状态/代理/表头。兼容原数据三横杠并统一成四横杠，不改原始TXT、不截断密码。选中行格式异常时提示行号、导出失败，不发布不完整TXT。

## 模块化设备与验证接口

主UI开启设备池：工作槽先借、缺少则模拟注册1..3秒；设备次数默认15，持续持有到用尽，停止后归还且保留次数。结果表11列含设备ID/6/30、模拟HTTP及业务码；Web复核未执行。接口和同事接手入口见`D:/c#gsa/VERIFICATION_MODULES.txt`。新模式固定索引60B/行加有界证据正文；原TXT不复制，10GiB输入仍单独保存在test-inputs，不纳入Git。此前审查的下载锁和删除导出缓存问题仍待修。
