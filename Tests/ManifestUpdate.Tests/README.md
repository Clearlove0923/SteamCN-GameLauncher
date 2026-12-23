# 一键更新与 Manifest 备份回归检查

```powershell
dotnet run --project Tests/ManifestUpdate.Tests/ManifestUpdate.Tests.csproj
```

检查自动 Depot／EXE 决策、默认安装目录备份路径、覆盖前备份、内容相同时跳过写入，以及每个 AppID 最多两份且最长 60 天（约 2 个月）的滚动清理规则。每次成功更新（包括内容未变化）都会清理当前 AppID 的过期备份，测试覆盖 31 天保留、恰好 60 天保留和超过 60 天删除。实际写入检查使用随机临时目录，运行结束后删除。

`ConfigUpdateTests.cs` 覆盖「配置更新」页的检测与更新：ACF 快照读取（含下载进度字段）、共享的自动更新候选决策、检测结果的各状态与原因（缺失 ACF、已是最新、TargetBuildID 为 0 不视为冲突、占位 EXE 名大小写不敏感、下载残留、占位 EXE 缺失、预设字段落后只算预设记录漂移、ACF 落后原因与预设原因分开、AppID 不匹配、目标版本冲突、BuildID 超前、非法目标 BuildID、候选决策失败）、检测服务（不适用、缺少设置、远端失败、只读无副作用、多游戏并发检测的进度与顺序、取消、ACF 已是最新但预设落后）、配置更新写入（ACF、备份、占位 EXE 与预设回写后再次检测为已是最新，以及冲突时不修改任何文件）。
