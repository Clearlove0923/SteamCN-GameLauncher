# 统一首页内容架构

## 数据流

```text
WinUI Page / ViewModel
        │
        ▼
IHomeContentService ──────► 本地缓存
        │
        ▼
IHomeContentTransport
        │ UTF-8 JSON
        ▼
Python Provider Registry
        │
        ├─ HoYoPlayJsonProvider
        ├─ KuroLauncherProvider
        ├─ HypergryphBatchProvider
        ├─ PerfectWorldHybridProvider
        ├─ NextJsDataProvider
        ├─ NetEaseStaticCmsProvider
        ├─ IDreamSkyProvider
        ├─ TencentProvider
        └─ LocalLauncherAssetProvider
```

Python 将不同厂商和本地启动器来源转换为同一个 `HomeContent`。C# 不感知实际 Provider 类型，只读取统一响应。

`HomeContent` 顶层固定为 `Background`、`Banners[]`、`News[]` 和 `UpdateInfo`。游戏截图目录不属于首页采集模型，由 Python 的独立截图路径注册表提供。

## 请求契约

```json
{
  "schemaVersion": 1,
  "requestId": "9dc1809421354f1c90bd02b512d5d7c4",
  "gameId": "wuthering-waves",
  "executablePath": "D:\\Games\\Wuthering Waves Game\\Client\\Binaries\\Win64\\Client-Win64-Shipping.exe",
  "installDirectory": "D:\\Games\\Wuthering Waves Game",
  "cacheFolderName": "Wuthering Waves Game",
  "providerId": "auto",
  "locale": "zh-CN",
  "providerOptions": {}
}
```

`executablePath` 来自预设中用户填写的 EXE，可能是游戏本体，也可能是自制的直启桥接程序；`installDirectory` 来自预设的安装目录。Python 首先按 EXE 路径中由近到远的完整游戏目录段匹配，再按填写的安装目录由近到远匹配，最后按 EXE 完整文件名兜底；都未命中时返回 `unsupported_game`，不会根据 Steam AppID 猜测。匹配后 Python 从 `python/home_content/game_sources.json` 选择 Provider 及国服参数，忽略请求中可能过期的 `providerId` 和 `providerOptions`。映射表加载一次，使用字典查找，不扫描磁盘。`E:\Games\原神\Genshin Impact Game\YuanShen.exe` 优先命中最近的 `Genshin Impact Game`；自制 EXE 位于该目录内时也按原神路由。`cacheFolderName` 优先采用路径中识别出的游戏文件夹名称，其次是用户填写的安装目录末段，最后是稳定游戏标识。请求路径仅传给本机 Worker，不写入日志。

## 响应契约

```json
{
  "schemaVersion": 1,
  "requestId": "9dc1809421354f1c90bd02b512d5d7c4",
  "providerId": "kuro-launcher",
  "fetchedAt": "2026-09-12T12:00:00Z",
  "content": {
    "background": {
      "videoUrl": "https://example.invalid/background.mp4",
      "imageUrl": "https://example.invalid/background.webp",
      "localPath": null,
      "variants": [
        { "id": "animation-a", "videoUrl": "https://example.invalid/background.mp4", "imageUrl": "https://example.invalid/background.webp", "localPath": null }
      ]
    },
    "banners": [
      {
        "id": "banner-1",
        "title": "活动标题",
        "imageUrl": "https://example.invalid/banner.webp",
        "localPath": null,
        "targetUrl": "https://example.invalid/news/1",
        "startsAt": null,
        "endsAt": null
      }
    ],
    "news": [
      {
        "id": "news-1",
        "category": "活动",
        "title": "资讯标题",
        "summary": null,
        "imageUrl": null,
        "targetUrl": "https://example.invalid/news/1",
        "publishedAt": "2026-09-12T08:00:00Z"
      }
    ],
    "updateInfo": {
      "version": "1.0.0",
      "title": "版本更新",
      "summary": "更新内容摘要",
      "targetUrl": "https://example.invalid/update",
      "publishedAt": "2026-09-12T08:00:00Z"
    }
  },
  "errors": []
}
```

