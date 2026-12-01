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
