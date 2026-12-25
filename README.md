# SteamCN-GameLauncher

- **功能一**：一站式在本地管理所有游戏，并本地化记录时长同时生成时长报表
- **功能二**：通过本软件进行配置，实现在Steam管理所有已经上线Steam的国服游戏，不用下载国际服，只需下载一份国服游戏即可将时长记录在Steam账户
- 更多介绍请前往项目官网：https://clearlove0923.github.io/
- B站演示和教程视频：https://www.bilibili.com/video/BV1rBbT6hEaE/?share_source=copy_web&vd_source=3720cfce9d328332195c58a83eefdabf
- 小黑盒文本教程：https://api.xiaoheihe.cn/v3/bbs/app/api/web/share?h_camp=link&h_src=YXBwX3NoYXJl&link_id=cd36726760b4
## 软件特性介绍
- **快捷配置，一键更新**：配置过程只需填写AppID，其他信息会自动填写。游戏有更新时，支持一键更新配置；左侧「配置更新」页可一键检测全部已保存游戏的 Steam 配置文件是否有更新，支持单行更新，也可点击「一键检测并更新」，确认后批量写入并按需重启 Steam；还支持「清理下载缓存」，可分别选择删除已添加游戏的下载缓存和复位 ACF 下载状态。Steam 运行时会先询问是否正常退出，退出后重新扫描
- **启动器级首页动画展示**：可以展示已经适配的游戏启动器动画，目前已经适配绝大多数主流游戏
  <img width="1898" height="1067" alt="image" src="https://github.com/user-attachments/assets/86da7616-8cdc-4732-b901-5cdd8e5e3383" />

- **时长记录**：本地记录时长，可视化报表展示
  <img width="1898" height="1067" alt="image" src="https://github.com/user-attachments/assets/3d0d53c0-e0c9-4954-88d6-eee50d37fa42" />

- **享受steam游戏内覆盖的功能**：意味着可以使用steam的快捷键进行截图，并且可以直接分享到steam社区，同时steam好友可以看见你正在游玩某某游戏。
- **只需下载一份国服游戏即可实现**：本质用Steam玩国服，所以只需下载一个国服即可
- **支持任意上线Steam的游戏**：任意上线Steam的游戏都能通过本软件让Steam以为已经安装，也就说可以做到在Steam点击开始CSGO，实际启动的却是原神

## 系统要求
- Windows 操作系统（Windows 10/11）基于x64
- 官方安装包包含 .NET 和 Windows App SDK 运行库
- 已安装 Steam 客户端
- Steam 游戏库内已入库对应游戏
  
## 免责声明
- **本软件不会修改游戏文件，更不会修改内存数据**
- **欺骗Steam的过程只是修改了Steam官方识别的ACF文件，随后通过启动命令将启动游戏指向特定游戏。做不到在Steam玩没有入库的游戏，理论上不会触发红信，但无法保证不会出现，如果出现出现，开发者不承担责任**
- **请支持正版游戏**
- **本工具仅用于学习和研究目的**
- **使用本工具产生的任何问题，开发者不承担责任**

## 免责声明
- 本软件的开发离不开以下项目和资料网站：
- https://github.com/babalae/better-genshin-impact
- https://github.com/Scighost/Starward
- https://www.pcgamingwiki.com/

## 开发目录

在仓库根目录打开 `SteamCN-GameLauncher.sln`。程序入口为 `Program.cs` 和 `App.xaml.cs`。

| 目录 | 内容 |
| --- | --- |
| [Views](Views) | [主窗口](Views/Windows/MainWindow.xaml)、页面、控件和对话框 |
| [Models](Models) | 客户端数据模型和首页契约 |
| [Services](Services) | 通用设置、日志和截图服务。子目录按功能划分 |
| [Services/Steam](Services/Steam)、[Manifest](Services/Manifest)、[Launch](Services/Launch) | Steam 客户端和应用信息、ACF 清单维护、游戏启动 |
| [Services/Home](Services/Home)、[Appearance](Services/Appearance)、[Windowing](Services/Windowing)、[PlayTime](Services/PlayTime) | 首页内容与媒体、外观、窗口布局、游戏时长 |
| [Services/GameUpdate](Services/GameUpdate)、[Update](Services/Update)、[Installation](Services/Installation) | 游戏资源更新、启动器与工具更新、安装路径和旧版迁移 |
| [python](python)、[contracts](contracts) | Python 采集模块、JSON Schema 和固定样本 |
| [Tests](Tests)、[python/tests](python/tests) | C# 和 Python 测试 |
| [scripts](scripts)、[packaging](packaging/README.md) | 构建脚本、安装包配置与发布说明 |
| [docs](docs) | [首页架构](docs/HOMEPAGE_CONTENT_ARCHITECTURE.md)、[AppID 自动填写](docs/APPID_AUTO_FILL_REQUIREMENTS.md)、[侧栏设计](docs/CUSTOM_SIDEBAR_REFACTOR_ASSESSMENT.md)等开发文档 |

`bin/`、`obj/`、`.build/` 和 `Output/` 存放本地构建产物与缓存。

## 许可证
本项目遵循开源协议，具体请查看 LICENSE 文件。
