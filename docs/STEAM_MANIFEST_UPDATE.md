# Steam 配置更新的数据来源与版本检查

一键更新通过 `SteamUpdateInfoResolver` 比较本机缓存与在线产品信息。在线服务 `FreshSteamAppInfoService` 优先通过 SteamKit2 3.4.0 匿名连接 Steam 网络并查询 PICS access token 和 product info；失败才调用第三方 api.steamcmd.net。普通自动获取入口也采用该服务。

每次查询创建独立会话，连接和请求共用 25 秒超时，可取消；连接中断最多重连一次，结束后断开。不要求账号密码，不读取真实硬件标识，采用进程内临时标识。SteamKit2 是社区协议库，并非 Valve 官方 SDK。只查询匿名可访问的公开信息。

页面显示来源和查询时间（接收时间，并非发布时间）。第三方与缓存来源不保证实时，直连也只代表 Steam 本次提供的数据，不承诺网络可用性或跨区域零延迟。全部版本和启动字段来自同一快照。

1. 本机解析支持 appinfo 39、40、41（魔数尾字节 0x27、0x28、0x29），包括 41 的字符串表。只读指定 AppID，不导出访问令牌、账号或完整缓存。格式参考 [SteamAppInfo 格式说明](https://github.com/xPaw/SteamAppInfo/blob/master/README.md)。
2. 每个候选必须具有有效 BuildID、游戏名、安装目录、启动项和完整的适用 Depot Manifest。候选与现有 ACF 的 AppID、已安装版本及非零 TargetBuildID 比较，冲突时排除该候选，不拼接其他来源的字段。
3. 剩余候选优先使用较大 BuildID，版本相同时优先在线查询。这是防止自动回退的保守策略，不把 BuildID 当作 SemVer；涉及分支切换或官方回退时，需要先人工核对，不能强行覆盖。
4. 本机缓存缺失、损坏或格式未知时尝试远程来源；网络失败时仍可使用完整且与本机状态一致的缓存。两者都不可用或冲突时不写入。
5. 查询结束后与写入前均检查 ACF 版本冲突，不检查或限制 Steam 运行状态。允许 Steam 已登录时执行一键更新；完成后沿用原有的完全重启 Steam 提示。
6. 缓存和远程接口都可能过期，检查通过只表示没有已知冲突，不能保证实时最新。未修改手工生成配置入口的行为。

## 异环回归样本

2026-10-28 本机核对 AppID 4706890、public 分支：ACF 已安装 BuildID 为 26092471，TargetBuildID 为 26236512。远程接口仍返回旧 BuildID 和 Manifest 3646058931896810596；本机缓存返回 BuildID 26236512、Depot 4706891 的 Manifest 5084594620537324499。解析和候选选择必须保留后一组完整数据。

脱敏 ACF 位于 `Tests/ManifestUpdate.Tests/Fixtures/nte-update-pending.acf`；二进制格式固定样本由 `CacheTests.cs` 中的脱敏元数据生成，覆盖三种格式、来源冲突、缺字段、损坏缓存、取消和断网回退。常规测试不访问网络或真实 Steam 目录。

## 配置更新页

左侧导航「配置更新」单独成页，列出所有已保存的自定义预设（不含内置预设）。进入页面自动检测，也可点击「检测配置更新」重新检测；批量检测最多同时查询 4 个游戏，结果按列表顺序回填、完成一个刷新一行。检测只读：不写入 ACF、不创建占位 EXE、不生成备份，只读取各预设对应 `appmanifest_<AppID>.acf`、检查占位 EXE 是否存在，并复用一键更新的 `SteamUpdateInfoResolver` 与 `SteamAutomaticUpdatePlan` 候选决策（包含适用的 Depot 与可执行文件选择规则）。

每行显示以下状态之一（状态以磁盘上的 ACF 与占位 EXE 为准；「当前 BuildID」列显示 ACF 中的实际 BuildID）：

1. 已是最新：现有 ACF 与最新信息一致（含 StateFlags 已复位为 4、TargetBuildID 为 0、无下载残留、Depot Manifest 一致、占位 EXE 存在）。
2. 可更新：列出具体原因，包括 BuildID 落后、更新状态未复位（StateFlags、TargetBuildID、DownloadType、待下载字节、暂存区）、Depot Manifest 落后、占位 EXE 不存在。
3. 无法确认：未填写 Steam 路径或 SteamLibrary 路径、缺少配置文件、ACF 的 AppID 不匹配、现有 BuildID 比最新信息还新、目标 BuildID 冲突，或版本信息解析失败（例如网络不可用）。
4. 不适用：预设不是 Steam 国服模式，或 AppID 无效。

保存在 SteamCN 助手中的预设字段（一键更新会回写的 BuildID、Depot 清单、Steam 占位文件名、显示名称、安装目录名）也会与最新信息比较，但只作为「预设记录落后」单独提示，不影响 Steam 配置是否已是最新的判定；此时行内仍可点击「更新」，只同步预设记录，ACF 内容一致时不重写，也不提示重启 Steam。

单行「更新」与「一键更新全部」（带确认对话框）调用 `SteamConfigUpdateService`，与「游戏配置」页的一键更新共用写入前版本冲突校验（`SteamManifestUpdateGuard.EnsureWritableAsync`）、ACF 生成（`AcfContentBuilder`）、占位 EXE 创建、覆盖前备份与滚动清理（`ManifestFileService.WriteWithBackupAsync`）及预设回写；任一阶段失败都会停止且不修改原配置文件。更新完成后沿用原有提示，需要完全重启 Steam 使新配置生效。

## 一键重启 Steam

配置更新页工具栏提供「重启 Steam」按钮，写入新的 ACF 后更新完成弹窗也会询问是否「立即重启 Steam」；仅同步预设记录时不提示重启。重启由 `SteamRestartService` 执行：先启动 `steam.exe -shutdown` 请求正在运行的 Steam 优雅退出，轮询等待 `steam` 主进程结束（默认最长 30 秒），确认退出后再启动 `steam.exe`，让 Steam 重新读取本机 `appmanifest_*.acf`。不会强制结束 Steam 进程——超时会提示手动从托盘完全退出，避免 Steam 退出时把内存中的旧状态写回覆盖新配置；未在运行 Steam 时直接启动。未找到 `steam.exe` 时提示先在「设置」中配置 Steam 安装路径。