## 字段规则

### Background

- `videoUrl`：远程动画或视频地址，可为空。
- `imageUrl`：远程静态背景地址，可为空，并作为视频无法播放时的回退资源。
- `localPath`：Python 从本地启动器找到，或 C# 媒体缓存保存的绝对路径，可为空。缓存视频后仍保留原始 `videoUrl` 作为播放身份，避免播放中的动画因 HTTPS 地址变成本地路径而重启。
- 媒体缓存统一采用“有效 Provider 本地文件 → 已有远程缓存 → 新下载的远程资源”优先级；背景、视频候选和 Banner 已有通过存在性、扩展名及文件头校验的本地文件时，不再下载对应远程资源。本地文件失效后自动恢复远程缓存链。
- 异环由本机 Worker 在已匹配的安装目录附近读取 `NTELauncher/ResFilesM/<版本>/bgimgs/config.json`，把其中的视频写入 `localPath`、静态海报写入 `imageUrl`；只探测已知布局并限制相对路径留在 `bgimgs` 内。
- `variants`：可选的动画候选列表；每项有稳定 `id`、`videoUrl`、可选海报 `imageUrl` 和缓存 `localPath`。客户端每次启动为同一游戏选择一个候选，本次运行中保持不变；不含视频的静态图不进入此列表。
- 三个字段允许同时存在。显示优先级由 C# 服务层统一决定，不由页面分别判断。

### Banners

- `id` 在同一 Provider 内保持稳定，用于轮播定位和缓存更新。
- `imageUrl` 与 `localPath` 至少有一个可用。
- `targetUrl` 为空时 Banner 仍可展示，但不可点击。
- 时间字段统一使用 ISO 8601 UTC；没有明确时间时返回 `null`。

### News

- `id`、`title` 必填。
- `category`、`summary`、`imageUrl`、`targetUrl`、`publishedAt` 可为空。
- Provider 返回来源顺序；需要统一排序时由 Python 聚合层完成。

### UpdateInfo

- 整体可为空。
- 用于首页当前版本活动或更新入口，不代表 SteamCN-GameLauncher 自身的软件更新通知。

## Provider 标识

首页按公司选择 Provider，再按共享来源字典中的 `gameId` 和游戏参数选择该公司的具体游戏。旧版来源形态标识仍可用于读取已保存的配置；新增来源使用公司标识：

| Python 类 | providerId |
|---|---|
| `MiHoYoProvider` | `mihoyo`；旧 `hoyoplay-json` |
| `KuroProvider` | `kuro`；旧 `kuro-launcher` |
| `HypergryphProvider` | `hypergryph`；旧 `hypergryph-batch` |
| `PerfectWorldProvider` | `perfect-world`；旧 `perfect-world-hybrid` |
| `PaperGamesProvider` | `papergames`；旧 `nextjs-data` |
| `NetEaseProvider` | `netease`；旧 `netease-static-cms` |
| `IDreamSkyProvider` | `idreamsky` |
| `TencentProvider` | `tencent` |
| `LocalLauncherAssetProvider` | `local-launcher-asset` |

### 国服默认来源

SteamCN 内置适配游戏统一使用中国大陆来源。EXE 别名、安装目录别名、Provider 和厂商参数集中维护在
`python/home_content/game_sources.json`，由 Python 包装入 Worker，C# 内嵌同一文件用于即时判断是否显示首页：

