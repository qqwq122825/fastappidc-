# 单进程桌面与网页演示

这是可独立构建的 Windows x64 示例。它只包含合成的文档状态，不引用原项目，不读写业务目录，不运行真实任务。主程序用 WinForms 显示界面，按需在同一进程内提供一个内嵌网页。桌面直接读取本进程里的状态对象，无需后台子进程或本机 API 轮询。外部浏览器通过 HTTP 访问，由用户自行打开。

## 使用

1. 运行 SingleProcessPreview.exe。初始页面为空闲，网页访问默认关闭。
2. 点击“网页访问…”。本机测试选择 127.0.0.1。需要其他设备查看时，选择可信局域网对应的 IPv4 地址并确认。每次开启自动分配端口。
3. 点击“复制链接”，将完整链接粘贴到浏览器。保留网页访问窗口，主窗口仍可切换示例。网页每 5 秒刷新，亦可手动刷新。浏览器可切换空闲、示例进度和状态过期。历史详情只在桌面显示。
4. 在浏览器下载示例 JSON 文件，再选择这个文件并确认导入。页面仅在本地解析不超过 128 字节的视图配置，确认后只发送重新生成的视图选项。文件名和原文不会上传，服务端也不提供通用文件接收或远程任务接口。
5. 点击“停止分享”或关闭网页访问窗口即可停止监听。每次启用都会生成新链接。刷新或重新打开浏览器时，需再次粘贴完整链接。

仅限可信局域网。链接含临时访问密钥，拿到链接的人可以切换演示状态。HTTP 没有传输加密，请勿对公网开放或发送敏感数据。程序不会更改防火墙、创建端口转发、自动启动浏览器或启动其他程序。网络隔离或系统防火墙可能阻止局域网访问。

## 构建与验证

在仓库根目录，使用 global.json 指定的 .NET SDK 并在 Windows PowerShell 执行以下命令。

```powershell
dotnet publish samples/SingleProcessPreview/SingleProcessPreview.csproj -c Release -r win-x64 --self-contained true -o dist-preview
$p = Start-Process .\dist-preview\SingleProcessPreview.exe -ArgumentList '--self-test' -Wait -PassThru
$p.ExitCode
```

退出码 0 表示本机回环自测通过。其余编号对应 PreviewSelfTest.cs 的检查点。自测使用封装后的内嵌页面，检查只允许指定的状态变更、访问密钥、来源、内容类型和大小限制，以及停止后重新启用时旧密钥失效。自测不代表真实局域网连通性或桌面视觉验收。

分支工作流 Single-process UI preview 只发布这个独立项目，产物名为 SingleProcessPreview-win-x64。它不会替换原有程序，也不会创建正式 Release。
