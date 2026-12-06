# 导出工具源码

仅保留一份可维护源码，生成的BAT、DLL、ZIP都输出到已忽略的`artifacts/`，不提交生成物。

## 中文数据库直读导出

```sh
python3 tools/DatabaseExport/build.py
```

先运行`dotnet restore NodeController.slnx -p:EnableWindowsTargeting=true`恢复依赖，或用`--sqlite-dll PATH`指定SQLitePCLRaw.lib.e_sqlite3 2.1.13的Windows x64原生组件。也可用`--output DIR`指定输出目录。
脚本读已提交SQLite快照，不启动EXE；分类命名与当前软件一致。跳过不完整账号密码，**无导出说明，保留异常行清单**。中文阶段进度，原数据库不改。

## 已有ZIP手工清理

```sh
python3 tools/ZipCleanup/build.py
```

双击BAT粘贴ZIP文件或目录，或直接拖入。仅移除ZIP根目录的导出说明和异常行清单，结果同名副本放入“已清理”，原包不动。这是可选的旧ZIP清理工具，不改变EXE默认保留异常行清单的规则。
逐块原样复制压缩数据并改写目录，不解压重压；非安全擦除工具。支持普通ZIP/ZIP64及常见中文目录；分卷/损坏/目录签名包明确拒绝。

## 合成数据检查

```sh
dotnet run --project tests/Tools.Tests/Tools.Tests.csproj -c Release
```

不访问真实账号或供应商，不读取用户业务数据。Windows BAT/PowerShell和GUI启动需另行在Windows实测。