| 游戏 | Provider | 默认来源 |
|---|---|---|
| 鸣潮 | `kuro` | 国服 GameStarter CDN，`G152` / `zh-Hans` |
| 原神、绝区零、崩坏：星穹铁道、崩坏 3 | `mihoyo` | 米哈游中国大陆 HoYoPlay，各游戏分别使用 `hk4e_cn`、`nap_cn`、`hkrpg_cn`、`bh3_cn` |
| 燕云十六声 | `netease` | `yysls.cn` 国服官网 CMS |
| 无限暖暖 | `papergames` | 官方启动器 `%LOCALAPPDATA%\\InfinityNikki Launcher\\cache\\images` 中最新且格式有效的 WebM；Banner 与资讯使用 `infinitynikki.nuanpaper.com` 国服站点 |
| 异环 | `perfect-world` | `yh.wanmei.com`、`games.wanmei.com` 和 `wmupd.com` 国服来源 |
| 明日方舟：终末地 | `hypergryph` | 鹰角国服 launcher，`appCode=6LL0KJuqHBVz33WK`、渠道 `1`、`zh-cn` |
| 卡拉彼丘 | `idreamsky` | 创梦天地国服启动器安装树中的 `CalabiYau\\ImageCache`，仅采用校验通过的本机 MP4/海报缓存 |
| 洛克王国：世界 | `tencent` | 腾讯国服启动器固定路径中校验通过的本地 MP4/PNG；Banner 与资讯优先读取实机确认的腾讯 CMC `serviceId=467` 启动器内容流，官网仅作回退 |

新增内置游戏时配置必须包含 `region=cn`；启动器加载配置时会验证这一约束。国际服来源不能作为 SteamCN 内置游戏的隐式回退。默认区域策略变更时必须同步递增 C# 首页缓存键版本，避免旧的国际服元数据在有效期内继续显示。

匹配名称以用户填写的 EXE 路径和安装目录中的完整游戏目录段为优先，EXE 文件名仅作兜底。字典包含上述游戏的常见中文安装目录名；《无限暖暖》属于叠纸混合来源，背景读取本机官方启动器缓存，Banner 与资讯使用已验证的官网 Next.js 数据。《卡拉彼丘》当前仅使用实机验证的国服启动器 `ImageCache` 动画，不把游戏内 `Content\\Movies` 视频或官网宣传片当作启动器背景。匹配到米哈游游戏后，`mihoyo` 再以该游戏的 `gameBiz` 选择专属首页内容；缺少有效游戏选择时返回错误，避免误显示旗下另一款游戏。目录名中的冒号在 Windows 路径中不可用，例如《崩坏：星穹铁道》使用 `崩坏星穹铁道` 作为目录别名。未匹配的路径不会借用其他游戏的 Provider。

`exeNames` 只记录游戏本体、正式启动器或实际承担启动链路的桥接 EXE；不包含崩溃上报、WebView、反作弊服务、SDK、安装器、更新器、备份和诊断程序。来源可以是本机安装链路，也可以是官方资料、发行平台启动配置或公开补丁清单。`matchNotes` 和 `matchSources` 记录版本、证据和未核实范围。多个游戏可使用同名启动器，目录匹配仍优先，脱离已识别目录的同名 EXE 不触发 Provider 选择。新增公司或游戏时按 `AGENTS.md` 的“新增公司或游戏的首页匹配字典”规则补充来源和两端离线测试。

资讯分类按各游戏返回的数据动态显示，不预设每个游戏都有固定的三个标签。每条游戏来源都配置 `newsCategoryLabels` 和 `newsCategoryOrder`，由该游戏已核对的官网或启动器来源决定名称和顺序；无限暖暖配置为“公告 / 新闻 / 活动”，其中来源的“资讯”显示为“新闻”；洛克王国：世界按官方启动器顺序显示“新闻资讯 / 公告”，仅在来源确有活动内容时追加“活动”。只显示本次确有内容的分类，未知分类追加显示；空内容时不造默认“资讯”标签。轮播图保持原始宽高比填满资讯栏，比例不一致时裁切边缘。分类按钮切换对应列表，条目和轮播图仅打开数据提供的 HTTPS 链接。

所有公司和游戏的本机采集共用一个 Python Worker。启动时若配置端口已被其他进程占用，本次会在空闲回环端口启动自己的 Worker，不复用可能过期的旧进程；页面使用本次 Worker 的实际端口。主程序正常退出时结束其进程树，Windows Job 对象也在主程序异常退出后结束该 Worker。用户自行启动的外部服务不属于本程序，不会被结束。

`providerId` 一旦进入用户配置便视为持久化标识。重命名 Python 类时不得直接更改已有标识，需要提供迁移或别名。

## 游戏截图路径契约

