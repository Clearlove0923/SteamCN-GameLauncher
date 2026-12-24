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

1. 在「配置更新」中点击「清理下载缓存」。范围限定为已保存、非内置、使用「Steam 玩国服」且 AppID 有效的游戏，重复 AppID 只列一次。扫描 `steamapps\downloading\<AppID>`、`steamapps\temp\<AppID>` 和 `steamapps\appmanifest_<AppID>.acf`。
2. 发现可操作项目且 Steam 正在运行时，用户可以取消或同意调用 `steam.exe -shutdown`。检测到已配置游戏正在运行、退出失败或 30 秒超时会停止，不强杀进程。退出后重新扫描，执行时复查 Steam 进程。取消后不会自动启动 Steam，可使用页面的「重启 Steam」。
3. 删除缓存与复位 ACF 独立选择，默认均不勾选。仅有异常 ACF 时也可单独复位。下载状态异常、状态未知、版本冲突或缓存近 30 分钟内有写入时要求再次确认。正常 ACF 对应的旧缓存标为疑似残留。这些是本机线索，无法确认用户是否打算续传。删除缓存不能通过 ACF 备份恢复。
4. 清理前重新检查已保存游戏、路径、重解析点、ACF 内容、缓存大小、文件数和最近写入时间，状态变化时跳过。同一游戏的缓存删除失败时跳过关联复位。仅处理勾选条目，汇总删除数量、释放空间、复位结果与失败原因。
5. 配置检测和复位共用下载状态判断，包括非零 TargetBuildID、非 4 的 StateFlags、待下载字节数大于已下载字节数、StagingSize 大于 0 或 DownloadType=4。在线检测以最新版本为准，离线复位以保存的 BuildID 为准，缺失时用本机 BuildID。无效或冲突的版本跳过复位，请先检测配置。
6. 写入前复核 ACF 快照，备份并原子替换。只修改顶层 AppState 已有字段，将 StateFlags 设为 4、DownloadType 设为 1，将 TargetBuildID、BytesToDownload、BytesDownloaded、StagingSize、BytesToStage、BytesStaged、UpdateResult 设为 0。保留 BuildID、InstalledDepots、排版和注释。成功后可选择立即启动 Steam，并复查写入内容。
