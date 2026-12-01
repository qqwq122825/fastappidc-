# Apple 真实校验接入说明（GSA + IDMSA）

依据：`D:\fastappid3\单账号校验流程与二次复核交接说明.md`、`V8_15_RESULT_CLASSIFICATION_HANDOFF.txt`、
`fastcheck/protocols/{srp_auth,anisette_v3,gsa_status,idmsa}.py`。本工程把该 Python 流程按协议移植到 C#，
替换原来的 `MockAccountVerifier` / `NotConfiguredWebReviewVerifier`。协议本身不放宽：TLS 与主机名校验保持开启。

## 1. 模块对照

| 交接文档入口 | Python | 本工程 C# |
|---|---|---|
| SRP-6a（s2k / s2k_fo、M1/M2） | `srp_auth.py` | `src/Node.Engine/Apple/AppleSrp.cs` |
| 设备 provisioning + 公共头 | `anisette_v3.py` | `src/Node.Engine/Apple/AppleAnisette.cs` |
| 设备画像（型号/系统/UA 一致） | `simple.py::device_profile` | `AppleSettings.cs` 的 `AppleDeviceProfile` |
| GSA 主校验 | `gsa_status.py::_once` | `AppleGsaVerifier.cs` |
| IDMSA 二次复核 | `idmsa.py::_authenticate` | `AppleIdmsaVerifier.cs` |
| 结果分类 | `gsa_status.py::classify` | `AppleVerdict.cs` |
| 合并最终结论 | `simple.py::refine_repair_web_status` | `WebReviewCoordinator.cs` |
| 设备注册 | `simple.py::register_worker_device` | `AppleDeviceRegistrar.cs` |

## 2. 单账号流程（与交接文档一致）

```text
工作线程先取得并验证一个 SOCKS5 入口（后续不换入口、不直连回退）
  → 本地生成/读取设备槽位（AppleDeviceRegistrar：持久身份 + 本地画像）
  → 通过同一 SOCKS5 完成 provisioning/注册并取公共头
  → 读取一行 账号----密码（按字节偏移读取，不整体加载文件）
  → 公共头按任务设置的使用次数复用（默认15，第16次通过绑定入口刷新）
  → GSA SRP init（cpd + u + A2k + ps + o=init）
  → 本地计算 M1（PBKDF2(SHA256(pwd)) + Apple 2048 位组）
  → GSA SRP complete（M1 + c + o=complete），校验服务端 M2
  → ec=0 且 au 非空 → 双重验证；au=repair / au=secondaryAuth → IDMSA 复核
  → IDMSA 自己的 SRP init/complete（scnt 会话头），不给验证码、不保留登录会话
  → 合并：仅 IDMSA 明确 sa/non-sa 才改判“密码正确”，其余保留 GSA 结论
```

### 协议细节（照搬运）

- GSA 端点：`https://gsa.apple.com/grandslam/GsService2`，`Content-Type: text/x-xml-plist`，XML plist 请求、二进制 plist 响应。
- GSA 用**最短大端** A；IDMSA（网页）用**256 字节补齐** A。这是两个通道唯一的分叉点，已在 `AppleSrpClient(paddedPublicKey:)` 中显式参数化。
- 只有 `ec=0` 且 M2 与本地期望值 32 字节恒定时间比较通过，才可能成为“密码正确”。
- `ec` 为 `-22025/-22420`、`au` 缺 M2、HTTP 5xx/429/407、超时、TLS/代理异常，都不能改写为密码错误。
- IDMSA 头：`X-Apple-Widget-Key` 等公开网页客户端标识（非账号密钥），`scnt` / `X-Apple-ID-Session-Id` / `X-Apple-Auth-Attributes` 从 init 响应回放。
- Anisette v3：`lookup` 取动态 `midStartProvisioning/midFinishProvisioning`（不写死），WebSocket `v3/provisioning_session` 完成 `GiveIdentifier → GiveStartProvisioningData → GiveEndProvisioningData → ProvisioningSuccess`，成功即先落盘 `adi_pb` 再取公共头。