截图路径与厂商首页 Provider 解耦。C# 使用 `IGameScreenshotPathService` 按稳定 `gameId` 查询，Python 在 `python/home_content/screenshot_paths.py` 集中维护固定映射。

```json
{
  "schemaVersion": 1,
  "requestId": "screenshot-request-1",
  "gameId": "4162040",
  "screenshotPath": "{steamInstallPath}\\userdata\\{steamId}\\760\\remote\\4162040\\screenshots",
  "errors": []
}
```

- Python 可以写死每个已适配游戏的目录或路径模板，但映射只能集中在截图路径注册表中。
- `{steamInstallPath}` 和 `{steamId}` 由 C# 使用本机设置展开；Python 后端不得猜测用户机器上的绝对目录。
- C# 展开模板后必须规范化并验证路径，再交给截图页面读取。
- 未配置的 `gameId` 返回 `null`，不得猜测其他游戏的路径。

## C# 接入顺序

1. 建立 `Models/Home` DTO，并按 camelCase JSON 契约反序列化。
2. 首页 ViewModel 依赖 `IHomeContentService`，先使用空实现完成 UI。
3. 加入缓存实现，确保没有 Python 时首页仍可用。
4. 实现 `IHomeContentTransport`，处理 HTTP 或本机 Worker 生命周期和 JSON 错误。
5. 接入 Python Provider 注册表与第一个 Provider。
6. 用契约样本执行 Python 输出到 C# 反序列化的兼容测试。

## 本地缓存

客户端通过 `CachedHomeContentService` 装饰真实 `IHomeContentService`。页面和 Provider
不直接读写缓存。首页 JSON 元数据和媒体优先存放在软件安装目录；目录不可写时整体回退到用户目录：

```text
<软件目录>\HomeCache
└─ <游戏文件夹名称>
   ├─ metadata\<providerId>\<gameId>\*.json
   └─ media
      ├─ images\<URL-SHA256>.<ext>
      └─ videos\<URL-SHA256>.<ext>

<软件目录>\HomeState
└─ backgrounds\<gameId>\<providerId>\<locale>-<来源参数摘要>.json

回退：%LOCALAPPDATA%\SteamCN-GameLauncher\Cache\Home
状态回退：%LOCALAPPDATA%\SteamCN-GameLauncher\State\Home
```

- 同一请求在内存中复用 30 秒；JSON 元数据默认 20 分钟内视为新鲜。每个新进程首次命中某个游戏的磁盘缓存时，先立即展示缓存，再在后台检查一次 Provider；因此每次打开软件都能发现新的本地资源目录或远程 URL，而不阻塞首页。启动期不并发下载旧元数据中的缺失媒体；Provider 检查失败时才补齐旧媒体，避免旧下载晚到后覆盖新内容。
- 元数据过期后仍立即返回并标记 `IsStale=true`，随后在后台刷新。刷新失败不得覆盖最后一次成功内容。
- 每个请求键保留当前和上一份成功 JSON；超过保留期的元数据按最近访问时间清理。
- 媒体文件在每个稳定 gameId 子目录中按 URL 哈希去重。下载使用临时文件，完成 MIME、大小和文件签名校验后原子发布。
- 图片单文件默认上限 20 MB，视频单文件默认上限 300 MB；媒体总容量默认 1 GB，默认最长保留 30 天。
- `HomeContent` 磁盘副本保留远程 URL。返回 UI 前由媒体缓存把已有文件映射成 `file:` URI 或 Banner `localPath`，因此清理媒体后仍可回退远端资源。
- 远程背景通过实际下载、MIME、大小和文件签名校验后，将最后有效 URL 写入独立 `HomeState`。索引按 `gameId`、`providerId`、语言及来源参数摘要隔离，不包含本地媒体文件；Provider 暂时不下发背景且 `HomeCache` 已被删除时，可据此重新下载同一游戏的最后有效动画。
- 缓存容量、保留天数和手动清理入口位于设置页；清理首页缓存不得影响用户导入的 `Backgrounds` 图片，也不得删除 `HomeState`。只有明确的“重置首页内容记录”操作才允许同时删除最后有效背景索引。
- 所有远程媒体下载统一携带 `SteamCN-GameLauncher/<AppInfo.Version>` User-Agent，满足拒绝匿名客户端的 CDN，同时不发送用户标识、Cookie 或 Provider 私有凭据；需要 Referer、签名或鉴权的来源仍由对应 Provider 单独适配。
- Provider 返回的有效本地媒体路径优先于同一项目的远程媒体缓存；本地文件缺失、类型不符或文件头校验失败时才回退到远程缓存或下载远程 URL。该优先级统一适用于背景、背景变体和 Banner，不为单个游戏写特判。

