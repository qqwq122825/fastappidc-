# NodeController

C# / .NET 10，WinForms与内嵌网页共用后端。当前是本地合成数据测试版，未接真实账号验证或Web认证服务。

## 当前入口

- 成品：`D:\c#gsa\artifacts\web-protocol-win-x64\NodeController.exe`
- 交付ZIP：`D:\c#gsa\artifacts\NodeController-server-win-x64.zip`
- 当前状态：`D:\c#gsa\CURRENT_PROJECT.md`
- 接口交接：`D:\c#gsa\WEB_REVIEW_INTERFACE.txt`、`D:\c#gsa\VERIFICATION_MODULES.txt`
- 历史记录：`D:\c#gsa\PROJECT_LOG.md`

关闭旧程序后再运行新版；升级保留原运行目录的data。历史预览/导出仍依赖原TXT，不要移动或改写原始输入。

## 开发与打包

- 源码：`D:\c#gsa\src`；测试代码：`D:\c#gsa\tests`；固定夹具：`D:\c#gsa\fixtures`。
- 一键打包：`D:\c#gsa\一键打包.cmd`；脚本：`D:\c#gsa\scripts\Package-Server.ps1`。
- 清理生成物：`D:\c#gsa\scripts\Organize-Workspace.ps1`；加`-Apply`实际清理。按当前状态保留最新成品，保护运行中的程序、历史数据和原始文件。
- 本地SDK和依赖缓存保留，以便后续构建；不把运行数据、账号文件、密钥、生成的EXE/ZIP提交Git。

## 当前行为

成功账号自动跳过默认关闭；暂停/停止保存连续已提交断点，新格式未完成任务可继续，已完成历史只读。Web复核由au=reper触发，独立网页HTTP协议接口不使用设备状态；默认不发网络请求、不伪造认证成功。

最近验收102项单元、81项API通过；本次整理不修改业务代码。已知两处I/O问题（慢下载锁、删除历史未回收导出缓存/票据）仍未修，正式交付前需处理。
