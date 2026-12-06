# 当前项目状态

## 当前基线：v2026.12.6.11（2026-12-06）

- 主仓库`main`业务源码已对齐本地最新版；已有成品的源码快照是`c975c0d`。整理提交的Git号与成品打包快照号不同，业务代码一致。
- 导出跳过不完整账号密码，不再生成`导出说明.txt`，继续保留`异常行清单.txt`；正常分类TXT及单分类规则不变。
- 第二阶段线程自行注册新设备、获取公共头，不清空原设备池/原设备文件；剩余次数跨任务持久化，当前账号普通重试完成后再清理耗尽设备。
- 明确提示`This action cannot be completed at this time`和EC:-22404沿用超时重试计数；错误截图对应的EC:-3000303占位描述仍是其他分类，不因此新增重试。
- 常规模式超时不保存原始原因，其他分类保留脱敏原因；调试开启时保留脱敏诊断。
- 中文数据库导出和已有ZIP清理工具源码统一放在`tools/`，用构建脚本生成BAT，生成物不进Git。
- 本地保留最新EXE/ZIP，旧包、临时源码副本、构建缓存清理；任务/账号/设备数据与settings不在清理范围。
- 本次主仓库验证：Release构建成功、230/230主回归、10/10工具回归、9/9导出规则专项、4/4网页检查通过；macOS交叉构建不是Windows GUI或真实业务验收。

## 历史记录（以下路径和结果属于当时环境）


- 工作区：`D:\c#gsa`，本地Git管理，不连接远程。
- 最新成品：`D:\c#gsa\artifacts\web-protocol-win-x64\NodeController.exe`。
- EXE SHA256：`722c91e88ed812bd90abbb35ff8fa39c7d73daf1988356d2fb9637b0ec804c1d`；ZIP SHA256：`bbb7fc34365bafd8f7577a9e4556a9f0d1e8a4a9c45cf1c15dfe0d9888e673b6`。
- 本次变更：按 `D:\fastappid3\单账号校验流程与二次复核交接说明.md` 接入真实 Apple 协议（GSA SRP 主验证、IDMSA 二次复核、Anisette v3 设备 provisioning/公共头），替换原来的 Mock/占位实现；协议细节见 `APPLE_PROTOCOL_INTEGRATION.md`。
- 默认 `NODE_APPLE_MODE=real`；`simulate` 保留原合成数据模式（离线测试与演示）。结果合并规则：只有 IDMSA 明确 `sa/non-sa` 才把最终分类改为密码正确；`au=repair`/`secondaryAuth` 才触发复核（原 `reper` 拼写已纠正）。
- 本次验收：114/114 离线单元用例通过（新增 12 项 Apple 协议回环：SRP 双端一致性、plist、分类表、GSA ec=0/au=repair/密码错/无M2/503、IDMSA sa/hsa2/-20101、合并规则）；`Package-Server.ps1` 的 STANDALONE_SMOKE=PASS。未访问 Apple。
- 未验证（需联网机器实测，不能当作已通过）：Anisette 注入服务器连通性、gsa.apple.com/idmsa.apple.com TLS 链路、真实账号端到端结果与并发、真实 provisioning 限流表现。
- 与参考实现的差异：`http=0/5xx/-22421` 不再自动换 IP 重试，落为 Timeout/NET_*，由任务级“连接重试”设置决定；两条通道都不提交验证码、不保留可复用登录会话。
- 已知未修：慢下载持有全局文件请求门闩；历史删除残留导出缓存/票据。
- 原始输入`D:\c#gsa\test-inputs`未移动/删除；`D:\c#gsa\artifacts\skip-option-win-x64`中的旧程序仍在运行，未强制关闭。

接口说明：`D:\c#gsa\WEB_REVIEW_INTERFACE.txt`；历史过程见`D:\c#gsa\PROJECT_LOG.md`。


## 2026-12-04：SQLite业务记录、常开软件错误TXT、移除Web复核

- 新任务以 results.sqlite 保存账号/密码/结果、物理行号、0=init/1=complete、HTTP/EC/HSC/AU、耗时和整数超时次数；任务/设备/代理目录仍由 history.sqlite 管理。保留旧二进制索引供原格式导出与兼容。
- 普通模式也写 errors.txt（仅软件错误、脱敏原文最多2048字符、异常链/系统错误码），不把调试开关当错误记录开关；纯超时只计数。调试增加请求、设备、代理、安全SPD轨迹。
- 新SQL任务在原TXT移除后仍能预览与导出账号密码和业务详情TXT；旧历史只读，不自动迁移、不伪造阶段。
- Web/IDMSA实现、开关与调用链删除。旧历史字段仅保留数据兼容。
- 本地 Release 核心测试142/142通过；存储与导出专项通过；Windows x64自包含单文件交叉发布通过。Windows隔离启动验收由本次提交的Actions完成后记录，不将Mac交叉发布视为Windows运行通过。
- 原项目 fastappidc- 未修改；修订在 fastappidc-fixed。验收和回滚材料延续上级 export-fix-verification 四个角色，增补 software-errors-20261204 记录。
- results.sqlite、源TXT和业务详情导出包含明文凭据，禁止把它们当日志上传排障；只分享已检查的 errors.txt 和现有run.txt/任务报告。


## v2026.12.4.1：版本标识、100条预览、全局配置、同端口服务

- 窗口标题、顶部状态、health/READY、EXE版本属性均读取构建元数据（版本/UTC+8构建日期/真实Git短提交号），删除写死r18标签。打包文件名含版本与提交号；CI只上传一个版本ZIP，避免文件夹与重复ZIP并列。
- 桌面主表、历史表和浏览器都仅预览前100条；增加完整邮箱精确查询按钮，不再提供全量翻页。SQLite邮箱索引检索最多101条（额外一条判定还有更多），只输出100条；旧SQL历史按需补索引，不改业务行。旧二进制历史没有邮箱索引时明确提示，不做海量模糊扫描。全部结果继续完整入库、全量导出。完成任务释放旧实时显示缓存。
- Windows默认配置固定为 C:\NodeController\settings，按逻辑用户分文件；旧EXE/data/settings或用户AppData配置只读迁移。保存并恢复开始行号、并发、重试、超时、公共头、入口/设备次数、冷却、成功跳过、调试及统一服务端口。点击保存配置或开始任务保存；选新文件不再重置这些参数。开始行号会记住，换文件前确认起点。
- 配置写失败明确报错，不静默落到另一个目录。NODE_SETTINGS_DIR可显式覆盖；测试沿用NODE_DATA_DIR隔离兼容。运行数据库、任务、账号数据、错误日志仍默认位于当前EXE旁data目录，不搬到全局配置目录。配置可能含代理API凭据，不作为排错日志发送。
- 本地/外部共用一个服务端口，默认8776。外部关闭仅127.0.0.1监听；外部打开绑定所有网卡同一端口，127.0.0.1:8776和服务器IP:8776均可用。远程仍需访问密码，远程不能使用本地管理Token或关闭服务；不自动修改防火墙。端口冲突不静默换端口。旧--http-port作为统一端口别名保留，与--port不一致时明确拒绝。
- IP策略未改：每次固定num=1000、最多接收1000；目标min(8192,max(并发,首批数量))；1秒串行检查；TTL60秒，提前约10秒补池。不是可配置的低/高水位，也不是缺几个就只请求几个。
- Python参考 /Users/xxx/Documents/并发3/web.py 仅只读，UI采用其100条预览/完整邮箱查询思路；原Python文件不修改。
