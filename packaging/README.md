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
- `SHA256SUMS.txt`：安装包校验值。

脚本只构建本地产物；提交、打标签和上传 GitHub Release 单独进行。发布文件不包含 PDB 或日志，安装器包含完整发布目录以避免手写 DLL 清单漏项。

自包含部署使用 Windows App SDK 的注册免安装初始化，跳过依赖系统已安装运行库的手动 Bootstrap 调用；开发时的非自包含构建仍保留原初始化路径。参见 [Microsoft 部署文档](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/self-contained-deploy/deploy-self-contained-apps)。

## 独立安装

根目录的 `SteamCN-GameLauncher.exe` 由 Windows 自带的 .NET Framework 4.x 编译器从 `EntryPoint.cs.in` 构建。它将参数转交给 `app/SteamCN-GameLauncher.exe` 后退出。WinUI、.NET 8、资源、Python 和 FFmpeg 都在 `app/` 内。快捷方式和更新器继续使用根目录入口。

`InstallationPaths.Root` 供更新器和六个用户数据目录使用。直接运行 Debug 或普通 dotnet publish 输出时仍使用原程序目录。发布脚本将整个 `publish/` 交给 Inno 和 Kachina，生成差分时也应提供完整的旧 `publish/`。

从旧布局升级后，首次成功打开窗口时后台检查旧根目录。清单 `legacy-3.3.2.sha256` 来自 3.3.2 的发布根目录，排除了启动入口和更新器。只清理清单中哈希一致且新版已有同名文件的散文件。修改过的文件、未知版本、旧子目录和用户数据均保留。使用 UpdateService.Tests 的 `--legacy-layout <旧版publish> <新版publish/app>` 可在测试目录用副本验证迁移。

安装器使用本项目独立的 AppId，默认目录为 `SteamCN-GameLauncher`，不会与其他项目建立升级或卸载关系。

配置目录为 `%APPDATA%/SteamCN-GameLauncher`，单实例互斥标识为 `SteamCN-GameLauncher`。项目源码命名空间使用合法 C# 标识符 `SteamCNGameLauncher`，产物使用带连字符的名称。

## 中文安装界面

`languages/ChineseSimplified.isl` 来自 [kira-96 的翻译项目](https://github.com/kira-96/Inno-Setup-Chinese-Simplified-Translation)，固定在提交 `1ff90acc4ed4aee82b1cda43253243deee3daed4`，以 MIT 许可分发，许可证位于 `languages/LICENSE.txt`。构建无需在线下载翻译。
