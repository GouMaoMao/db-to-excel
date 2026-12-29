# DB2Sheet 测试指南

功能契约在 [specs](specs/ui-common.md) 维护。日常开发使用 Visual Studio 打开 `DB2Sheet.slnx`（以 `DB2Sheet.csproj` 为启动项目，F5 调试）。

## 命令行构建

在仓库根目录的 PowerShell 7 中通过 Visual Studio MSBuild 构建插件（`$configuration` 可设为 `Debug` 或 `Release`）：

```powershell
<# 构建 DB2Sheet 插件｜会更新 bin 和 obj 下的构建输出 #>
$vswhere = 'C:\Program Files (x86)\Microsoft Visual Studio\Installer\vswhere.exe'
$msbuild = & $vswhere -latest -products '*' -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
if (-not $msbuild) { throw '未找到 Visual Studio MSBuild。' }
$configuration = 'Debug'
& $msbuild DB2Sheet.csproj "/p:Configuration=$configuration" /v:minimal
if ($LASTEXITCODE -ne 0) { throw "MSBuild 失败，退出码：$LASTEXITCODE" }
```

> `DB2Sheet.Tests/` 被 `.gitignore` 排除，本地存在时可通过 `vstest.console.exe`（注意含 DuckDB 的测试需 `/Platform:x64`）运行对应隔离测试。

## 专项回归入口

- **JDBC 桥接行数上限（仅需 JDK）**：
  ```powershell
  javac --release 8 -encoding UTF-8 -d $classes Java/db2sheet-jdbc-bridge/src/db2sheet/jdbc/*.java Java/db2sheet-jdbc-bridge/tests/db2sheet/jdbc/BridgeRowLimitTests.java
  java -cp $classes db2sheet.jdbc.BridgeRowLimitTests
  ```
- **发布与镜像脚本回归（Pester 5）**：
  `pwsh -NoLogo -NoProfile -File scripts/tests/Test-ReleaseTools.ps1`
- **提交前格式检查**：`git diff --check`

## 分层验证范围

1. **纯逻辑隔离测试**：使用临时目录、内存设置与假 Provider/HTTP 端点，覆盖只读 SQL 校验、预览 `LIMIT`/`TOP` 改写、SQL 任务二维解析、仓储异常边界（文件损坏/加锁时保留原文件并上抛）与 AI 审计/思考强度映射。
2. **WinForms / WebView2（STA 线程）**：验证窗口定位、DPI 缩放、字体与首选尺寸、连接树按需加载与缓存复用、单编辑器多文档隔离以及释放安全。
3. **真实 Excel / WPS 宿主集成**：COM 读写、`BatchRefreshService`、`SQL_LOG`、多屏/高 DPI 交互、原生本机库加载（64 位 `duckdb.dll`、`SQLite.Interop.dll`）及退出无残留进程，均需在真实宿主与测试工作簿中验证。

## 反馈记录要求

报告问题或交付验收时，须写明：配置（Debug/Release）、宿主及位数、实际执行范围与替身边界、完整异常（含 `InnerException`），以及未验证的缺口（不以编译通过或隔离回归替代真实宿主验收）。
