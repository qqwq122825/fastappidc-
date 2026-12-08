# feature/ui-facade-impl 评审说明

本分支以 `main`（v28）为基线，删除全部离线/模拟实现与数据，统一到唯一实现路径，
并修复"开始验证"在返回前阻塞的问题。相对 `main` 的净改动集中在 8 个文件（+106 / −6102 行）。

## 改动清单（相对 main）

| 文件 | 改动 |
| --- | --- |
| `src/Node.Host/Backend.cs` | 删除运行模式开关，只保留一种实现路径；`/simulate` 不再在返回前等待首批数据，改为空池启动、按缺口后台补充 |
| `src/Node.Engine/DataFileWorkspace.cs` | 构造不再回退到占位实现：缺设备注册器/验证器直接抛 `ArgumentNullException` |
| `src/Node.Engine/Verification/Mock*.cs` 3 个 | 删除占位实现 |
| `fixtures/mock-accounts-6000.txt` | 删除占位账号样本 |
| `scripts/check_simulation.py` | 删除占位检查脚本 |

其余离线/模拟实现（`samples/OfflineTaskUi`、`src/Node.Ui.Facade`、`src/Node.Contracts/Ui` 等）
在提交历史里被删除，因不属于 main 的树，故不出现在相对 main 的净 diff 中。

## 请重点排查的潜在问题

1. **启动路径改动**（`Backend.cs` `/simulate`）：
   空池 + 非空补充回调传给 `DataFileWorkspace.StartSimulation` 后，
   引擎是否真的能按缺口后台补池并正常启动 Worker？
   是否存在"池空时 Worker 迈不出第一步"的死锁窗口？
   补充回调闭包捕获的 `pool` / `settings` / `owner` 在请求返回后是否仍然有效（生命周期）？

2. **删除后的引用完整性**：删除占位实现与模拟目录后，是否还有遗漏的引用点
   （无参构造、类型引用、工程文件、CI 脚本）会导致编译或运行期异常？

3. **参数校验**：`DataFileWorkspace` 可选参数签名保留（编译兼容），但缺参即抛。
   有没有遗漏的调用点仍以无参形式构造，会在运行期才暴露？

## 验证

```bash
dotnet build src/Node.Host/Node.Host.csproj -p:EnableWindowsTargeting=true
```

生产代码（`src/`）应 0 警告 0 错误。`tests/Node.Tests` 中依赖占位实现的离线用例
本次未适配，不必关注。

## 未做 / 已知

- 运行时验收需真实环境（Windows 实机、外部服务、真实样本），本分支只保证编译与结构。
- `tests/Node.Tests` 的离线用例未适配，留待后续。
