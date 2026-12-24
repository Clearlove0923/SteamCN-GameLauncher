# 推送记录

本文件按时间倒序记录每次推送实现的功能。每次推送前在现有记录上方追加新条目。

## 2026-12-24 08:58:44 +08:00

1. 推送人员：圆鲨鲨
2. 目标分支：个人 fork `yss161/SteamCN-GameLauncher` 的 `feat/download-cache-cleanup` 分支（基于上游 `Clearlove0923/SteamCN-GameLauncher` master 提交 `39a664e`，用于向上游提交 Pull Request）。
3. 实现内容：
   1. 在「配置更新」页工具栏新增「清理下载缓存」按钮；新增 `SteamDownloadCacheService`，只扫描已添加到启动器的非内置「Steam 玩国服」游戏的 `SteamLibrary\steamapps\downloading\<AppID>` 与 `SteamLibrary\steamapps\temp\<AppID>` 残留缓存，自动忽略未添加游戏、内置预设、非 Steam 玩国服模式、无效 AppID 与重复 AppID。
   2. 新增 `DownloadCacheCleanupDialog`：展示每个缓存条目的游戏名称、AppID、缓存类型、路径、递归占用空间、文件数量与 ACF 是否需要复位；默认全部勾选、支持取消勾选，Steam 正在运行时给出先退出 Steam 的提示；扫描异常与不可清理项在对话框中列明。
   3. 清理时校验目标路径、AppID 白名单与缓存根目录，完整检查并拒绝重解析点/目录联接，处理只读属性，单项失败不影响其他条目；结果汇总删除项数、释放空间、失败项与提示项。
   4. 清理对话框提供默认勾选的「同时复位所选游戏的 ACF 下载状态」：仅原地替换顶层 AppState 的 TargetBuildID、StateFlags、BytesToDownload、BytesDownloaded、StagingSize、BytesToStage、BytesStaged、UpdateResult、DownloadType，保留 BuildID、InstalledDepots、原始格式与注释；写入前再次确认 ACF 未变化并通过 `ManifestFileService` 先备份后原子替换，成功后加入重启复查列表并提示立即重启 Steam。
   5. 复位 ACF 后的重启提示单独使用「配置复位完成」标题与说明；一键重启入口在缓存清理期间同样拒绝执行；清理结果中跳过复位与缓存已不存在的提示统一归入 `Notices`；更新 `README.md`、`docs/STEAM_MANIFEST_UPDATE.md` 并新增 `Tests/ManifestUpdate.Tests/DownloadCacheTests.cs`。
4. 验证结果：
   1. `ManifestUpdate.Tests` 123 项检查全部通过（原有 92 项 + 新增 31 项下载缓存检查，覆盖扫描白名单、ACF 复位与取消勾选不改 ACF、备份、只读文件、畸形 ACF、路径伪造与目录联接拒绝）。
   2. x64 Debug 主程序构建成功，0 警告 0 错误。
   3. fork master 已构建 v3.3.1 测试安装包与便携版供用户验证下载缓存清理功能，用户反馈功能正常；上游 PR 分支保持上游 v3.3.0 版本号与发布说明不变。
5. 当前限制：尚未在真实 Steam 环境实机验证 ACF 复位后完整重启 Steam 的最终状态；重置 ACF 前仅能提示建议先完全退出 Steam，不会强制关闭 Steam 或游戏进程。

## 2026-12-23 22:03:42 +08:00

1. 推送人员：Violet0923
2. 目标分支：GitHub 与 CNB 的 master 和 v3.3.0 Release，官网 main。
3. 实现内容：发布 v3.3.0，支持集中检测 Steam 配置、批量更新和按需重启 Steam，新增原神国服版本检查、实验性差分预下载与总开关。同步版本、更新日志、官网主下载与兜底链接、版本亮点、功能、文档和教程。
4. 验证结果：
   1. 通过 Steam 配置 92 项、导航与设置 74 项、预下载跨语言测试和 Python 31 项（41 个子测试）。官网首页 5 段脚本语法通过。
   2. x64 自包含构建完成。安装包 145359936 字节，SHA-256 9a2d68a92e3c275575c6222b7cfdfe325f9d99aeb10384e8a6a955d5b1d537ae。Kachina 包 190081019 字节，SHA-256 98797a15843a2c03e8894ae4225656e947b3c82a86d90707d1085b8b2430dc1f。已核对 SHA256SUMS.txt。
5. 当前限制：Steam 重启使用模拟进程验证，原神预下载仍为实验性功能，官方启动器可能重复下载。未实测手机移动网络。


## 2026-12-23 20:51:27 +08:00

1. 推送人员：Violet0923
2. 目标分支：GitHub 与 CNB 的 master。
3. 实现内容：将 master_preview 的 Steam 配置检测、批量更新、预设同步、按需重启及原神国服版本检测、差分预下载、游戏更新总开关合入正式分支。
4. 验证结果：正式分支基于已通过 Debug 构建和配置、导航、预下载及 Python 测试的 4f64ef7，合入时仅另行更新推送记录。检查通过，无版本文件变化。
5. 当前限制：尚未实测真实 Steam 重启及官方启动器复用预下载缓存。本次仅合入代码，不发布版本。


## 2026-12-23 20:45:03 +08:00

1. 推送人员：Violet0923
2. 目标分支：GitHub master_preview。
3. 实现内容：合入 PR #18，增加 Steam 配置检测、批量更新和可选重启。隔离预设同步，保护重复 AppID，保存失败时尝试恢复配置，重启前检查游戏进程并在 Steam 退出后复查 ACF。保留原神国服版本检测、差分预下载、缓存校验和游戏更新总开关。
4. 验证结果：x64 Debug 主程序构建成功，0 警告 0 错误。Steam 配置 92 项、导航设置 74 项、原神预下载跨语言测试及 Python 31 项测试（41 个子测试）通过。
5. 当前限制：Steam 重启使用模拟进程，未执行真实客户端重启。原神预下载分支尚未实机验证官方启动器复用缓存，游戏内更新由游戏完成。未发布正式版本。


## 2026-12-23 17:18:27 +08:00

1. 推送人员：圆鲨鲨
2. 目标分支：个人 fork `yss161/SteamCN-GameLauncher` 的 `feat/config-update-page` 分支（未向原仓库提交 PR）
3. 推送提交：`feat: 配置更新页新增一键重启 Steam`
4. 实现内容：
   1. 新增 `SteamRestartService`：先执行 `steam.exe -shutdown` 请求正在运行的 Steam 优雅退出，轮询等待 `steam` 主进程结束（最长 30 秒，可取消），确认退出后再启动 `steam.exe`；不强制结束进程，超时提示手动从托盘退出；Steam 未运行时直接启动。
   2. 「配置更新」页工具栏新增「重启 Steam」按钮，执行期间显示阶段文案并禁用页面其他操作；写入新 ACF 完成后，更新完成弹窗可一键「立即重启 Steam」；仅同步预设记录时不提示重启。行内提示、状态栏文案与 `README.md`、`docs/STEAM_MANIFEST_UPDATE.md` 同步更新。
5. 验证结果：`ManifestUpdate.Tests` 86 项检查全部通过（原 79 项 + 新增 7 项重启流程检查）；x64 Release 自包含发布成功并重新打包预览版。
6. 当前限制：尚未在真实 Steam 环境下实机验证关闭/重启流程；未修改版本号或发布 Release。