## 3. 结果分类（写入任务记录）

| Apple 返回 | 分类 | 说明 |
|---|---|---|
| `ec=0` + 有效 M2，无 `au` | `PasswordCorrect` | 密码证明成立 |
| `ec=0` + `au=…` | `TwoFactor`（`Au` 保留原值） | 未提交验证码 |
| 密码相关 ec/em | `PasswordIncorrect` | 明确密码错 |
| locked / disabled | `Locked` | `BusinessCode=SECURITY_LOCK` 表示安全锁定 |
| not active | `NotActivated` | |
| account does not exist | `NotExists` | |
| HTTP 0/5xx/429/407、TLS、代理、超时 | `Timeout`（`BusinessCode=NET_*`） | 可重试，不是业务结论 |
| 其他/未知 | `Other` | 保留 `ec` 与脱敏消息 |

## 4. 环境变量

| 变量 | 默认 | 作用 |
|---|---|---|
| `NODE_APPLE_MODE` | `real` | `real` 走真实协议；`simulate` 保留原合成数据（离线测试/演示） |
| `NODE_ANISETTE_ORIGINS` | `https://new.ani.sidestore.io,https://mac-ani.jkcoxson.com,https://ani.iloader.app,https://win.ani.sidestore.io` | Anisette v3 注入服务器，逗号分隔，按序尝试 |
| `NODE_APPLE_DEVICES_DIR` | `<data>/apple-devices` | 设备槽位目录（`slot-N/anisette-v3.json`、`device-profile.json`） |
| `NODE_APPLE_CA_PEM` | 空 | 额外根证书（默认只用系统信任库） |

主界面的“公共头走代理”默认勾选；`FileSimulationRequest.PublicHeaderReuse` 默认15。任务启用后，Apple lookup/provisioning、Anisette WebSocket、`get_headers`、GSA主验证和IDMSA复核都使用工作线程绑定的同一个SOCKS5入口。

## 5. 已验证 / 未验证

已验证（`tests/Node.Tests`，共 114 项，含 12 项新协议用例，全部离线、无 Apple 流量）：

- SRP 双端一致性：s2k 与 s2k_fo、最短 A 与 256 字节 A，客户端 M1 与服务端独立计算一致，M2 双向校验、错误 M2 拒绝。
- plist：XML 写/读往返 + 手写 bplist00 二进制解析。
- GSA：本机回环 HTTP 模拟 ec=0 且 M2 正确 → 密码正确；`au=repair` → 结构化触发；密码错 → `PasswordIncorrect`；M2 缺失 → `Other/NO_M2`；HTTP 503 → `Timeout/NET_SERVER`。
- IDMSA：回环验证 init/complete 往返、`scnt` 回放、`authType=sa` → 明确密码通过、`hsa2` → 需人工、`ec=-20101` → 密码错。
- 合并：无显式结论只做注释（仍 `TwoFactor`）；显式 `sa/non-sa` 才改判 `PasswordCorrect`。

未验证（需要在能访问 Apple 的机器上实测，不能写成已通过）：

- 真实 Anisette 注入服务器连通性、本机到 `gsa.apple.com` / `idmsa.apple.com` 的 TLS 链路。
- 真实账号的端到端结果与并发表现（本工程未自动压测）。
- 高并发下 Anisette provisioning 的排队与限流（当前每槽位串行 provisioning）。

## 6. 与参考实现的已知差异

1. 重试：参考实现按 `http=0 / 5xx / -22421` 换 IP 重试；本工程把这类结果落为 `Timeout/NET_*`，是否重试由任务级“连接重试”设置决定，不自动改写业务结论。
2. 验证码：两条通道都不提交验证码；IDMSA 仅用于复核，不建立可复用登录会话。
3. 设备系统版本池：当前固定 `Mac OS X;10.13.6;17G65` + `akd/1.0 CFNetwork/902.2 Darwin/17.7.0`，型号按槽位持久随机；未实现版本池随机化。
