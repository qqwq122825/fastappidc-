# LauncherForm 移植评审说明

本轮把主界面的桌面布局（`LauncherForm` 及 16 个分部类）和网页（`index.html` + `file-io.js`）
直接复制进单进程宿主，数据仍走 `RealTaskFacade`。布局代码未改，只把「启动子进程」换成
「启动进程内 Kestrel」。以下是需要评审确认的疑问点。

## 改动概述

| 部分 | 内容 |
| --- | --- |
| 桌面 | 复制 `LauncherForm*.cs` + 依赖（`RunLog`、`ProxyApiSettingsStore`、`SoftwareUpdater`、`TaskRateText`、`StallProbeTimeline` 等） |
| 启动 | `Process.Start("--serve")` → `StartLocalService` 回调（进程内 `EnsureWeb`） |
| 状态判断 | `child is { HasExited: false }` → `!string.IsNullOrEmpty(baseUrl)` |
| 网页 | `index.html` + `file-io.js` 原样复制，宿主实现 `/health`、`/files/*`、`/proxy-api/*` |
| 数据 | `ApiAsync` 仍走 HTTP，指向进程内 Kestrel；端点映射到 `RealTaskFacade` |

## 请重点评审的疑问点

### A. 双进程残留

1. `child` 字段现在恒为 null。“停止服务”按钮调 `StopLocalService`（停 Kestrel），但 `webUrl`
   缓存没有清空；再次“打开网页”或“开始验证”时 `EnsureWeb` 会直接返回旧 URL，导致连不上。
   `EnsureWeb` 的缓存策略需要改成可失效吗？
2. `FormClosing` / `StopCoreAsync` 里是否还有对 `child` 的解引用（NRE 风险）？
3. `UpdateButtons` 用 `baseUrl` 判断服务运行，但 Kestrel 被“停止服务”停掉后 `baseUrl` 没清，
   按钮状态会误显示“运行中”。是否需要引入一个 `serviceRunning` 布尔？

### B. ApiAsync 与端点验证

1. `LauncherForm.ApiAsync` 带 `X-Node-Token: adminKey`。我把 `adminKey` 设成 `accessPassword`，
   `HostEndpoints` 校验 `X-Node-Token == AccessPassword`。密码为空时放行。这个约定是否一致？
2. `LauncherForm` 的 `SaveSettingsAsync` 调 `/proxy-api/settings`，但宿主端点只映射了
   `sourceUrl/concurrency/lowIpMode` 三个字段。`retryCount/timeoutSeconds/publicHeaderReuse/
   deviceMaxUses/deviceCooldownSeconds` 是否会丢失？需要补齐映射吗？

### C. 端点语义差异

1. `/files/{id}/rows` 的 `category` 参数：`file-io.js` 传的是字符串分类。宿主实现接受
   `"all"` 或引擎分类名（`PasswordCorrect` 等）。前端分类下拉的选项值是什么格式，能直接对上吗？
2. `/files/uploads` 的分块上传：宿主 `PUT` 忽略 `offset` 参数，直接 `Append`。
   客户端断点续传（重传同一文件）时会追加重复数据。需要按 `offset` 做 `Seek` 吗？
3. `/files/{id}/export` 目前只认 `category=all` → ZIP，其余一律当 `Correct`。分类导出是否要完整映射？

### D. 目录不一致

1. `LauncherForm` 用 `ProxyApiSettingsStore`（主界面全局路径），`RealTaskFacade` 用 `--data`
   目录。两套配置目录不同：
   - `externalPort` 从 `ProxyApiSettingsStore` 读，Kestrel 实际用 `ProviderSettings.ListenPort`
   - 历史/清理操作的可能不是同一个目录
   要统一成 `dataRoot` 吗？

### E. 导出

1. `RealTaskFacade.ExportAsync` 的 ZIP 条目是「8 验证分类按需 + 解析/跳过按需 + 空行/编码错误/
   行过长只写物理行号」。与主界面的 `FileExport`（`BundleCategories` 只取 `Counts>0` 的 8 类 +
   `异常行清单.txt`）是否等价？物理行号条目名和 `异常行清单` 需要对齐吗？

### F. 运行验证

1. 编译三个项目均 0 警告 0 错误，但 Windows 实机未运行。桌面布局是否真的 1:1、上传/启动/
   分页/导出是否工作，都需要实机确认。
