# NodeController

C# / .NET 10，WinForms与内嵌网页共用后端。当前接入 Apple 真实校验：GSA SRP 主验证 + IDMSA 二次复核
（协议见 `APPLE_PROTOCOL_INTEGRATION.md`），`NODE_APPLE_MODE=simulate` 才回到本地合成数据。

## 当前入口

- 成品：`D:\c#gsa\dist\NodeController.exe`
- 交付ZIP：`D:\c#gsa\artifacts\NodeController-server-win-x64.zip`
- 当前状态：`D:\c#gsa\CURRENT_PROJECT.md`
- 协议接入：`D:\c#gsa\APPLE_PROTOCOL_INTEGRATION.md`
- 接口交接：`D:\c#gsa\WEB_REVIEW_INTERFACE.txt`、`D:\c#gsa\VERIFICATION_MODULES.txt`
- 历史记录：`D:\c#gsa\PROJECT_LOG.md`

关闭旧程序后再运行新版；升级保留原运行目录的data。历史预览/导出仍依赖原TXT，不要移动或改写原始输入。

## 开发与打包

- 源码：`D:\c#gsa\src`；测试代码：`D:\c#gsa\tests`；固定夹具：`D:\c#gsa\fixtures`。
- 一键打包：`D:\c#gsa\一键打包.cmd`；脚本：`D:\c#gsa\scripts\Package-Server.ps1`。
- 清理生成物：`D:\c#gsa\scripts\Organize-Workspace.ps1`；加`-Apply`实际清理。按当前状态保留最新成品，保护运行中的程序、历史数据和原始文件。
- 本地SDK和依赖缓存保留，以便后续构建；不把运行数据、账号文件、密钥、生成的EXE/ZIP提交Git。

## 当前行为

成功账号自动跳过默认关闭；暂停/继续只作用于当前运行任务，停止后的历史只读。重新选择TXT后可用“从第几个开始”：0从第1个开始，100从第100个开始。
主验证走 GSA SRP（`ec=0` + 服务端 M2 校验才算密码正确）；结构化 `au=repair` / `au=secondaryAuth` 进入
独立网页 IDMSA 复核，只有明确 `sa/non-sa` 才改判密码正确。设备槽位持久化 Anisette 身份与本地画像，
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

## 普通模式与调试模式的磁盘记录

- `history.sqlite`：任务摘要（同一任务更新覆盖）、去重后的代理地址目录、设备目录；不把每行账号密码写入此库。
- 两种模式均保留固定结果索引。启用设备池时，每条结果为 **68 字节**：`rows.bin` 32B、分类索引 8B、设备索引 12B、明细指针 8B、验证耗时 4B、SRP 耗时 4B。不启用设备池时为 56B。
- 普通模式不创建逐请求 `attempts.jsonl/idx`。`evidence.jsonl` 的可选短明细每任务最多 **8 MiB**（含上限提示记录）；达到上限后保留分类、耗时、分页和导出，后续未缓存的详细原因标为 `NORMAL_DETAIL_LIMIT`，不伪造 HTTP 状态或服务端业务码。常见明细仍可复用原指针。
- 调试模式仍记录逐请求尝试、阶段、重试原因及较详细结果文本；目前无整个任务日志的字节上限，长时间运行可能占用大量空间，排查完成后应关闭。
- 上限只针对新生成的普通模式结果明细，不是整个 `data` 目录总配额。代理/设备目录、启用“成功账号自动跳过”产生的哈希索引、网页上传缓存、导出缓存及多个历史任务会另外占用空间。
- 本地导入不复制源 TXT；网页上传会存一份源文件缓存。历史预览/导出依赖源文件，请勿删除。不会自动删除或改写旧历史；旧版本已经很大的明细文件不会被这次升级自动压缩。
