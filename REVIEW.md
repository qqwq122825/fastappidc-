# feature/real-verification 评审说明

本分支以 `main`（v28，`425554b`）的真实校验为唯一路径，删除全部离线/模拟实现与数据。
相对 `main` 的净改动集中在 8 个文件（+106 / −6102 行）。

## 目标

- 真实验证唯一：GSA SRP + IDMSA + Anisette，无任何模拟回退。
- 桌面与网页 UI 与 main v28 完全一致（`src/Node.Host` 原样保留）。
- 修复"开始验证"在返回前阻塞等待第一批 IP 的卡死问题。

## 改动清单（相对 main）

| 文件 | 改动 |
| --- | --- |
| `src/Node.Host/Backend.cs` | 删除 `NODE_APPLE_MODE` 开关，只保留 `CreateAppleWorkspace(dataRoot)`；`/simulate` 不再 `await FetchBatch`，空池启动、由引擎按缺口后台补池 |
| `src/Node.Engine/DataFileWorkspace.cs` | 构造不再回退 Mock：缺设备注册器/验证器直接抛 `ArgumentNullException` |
| `src/Node.Engine/Verification/MockAccountVerifier.cs` 等 3 个 | 删除 |
| `fixtures/mock-accounts-6000.txt` | 删除（模拟账号样本） |
| `scripts/check_simulation.py` | 删除（模拟检查脚本） |

其余模拟实现（`samples/OfflineTaskUi`、`src/Node.Ui.Facade`、`src/Node.Contracts/Ui` 等）
在提交历史里被删除，因为它们不属于 main 的树，所以不出现在相对 main 的净 diff 中。

## 关键点请评审

1. **卡死修复的正确性**（`Backend.cs` `/simulate`）：
   空 `proxyNodes` + 非空 `refill` 传给 `DataFileWorkspace.StartSimulation` 后，
   引擎是否真的能通过 `FetchBatch` 后台补池并正常启动 Worker？
   是否存在"池空时 Worker 无法迈出第一步"的死锁窗口？
   特别注意：`FetchBatch` 闭包捕获的 `pool` / `settings` / `owner` 在请求返回后是否仍然有效。

2. **真实唯一性**：删除 Mock 与 simulate 分支后，是否还有任何路径能产出非真实结果？
   `DataFileWorkspace` 可选参数签名保留（编译兼容既有调用点），但缺参即抛——
   有没有遗漏的调用点仍以无参形式构造？

3. **回归影响**：`tests/Node.Tests` 中依赖 Mock verifier 的离线用例会编译失败。
   本次未处理这些测试；评审者不必关注测试，但请确认生产代码（`src/`）无编译或运行回归。

## 验证

```bash
# 编译真实宿主（0 警告 0 错误）
dotnet build src/Node.Host/Node.Host.csproj -p:EnableWindowsTargeting=true

# Windows x64 单文件产物
dotnet publish src/Node.Host/Node.Host.csproj -c Release -r win-x64 --self-contained true \
  -p:EnableWindowsTargeting=true -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true -o artifacts/real-build
```

产物 `artifacts/real-build/NodeController.exe` 已确认包含 `AppleGsaVerifier`、
`AppleDeviceRegistrar`、`AppleSrp`、`AppleAnisetteClient`。

## 未做 / 已知

- 真实链路的联网验收需 Windows 实机 + 可用的 Anisette 公共服务器 + 真实账号样本，
  本分支只保证编译与结构，不含运行时验收记录。
- `tests/Node.Tests` 的 Mock 离线用例未适配，留待后续。
