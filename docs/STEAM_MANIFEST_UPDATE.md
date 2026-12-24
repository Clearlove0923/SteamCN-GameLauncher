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

1. 进入「配置更新」时自动检测已保存的自定义预设，最多并发查询 4 个游戏。检测不写 Steam 文件。只处理「Steam 玩国服」模式，其他模式或无效 AppID 显示为不适用。
2. 当前 BuildID 以磁盘 ACF 为准。缺失 ACF、占位 EXE 缺失、BuildID 落后、Depot 清单不同或下载状态残留可请求修复。AppID 不匹配、已有版本更高、目标版本冲突及信息不完整时停止自动更新。同一 Steam 库中重复 AppID 的国服预设会阻止写入。
3. 仅预设落后时只同步助手记录，保留原始 ACF 和游戏启动路径。若确认后发现 Steam 文件也需要修改，则停止并要求重新检测。
4. 「一键检测并更新」重新读取列表并检测。用户确认后逐个更新，可选择「仅更新」。使用与游戏配置页相同的候选选择、版本校验和备份服务。保存预设失败时尝试恢复原始 ACF 和清理本次新建的空占位文件。若发现外部已修改 ACF，不覆盖外部修改。批量任务部分失败时保留其他成功项并汇总，不自动重启。
5. 选择「更新并重启 Steam」且全部目标成功、ACF 确有写入时才请求重启。检测到已配置的游戏进程时暂缓。重启使用 steam.exe -shutdown，最多等待 30 秒，不强杀进程。在同一页面会话中，退出后复查本次写入的 ACF，发现变化仍启动 Steam 并提示重新检测。
6. 本页不下载游戏资源，不修改原神预下载缓存或「游戏更新与预下载」开关。

## 下载缓存清理

1. 「配置更新」页工具栏的「清理下载缓存」只扫描已保存的非内置且为「Steam 玩国服」模式的有效 AppID 游戏，查找 `SteamLibrary\steamapps\downloading\<AppID>` 与 `SteamLibrary\steamapps\temp\<AppID>`；未添加游戏、内置预设、非 Steam 玩国服模式及无效 AppID 的目录不会列出或删除。
2. 扫描结果列出游戏名、AppID、缓存类型（下载目录/临时目录）、完整路径、递归占用空间、文件数量和 ACF 是否需要复位；重解析点（符号链接/目录联接）直接跳过并提示，不会跟随链接读取或删除目标内容。
3. 清理对话框默认勾选全部条目，可手动取消；点击「清理所选」前再次核对 AppID、路径和缓存根目录，只删除所选条目，还原只读属性并先完整检查是否包含重解析点，单项失败不影响其余条目。结果汇总删除项数、释放空间和失败原因。
4. 若所选游戏的 ACF 存在未复位下载状态（与检测口径一致：非零 TargetBuildID、StateFlags 非 4、待下载字节数大于 0、StagingSize 大于 0 或 DownloadType=4），对话框提供默认勾选的「同时复位所选游戏的 ACF 下载状态」。复位仅原地替换顶层 AppState 下载状态字段（TargetBuildID=0、StateFlags=4、BytesToDownload/BytesDownloaded/StagingSize/BytesToStage/BytesStaged/UpdateResult=0、DownloadType=1），保留 BuildID、InstalledDepots、原始格式和注释；写入前再次确认 ACF 未被外部修改，并通过 `ManifestFileService` 先备份后原子替换。写入成功后把新内容加入重启复查列表，并提示立即重启 Steam。取消勾选则只删除残留缓存。
5. 检测到 Steam 正在运行时，清理对话框会提示建议先完全退出 Steam；清理不会强制关闭 Steam 或游戏进程。
