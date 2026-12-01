# 当前项目状态

- 工作区：`D:\c#gsa`，本地Git管理，不连接远程。
- 最新成品：`D:\c#gsa\artifacts\web-protocol-win-x64\NodeController.exe`。
- EXE SHA256：`5e5e97a701fba2dc816ca90bd2a91b62d953333fc21832ab649f4730fa40684b`，本次整理未改业务代码或成品。
- Web复核为独立网页HTTP协议接口，`WebReviewRequest`只含Record/ProxyAddress/Stages/Primary；不传设备对象、ID或状态。主验证结束即开始设备冷却；Web不计设备次数。默认仍为无网络占位接口，保留TwoFactor。
- 最近功能验收：102/102单元、81/81API；本次仅清理文件，不重新声称跑过全量测试。基线带设备上下文→修改后无设备→回滚恢复基线，整理前已重验。
- 本次清理：5284个生成文件，合计6.85GiB；历史证据合并到`D:\c#gsa\artifacts\archive\verification-evidence.zip`。四角色沿用`D:\c#gsa\artifacts\transaction`，只保留当前版本所需回滚依赖，不保留临时测试副本。
- 原始输入`D:\c#gsa\test-inputs`未移动/删除；197个保留历史/原文件指纹核对一致。旧版本数据仍在原路径，没有为整理而移动数据库或账号文件。
- `D:\c#gsa\artifacts\skip-option-win-x64`中的旧程序仍在运行，未强制关闭或删除。用户关闭后可再运行`D:\c#gsa\scripts\Organize-Workspace.ps1 -Apply`清掉旧程序文件，历史数据保留。
- 已知未修：慢下载持有全局文件请求门闩；历史删除残留导出缓存/票据。仍为本地合成数据测试版，不是正式认证服务。

接口说明：`D:\c#gsa\WEB_REVIEW_INTERFACE.txt`；历史过程见`D:\c#gsa\PROJECT_LOG.md`。
