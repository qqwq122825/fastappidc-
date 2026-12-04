# NodeController

C# / .NET 10，WinForms与内嵌网页共用后端。当前接入 Apple 真实校验：GSA SRP 主验证（Web 复核已移除）
（协议见 `APPLE_PROTOCOL_INTEGRATION.md`），`NODE_APPLE_MODE=simulate` 才回到本地合成数据。

## 当前入口

- 成品：`D:\c#gsa\dist\NodeController.exe`
- 交付ZIP：`D:\c#gsa\artifacts\NodeController-server-win-x64.zip`
- 当前状态：`D:\c#gsa\CURRENT_PROJECT.md`
- 协议接入：`D:\c#gsa\APPLE_PROTOCOL_INTEGRATION.md`
- 接口交接：`D:\c#gsa\VERIFICATION_MODULES.txt`
- 历史记录：`D:\c#gsa\PROJECT_LOG.md`

关闭旧程序后再运行新版；升级保留原运行目录的data。新任务基础业务数据实际存SQLite，可在原TXT移走后预览并导出账号密码/业务详情；旧历史与原格式字节导出仍依赖原TXT。

## 开发与打包

- 源码：`D:\c#gsa\src`；测试代码：`D:\c#gsa\tests`；固定夹具：`D:\c#gsa\fixtures`。
- 一键打包：`D:\c#gsa\一键打包.cmd`；脚本：`D:\c#gsa\scripts\Package-Server.ps1`。
- 清理生成物：`D:\c#gsa\scripts\Organize-Workspace.ps1`；加`-Apply`实际清理。按当前状态保留最新成品，保护运行中的程序、历史数据和原始文件。
- 本地SDK和依赖缓存保留，以便后续构建；不把运行数据、账号文件、密钥、生成的EXE/ZIP提交Git。

## 当前行为

成功账号自动跳过默认关闭；暂停/继续只作用于当前运行任务，停止后的历史只读。重新选择TXT后可用“从第几个开始”：0从第1个开始，100从第100个开始。
主验证走 GSA SRP（`ec=0` + 服务端 M2 校验才算密码正确）；仅按主验证/SPD分类，AU作为基础字段保存，不再触发任何Web复核。设备槽位持久化 Anisette 身份与本地画像，
任务工作线程先建立SOCKS5，再生成/注册设备、取公共头并验证；全过程固定同一入口。公共头使用次数默认15，达到上限后仍通过该绑定入口刷新。没有网络/注入服务器时结果为超时或失败，不会直连回退或伪造认证成功。

最近全量离线测试112项通过；真实 Apple 连通性与并发需在可联网机器实测，尚未记录为通过。
已知两处I/O问题（慢下载锁、删除历史未回收导出缓存/票据）仍未修。

## 在 Mac 上通过 GitHub 打包 Windows EXE

将本次修改提交到 GitHub 的 `main` 分支后，`Build Windows EXE` 会自动运行；
也可在仓库 **Actions → Build Windows EXE → Run workflow** 手动触发。
流程使用 Windows runner 和 `global.json` 指定的 .NET SDK，先跑离线测试，再发布
Windows x64 自包含单文件 EXE，并在隔离目录做启动/健康检查/关闭测试。
成功后打开该次运行，在 **Artifacts** 下载 `NodeController-win-x64`，解压得到
`NodeController.exe` 和 `SHA256SUMS.txt`。产物保留 14 天；不会上传 data、账号文件或配置。
EXE 供 Windows x64 使用，不能在 macOS 直接运行；升级前关闭旧程序，并保留原 data 目录。

账号密码导出文件名为 `yyyy-MM-dd_HH-mm-ss_分类(数量)_账号密码.txt`，时间为 UTC+8。
多分类 ZIP 外层为 `时间_全部结果(总数量)_账号密码.zip`，内部 TXT 分别标注分类数量。
数量来自该次导出的全部已提交结果，不是当前分页的行数；TXT 内容仍只有账号和密码。

累计平均下方增加“每小时处理量”，按当前累计平均条/秒 × 3600 折算，并非过去一小时实际计数；原速度卡片与表格耗时列保持不变。

## 普通模式、软件错误与调试记录（2026-12-04）

- 每个新任务的 `results.sqlite/results` 真正保存账号、密码、结果、物理行号、阶段（0=init、1=complete；尚未进入请求为空）、HTTP、EC、HSC、AU、业务码、耗时及完整整数超时次数。普通模式不存成功/明确业务结果的长诊断文本。任务目录在 data/tasks 下。
- `history.sqlite` 仍保存任务摘要和去重后的设备/代理目录；原二进制索引暂保留用于旧接口、原格式字节导出和兼容，不代替SQLite业务结果。SQL新增体积不包含在原68B/56B索引统计中。
- 软件错误与业务结论分离：普通模式也在 `errors.txt` 记录最终HTTP/网络/TLS/协议/程序错误，以及任务级最终异常；带UTC、任务ID、账号物理行号、init/complete、HTTP/EC/HSC/AU、类型、异常链、HResult/原生错误码、原因和脱敏原文。原文最多2048字符。错误TXT不受旧8MiB可选明细缓存上限限制；无软件错误不生成空日志。
- 单纯超时在普通模式仅累计次数，不逐次写超时原因；HTTP503、代理认证失败等软件错误不会因为旧分类名为Timeout而被静默当作纯超时。显式取消不记软件错误。
- 调试只增加 `attempts.jsonl/idx` 的逐次阶段/耗时/代理/设备信息和安全SPD解析字段；不记录SPD原文、解密plist、SRP密钥、Token、Cookie、认证头。诊断目前没有全任务磁盘配额；磁盘低水位会停止任务，不伪造完成。
- “导出”仍是原账号密码TXT/多分类ZIP格式；新增“导出业务详情TXT”，制表符列含账号、密码、结果、init/complete、HTTP/EC/HSC/AU、超时次数及软件错误原因。新SQL任务的两类导出不再依赖原TXT；旧历史不自动转换，也不伪造未知阶段。
- Windows/网页均已移除Web复核开关，IDMSA实现与调用链删除；历史字段仅作读取兼容。
- 本地原TXT不会被改写。新SQLite和业务详情导出含明文账号密码，属于敏感数据，不要作为日志发给他人。排查时发送 `errors.txt` 和现有run.txt/任务报告即可，发送前仍应检查是否含个人信息；不要发送results.sqlite、设备身份目录或原始账号文件。
- 本轮自动验证仅使用合成账号和本机夹具；不声称验证了真实Apple账号、远程供应商或生产并发。
