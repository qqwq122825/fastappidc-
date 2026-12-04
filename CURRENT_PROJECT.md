# 当前项目状态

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
