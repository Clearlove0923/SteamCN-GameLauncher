# SteamCN-GameLauncher

- **功能一**：一站式在本地管理所有游戏，并本地化记录时长同时生成时长报表
- **功能二**：通过本软件进行配置，实现在Steam管理所有已经上线Steam的国服游戏，不用下载国际服，只需下载一份国服游戏即可将时长记录在Steam账户
- 更多介绍请前往项目官网：https://clearlove0923.github.io/
- B站演示和教程视频：https://www.bilibili.com/video/BV1rBbT6hEaE/?share_source=copy_web&vd_source=3720cfce9d328332195c58a83eefdabf
- 小黑盒文本教程：https://api.xiaoheihe.cn/v3/bbs/app/api/web/share?h_camp=link&h_src=YXBwX3NoYXJl&link_id=cd36726760b4
## 软件特性介绍
- **快捷配置，一键更新**：配置过程只需填写AppID，其他信息会自动填写。游戏有更新时，支持一键更新配置；左侧「配置更新」页可一键检测全部已保存游戏的 Steam 配置文件是否有更新，支持单行更新，也可点击「一键检测并更新」，确认后批量写入并按需重启 Steam；还支持「清理下载缓存」，仅扫描并删除已添加游戏在 steamapps\downloading 与 steamapps\temp 中的残留缓存，可选同步复位对应 ACF 的下载状态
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

## 许可证
本项目遵循开源协议，具体请查看 LICENSE 文件。
