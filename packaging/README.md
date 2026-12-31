# 构建安装包

在 Windows x64 上安装 .NET 8 SDK、Windows SDK 和 Inno Setup 6.5 或更新的 6.x 版本后运行：

```powershell
./scripts/Publish-Release.ps1
# 如编译器安装在其他目录：
./scripts/Publish-Release.ps1 -InnoCompiler 'D:\Tools\Inno Setup 6\ISCC.exe'
```

发布前同步 `version.json`、项目 Version、`AppInfo.Version` 和 `Package.appxmanifest` 的版本；脚本会检查一致性。界面发布阶段使用 `AppInfo.Channel`。

每次构建使用独立的 `Output/v<版本>-<随机标识>/` 目录，生成：

- `publish/`：安装根目录，包含启动入口、Kachina 更新器和 `app/`。
- `SteamCN-GameLauncher-v<版本>-win-x64-setup.exe`：简体中文、英文安装包。
- `SteamCN-GameLauncher.Update.<版本>.exe`：Kachina 更新包。
- `SteamCN-GameLauncher.Patch.<旧版本>-<新版本>.zip`：每个可复用基线一份独立差分包。
- `SHA256SUMS.txt`：安装包、完整更新包和所有差分包的校验值，也是 CNB 客户端的附件清单。

脚本只构建本地产物；提交、打标签和上传 GitHub Release 单独进行。发布文件不包含 PDB 或日志，安装器包含完整发布目录以避免手写 DLL 清单漏项。

自包含部署使用 Windows App SDK 的注册免安装初始化，跳过依赖系统已安装运行库的手动 Bootstrap 调用；开发时的非自包含构建仍保留原初始化路径。参见 [Microsoft 部署文档](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/self-contained-deploy/deploy-self-contained-apps)。

## 独立差分包

保留历史发布的完整 `publish/`。默认扫描同一仓库 `Output/v*-*/` 下带 `SHA256SUMS.txt` 的已完成构建，按 `publish/app/SteamCN-GameLauncher.exe` 的文件版本选取最近三个不同的旧版本。同版本多次构建时优先采用最近的目录。在干净的构建机或独立工作树上，先恢复历史发布目录，并显式传入实际分发的基线。

```powershell
./scripts/Publish-Release.ps1 -DeltaPreviousPublishDirectory @(
    'D:\Releases\3.3.4\publish',
    'D:\Releases\3.3.3\publish'
)
```

1. `DeltaBuilder prepare` 比较同路径文件的 SHA-256，将可复用的 Kachina 数据块按固定 Zstd 参数重新编码。Kachina 0.5.1 随后生成完整 EXE 和索引。Python 的字节码缓存和调试符号不参与发布。
2. `DeltaBuilder pack` 保留完整包中的程序头、索引、元数据和变化内容，省略可由旧版文件还原的压缩块。每个 ZIP 都会用对应基线实际还原一次，完整 EXE 摘要不匹配则构建失败。没有兼容基线、完整包超过当前差分格式的 300,000,000 字节上限或差分包不能节省流量时，保留完整更新。此上限是本地实现限制。
3. 将 `SHA256SUMS.txt` 和其中列出的**所有附件**原样上传至 GitHub 和 CNB 同一版本，确认附件齐全再发布。不要上传构建中间文件、`publish/` 或包含本机路径的 `delta-input.json`。原有 `-KachinaPreviousPublishDirectory` 控制 Kachina 内置差分，与独立 ZIP 分开配置。
4. 用户确认更新后，CNB 单流获取校验清单，然后只请求匹配的一个 ZIP。客户端先校验 ZIP，再从本机 `app/` 只读合成临时完整包，校验通过后启动 Kachina。合成会占用 CPU 及约一份完整包加差分包的临时空间。升级 ZstdSharp 或 Kachina 时需重新验证兼容性。
5. 无匹配包、预发布目标、差分下载或合成失败时使用同一来源的完整包。主动取消或收到 HTTP 429 时停止，不回退下载完整包。完整包缺少校验值或校验失败时停止。GitHub 仍走 Kachina 原有流程；旧客户端首次升级仍按原逻辑执行。
6. CNB 版本页、校验清单、差分包和完整包在同一启动器进程内共享限流冷却。收到 HTTP 429 后按 Retry-After 的秒数或 HTTP 日期等待，缺失、无效或已过期时默认冷却 60 秒。冷却期间不再请求 CNB，用户可手动切换到 GitHub。冷却结束后需手动重试，不会自动下载。

在仓库根目录可用以下命令离线验证客户端。将两个路径替换为旧版发布目录和本次构建目录。测试读取实际校验清单和 ZIP，以模拟 HTTP 响应验证请求顺序与合成结果，不执行安装器。

```powershell
$out = "$PWD\bin\x64\Debug\net8.0-windows10.0.19041.0\Tests\UpdateService.Tests"
dotnet build Tests/UpdateService.Tests/UpdateService.Tests.csproj --configuration Debug "-p:OutDir=$out\"
dotnet "$out\UpdateService.Tests.dll" --delta-release 'D:\Releases\3.3.4\publish' 'D:\Releases\3.3.5'
```

## 独立安装

根目录的 `SteamCN-GameLauncher.exe` 由 Windows 自带的 .NET Framework 4.x 编译器从 `EntryPoint.cs.in` 构建。它将参数转交给 `app/SteamCN-GameLauncher.exe` 后退出。WinUI、.NET 8、资源、Python 和 FFmpeg 都在 `app/` 内。快捷方式和更新器继续使用根目录入口。

`InstallationPaths.Root` 供更新器和六个用户数据目录使用。直接运行 Debug 或普通 dotnet publish 输出时仍使用原程序目录。发布脚本将整个 `publish/` 交给 Inno 和 Kachina，生成差分时也应提供完整的旧 `publish/`。

从旧布局升级后，首次成功打开窗口时后台检查旧根目录。清单 `legacy-3.3.2.sha256` 来自 3.3.2 的发布根目录，排除了启动入口和更新器。只清理清单中哈希一致且新版已有同名文件的散文件。修改过的文件、未知版本、旧子目录和用户数据均保留。使用 UpdateService.Tests 的 `--legacy-layout <旧版publish> <新版publish/app>` 可在测试目录用副本验证迁移。

安装器使用本项目独立的 AppId，默认目录为 `SteamCN-GameLauncher`，不会与其他项目建立升级或卸载关系。

配置目录为 `%APPDATA%/SteamCN-GameLauncher`，单实例互斥标识为 `SteamCN-GameLauncher`。项目源码命名空间使用合法 C# 标识符 `SteamCNGameLauncher`，产物使用带连字符的名称。

## 中文安装界面

`languages/ChineseSimplified.isl` 来自 [kira-96 的翻译项目](https://github.com/kira-96/Inno-Setup-Chinese-Simplified-Translation)，固定在提交 `1ff90acc4ed4aee82b1cda43253243deee3daed4`，以 MIT 许可分发，许可证位于 `languages/LICENSE.txt`。构建无需在线下载翻译。