### 动画解码与循环

- 首页动画画质跟随全局或首页外观档案保存，旧设置默认“自动”。两个 `MediaPlayer` 开启帧服务器，按媒体自身时间戳解码。默认使用 `CanvasSwapChainPanel` 和双缓冲 `CanvasSwapChain`。UI 线程挂接面板并管理播放器，独立线程按帧事件串行处理复制、裁切、缩放、过渡和 Present(1)。每路至多一个等待中的帧任务，空闲时阻塞等待。仍保留 CopyFrameToVideoSurface 到源尺寸纹理的复制。循环渐变直接交换旧纹理的所有权。
- 输出像素由窗口逻辑尺寸、RasterizationScale 和画质档位决定，按比例居中裁切，通过交换链变换映射回面板逻辑尺寸。UI 每 50 ms 批量取回带提交时间戳的统计和循环进度，最多保留最近 256 帧，统计积压不会阻塞呈现。尺寸检查间隔 300 ms。播放器释放在渲染队列中按顺序执行，旧播放器回调通过实例身份过滤。交换链初始化或绘制失败时本次运行回退到原有 Image + CanvasImageSource。
- 自动和画质优先最高输出 3840×2160，缩放时使用高质量三次插值。性能优先最高输出 1920×1080，使用线性插值。输出尺寸不改变源片细节和帧率，也不限制解码纹理大小。
- 本地 WebM 的系统轨道帧率可能偏低，启动器用内置 FFmpeg 在后台读取视频流的 fps，按路径、文件大小和修改时间缓存。切换或关闭时取消探测。未读到有效值时保留实际间隔统计，跳过基于帧率的漏帧估算和自适应降级。其他视频读取播放器轨道帧率。
- 首次显示前在海报下绘制预热帧。兼容渲染器启动前 5 秒优先调度 UI 帧回调，每路同时最多有一个任务排队。缺失的自定义图片不再反复交给解码器，每个文件只提示一次，下一次应用外观时重新检查文件是否已恢复。
- 播放统计记录各采样窗口内最长的帧提交间隔、回调间隔、渲染排队时间、复制、绘制、Present 调用耗时和循环回绕处的提交间隔，分别取最大值，并记录提交间隔 P95/P99。兼容路径记录合并的 UI 复制绘制耗时。慢帧指间隔超过标称帧间隔的 1.6 倍。估计漏帧数按慢帧间隔折算，合并回调单独计数，均不等于实际屏幕丢帧数。前 5 秒、慢帧、循环、自动调整和切换或暂停前写入日志，长时间平稳播放时约每 30 秒记录一次最近的采样窗口。
- 自动模式在首次显示和托盘恢复后跳过前 5 秒，每 3 秒检查一次 渲染提交帧率与间隔。连续两个周期提交帧率低于视频轨道标称值的 85%，或超过 15% 的间隔长于标称间隔的 1.6 倍，逐级将宽高缩至上一级的 75%，改用线性插值，最低约 720p。连续五个周期达到标称帧率的 96% 且长间隔占比低于 3% 时恢复一级。无法读取帧率时保留按窗口计算的尺寸。提交统计不代表屏幕实际刷新率。日志中的回调估算按已提交帧与合并通知数计算，只用于观察调度情况，不能测量硬件解码器实际吞吐量。
- 默认优先播放原始 WebM，性能优先可复用已有兼容副本。缓存 WebM 播放失败或缓存 MP4 检测到 10 位 H.264 时，使用独立的 `tools/ffmpeg.exe` 低优先级生成 8 位 H.264 MP4（CRF 18），保留源时间戳，仅为奇数边长补齐像素。副本保存在同一缓存目录，不改写游戏安装目录。播放失败时回退到海报或静态背景。
- 切换游戏时旧动画继续播放，新解码器在不可见槽位预热；客户端同时确认播放状态、播放进度、自然尺寸和帧服务器已成功复制真实帧后，才暂停旧解码器，并在同一输出表面内用 500 ms 缓动混合新旧帧，完成 200 ms 后释放旧解码器。时长至少 3 秒的本地 MP4 在片尾前 1.2 秒内用空闲槽预读，剩余 200 ms 内开始下一轮，收到新帧后提前交接，保留旧画面并在同一画布内混合 300 ms。交接可能使片尾缩短最多约 200 ms。独立渲染路径只使用备用播放器预读，不再同时为同一 MP4 预取重复播放列表项。预读未就绪或短片走原生循环。兼容渲染器新建的本地 MP4 仍保留播放列表循环。其他格式走原生循环。循环检测中，备用槽的回调间隔包含预读后等待播放的时间，画面连续性看提交间隔和循环间隔。窗口隐藏到托盘前暂停播放器，重新显示后重新执行首帧稳定检测再继续切换。首帧在四秒内仍未形成有效尺寸、连续播放进度和可复制帧时放弃该视频并回退静态背景。
- Debug 和 publish 共用 [Prepare-FFmpeg.ps1](../scripts/Prepare-FFmpeg.ps1) 管理 Gyan FFmpeg 9.1 Essentials（Windows x64）。首次构建下载固定版本 ZIP，缓存于 `.build/downloads`，解压前校验压缩包 SHA-256，只提取 FFmpeg。每次构建校验输出程序的 SHA-256 和版本。升级时同步更新脚本中的版本、两项摘要和 `packaging/FFmpeg-SOURCE.txt`。Python Worker 不依赖此工具。
- 设置页中“FFmpeg 视频工具”通过 `tools/ffmpeg.exe -version` 读取本机版本。上游版本来自 Gyan Windows Essentials 稳定版，成功查询结果在本机缓存 24 小时，点击“检查更新”立即刷新。默认关闭自动更新，未开启时仅在用户选择“立即更新”后安装。
- 开启 `AutoUpdateFFmpeg` 后立即检查。下次启动延迟 15 秒执行后台检查，保持运行时每 24 小时检查一次。下载前重新获取发布版本，按对应版本读取 Gyan 的 SHA-256，从 GyanD GitHub Release 下载 ZIP，校验后只提取指定的 ffmpeg.exe。临时程序版本与目标一致后在同目录替换，失败保留原文件。后续探测、转码使用新程序，已在播放的视频不重启。重新构建时仍按构建脚本的固定版本出包。
- 随运行时分发的 FFmpeg 构建启用了 GPL 组件（含 libx264）。分发安装包时需保留 FFmpeg 的许可与对应源码获取信息；上游说明见 [FFmpeg legal](https://ffmpeg.org/legal.html) 和 [Gyan 构建](https://www.gyan.dev/ffmpeg/builds/)。
- 并发的相同请求只允许一个真实刷新；页面通过 `IHomeContentRefreshSource` 接收后台刷新和媒体落盘结果。

## 原神与绝区零国服本体更新与预下载

设置页的“游戏更新与预下载”总开关对应 GameUpdatesEnabled，默认开启，旧配置缺少该字段时也开启。关闭后返回首页即生效，跳过游戏版本请求，隐藏游戏更新菜单和预下载入口，主按钮按原启动方式启动。已校验的缓存保留。此开关不控制启动器自身的软件更新，也不改变游戏内的更新行为。

Windows 国服正式渠道（zh-cn，YuanShen.exe，channel 与 sub_channel 都为 1）。2026-12-23 核对 [HoYoPlay 正式分支](https://hyp-api.mihoyo.com/hyp/hyp-connect/api/getGameBranches?launcher_id=jGHBHlcOq1&language=zh-cn) 和 Sophon getPatchBuild。接口为厂商内部接口，可能变化。测试样本见 python/tests/test_game_release.py 和 Tests/GameResource.Tests/Program.cs。

POST /v1/game-release 使用 v1 首页 envelope，providerId 为 game-release。Python 按配置的 game ID 和 biz 选择唯一分支，按游戏合并请求并缓存成功结果 60 秒。content.updateInfo.version 表示正式 main.tag，新增的可空字符串 preDownloadVersion 仅表示高于正式版的 pre_download.tag。无预下载或字段异常时该字段为空。预下载不改变启动方式，只有本体低于正式版时主按钮才切换到“更新游戏”，用户可确认下载并安装（实验性），也可打开指定的官方启动器。两款游戏均自行处理进入游戏后的热更新，无需第三方调度配置。

2026-12-31 核对绝区零国服 ZenlessZoneZero.exe（zh-cn，channel 与 sub_channel 均为 1），官方分支 nap_cn / x6znKlJ0xK。3.3.0 → 3.4.0 使用独立 CDN 的 /pclauncher/ 目录。除 game 和已安装语音外，还要合并数字章节及对应语音子分组。跨分组迁移的文件以新目标为准。安装会补齐已清理的剧情资源，不触碰 ZenlessZoneZero_Data/Persistent。未开放预下载时仅检测正式版，清单不兼容时请用官方启动器。

点击预下载后 C# 重新核对官方分支和 diff_tags，使用官方预下载分支参数请求 Sophon 差分清单。只处理配置中指定的官方 HTTPS CDN，限定清单大小，校验解压后的 MD5，按当前版本和已安装语音包筛选并去重。确认后并发下载，校验完成的文件放入游戏根目录 ldiff，保留已校验的完整文件供重试。任务内支持暂停及 Range 续传，取消时清理未完成的临时文件。不会修改 config.ini、已安装文件或 Persistent。无适用差分、清单异常或语音包无法识别时使用启动设置中的“打开官方启动器”。请勿同时运行两个更新任务。

正式更新由 C# 再次确认 main.tag、diff_tags 与 getPatchBuild 返回的版本。仅当官方提供本地版本对应的差分时才允许自主安装。复用 ldiff 中匹配的完整文件，补下载缺失或损坏的包。安装时校验本体及已安装语音的目标文件，按补丁偏移和长度复制新文件或使用 SharpHPatchZ 处理 HDIFF13。缺失或不匹配的源文件可按需使用 getBuild 目标清单，通过官方 CDN 获取 Zstd 分块并校验修复。不会访问游戏内实时调度服务，也不修改 YuanShen_Data/Persistent。

新版文件先写入同盘临时目录，预留差分包、变更文件和补丁切片空间。修复可能需要额外下载和空间。校验通过后才进入不可取消的替换阶段，只移除清单中与旧校验值匹配的废弃文件，最后更新 config.ini 的 game_version。替换失败按逆序尝试回滚。意外断电或回滚失败留下 pending 标记时，保留备份并提示通过官方启动器修复。当前不处理无适配差分的跨版升级、独立渠道 SDK 或插件升级。

2026-12-24 只读核对正式 7.3.0 对 7.2.0、7.1.0 的本体及中文语音差分清单和本体 getBuild 清单。GameResource.Tests 默认使用模拟响应和临时目录。可单独传入 --check-main 旧版本 正式版本进行只读联网检查。独立目录实测从 7.2.0 升级到 7.3.0 的主程序和资源索引，并使用官方分块补齐其他核心文件，45 个目标文件通过独立校验。尚未验证整套游戏资源升级和登录。

本次官方分支未开放预下载。只读验证了正式 7.3.0 对 7.2.0 的历史差分清单（游戏、中文、日文），预下载分支使用模拟响应测试。ldiff 路径参考 [Starward 的 Sophon 缓存处理](https://github.com/Scighost/Starward/blob/7970990a251f7dfffe3920204dda12beaa3dbf5e/src/Starward.GameInstall/Step/ChunkStepBase.cs)。尚未确认官方启动器复用缓存，正式更新时可能重新下载。
