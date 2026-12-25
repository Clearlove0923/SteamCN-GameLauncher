# 启动器窗口与首页自适应设计

本文保留原始设计和验收标准。下文中的计划和示例以实际实现为准。

## Debug 实现与验证

1. 已实现 [窗口策略](../Services/Windowing/LauncherWindowPolicy.cs)、[主窗口适配](../Views/Windows/MainWindow.Sizing.cs)、[首页布局计算](../Services/Windowing/HomeLayoutMetrics.cs) 和外观页五档全局设置。默认选择 100%，不开放自由拉伸。系统变化通过窗口消息、AppWindow 和 XamlRoot 事件处理，未额外创建 DisplayAreaWatcher。
2. 为保留现有 4K 效果，默认 1920 × 1080 外窗沿用原有首页像素尺寸和 DPI 换算。小窗口按空间切换紧凑布局，可用宽不足 720 DIP 或高不足 360 DIP 时用资讯按钮展开原控件。极小尺寸仍使用单行启动栏。未修改播放器、合成画布或视频缓存。
3. [自动化测试](../Tests/LauncherWindowPolicy.Tests/Program.cs) 包含 924 组窗口和 4620 组布局检查。独立配置下使用本地缓存动画，在 3840 × 2160、150% 缩放的同一显示器上将窗口宽度依次调整为 1920、1280、960、768、1920，齿轮中心均命中，播放槽位与请求号不变，视频帧时间持续前进。已验证导航到设置、外观、截图和游戏配置页。不同物理显示器间拖动、拔屏和长时间循环仍需实机复测。

## 1. 行为约定

1. 首次启动在 Windows 为窗口选择的显示器工作区居中。保持可拖动、可最小化、可关闭到托盘，继续禁止边缘拉伸与最大化。正常拖动后保留位置，切页、切游戏、修改背景均不移动窗口。
2. 默认采用分级尺寸。4K 保持现有 1920 × 1080 外窗，常见 1080p 改为 1280 × 720。低分辨率下允许占比高于 50%，给文字和按钮留出空间。屏幕英寸数不参与计算。
3. 工作区宽高各取 90% 作为外窗上限，给任务栏以外的桌面留白。保留 16:9 外窗，客户区因系统边框可能有几像素差异。若要求视频一像素也不裁切，须另选等比完整显示并接受黑边。本方案沿用铺满背景。
4. 第一期只做自动适配。第二期可增加全局 80%、90%、100%、110%、120% 档位，100% 表示自动推荐值。档位不开放自由拉伸。未确认前不新增设置或改写已有配置。
5. 现有 Python、Provider、首页 JSON、网络请求、缓存、更新器、背景裁切规格均保持原样。

## 2. 现状和改动边界

| 文件 | 当前行为 | 计划改动 |
|---|---|---|
| [Models/LauncherDimensions.cs](../Models/LauncherDimensions.cs) | 窗口与裁切共用 1920 × 1080 | 第一期保留常量供裁切使用，注释明确其为设计尺寸。窗口不再直接读取这两个值作为实际尺寸 |
| [MainWindow.xaml.cs](../Views/Windows/MainWindow.xaml.cs) | 构造时调用 ConfigureFixedWindow，直接 Resize，锁定拉伸和最大化 | 更名 ConfigureLauncherWindow，保留图标、托盘、关闭和标题栏逻辑，引入首次定位和订阅 |
| 新增 Services/Windowing/LauncherWindowPolicy.cs | 无 | 只做整数运算，不依赖 WinUI、显示器或进程全局状态 |
| 新增 MainWindow.Sizing.cs | 无 | 读取本窗口所在屏幕，合并事件，执行定位，退出清理 |
| [MainWindow.Tray.cs](../Views/Windows/MainWindow.Tray.cs) | Restore → Show → Activate → ResumeHomeMediaFromTray | 恢复时重新检查工作区，保留原有媒体恢复次序 |
| [MainWindow.xaml](../Views/Windows/MainWindow.xaml) | 背景在底层，设置在 FooterMenuItems，游戏列表横排 | 保留背景层，确保导航、浮层、标题按钮可点 |
| [LauncherHomePage.xaml.cs](../Views/Pages/LauncherHomePage.xaml.cs) 与 [XAML](../Views/Pages/LauncherHomePage.xaml) | 按截图像素除以 DPI 设置外框，再缩放按钮内容 | 改为依据实际空间布局，去掉重复变换，增加紧凑模式 |
| [HomeBannerAndNews.xaml](../Views/Controls/HomeBannerAndNews.xaml) | 已有 Viewbox 包裹设计画布 | 常规模式保留，紧凑模式支持可读字号的资讯视图 |
| [HomeVideoFrameRenderer.cs](../Services/Home/HomeVideoFrameRenderer.cs) 与 [MainWindow.Appearance.cs](../Views/Windows/MainWindow.Appearance.cs) | 固定合成画布、双槽混合、循环帧过渡 | 仅作回归检查，不从尺寸事件调用媒体逻辑 |

## 3. 尺寸计算与优先级

输入全部使用物理像素。按显示器完整宽高能容纳的最大 16:9 矩形选档，避免 3440 × 1440 按宽度误选 4K 档。工作区只负责限幅和定位，移动任务栏不会随意切档。各阈值均为建议产品参数。

| 显示器至少满足 | 默认外窗 | 示例 |
|---|---|---|
| 3840 × 2160 | 1920 × 1080 | 4K、3840 × 2400 |
| 2560 × 1440 | 1440 × 810 | 2560 × 1600、3440 × 1440 |
| 1920 × 1080 | 1280 × 720 | 1920 × 1200 |
| 1600 × 900 | 1120 × 630 | 1600 × 900 |
| 其他 | 960 × 540，按需继续缩小 | 1366 × 768、1280 × 720 |

用一个整数 k 表示 16k × 9k。先应用档位并四舍五入，再用工作区上限向下取整。尺寸偏差最多半个步长，限幅时不足一个步长。优先保证窗口在工作区内，不设置可能超出屏幕的硬下限。

```csharp
using System;

namespace SteamCNGameLauncher.Services.Windowing;

public readonly record struct BoundsPx(int X, int Y, int Width, int Height);

public static class LauncherWindowPolicy
{
    public static int NormalizePercent(int value) =>
        value is 80 or 90 or 100 or 110 or 120 ? value : 100;

    // work、current 和返回值都使用目标显示器内的局部坐标。
    // current 为 null 时居中，否则保留旧中心并把外窗约束到工作区。
    public static BoundsPx? Calculate(int screenW, int screenH, BoundsPx work,
        int percent = 100, BoundsPx? current = null)
    {
        if (screenW <= 0 || screenH <= 0 || work.Width <= 0 || work.Height <= 0)
            return null;

        int tier = Math.Min(screenW / 16, screenH / 9) switch
        {
            >= 240 => 120,
            >= 160 => 90,
            >= 120 => 80,
            >= 100 => 70,
            _ => 60
        };
        int wanted = (tier * NormalizePercent(percent) + 50) / 100;
        int cap = (int)Math.Min(9L * work.Width / 160, 9L * work.Height / 90);
        int k = Math.Min(wanted, cap);
        if (k < 1) return null;

        int w = 16 * k, h = 9 * k;
        var anchor = current ?? work;
        int x = anchor.X + (anchor.Width - w) / 2;
        int y = anchor.Y + (anchor.Height - h) / 2;
        return new BoundsPx(
            Math.Clamp(x, work.X, work.X + work.Width - w),
            Math.Clamp(y, work.Y, work.Y + work.Height - h), w, h);
    }
}
```

例如 1920 × 1080、底部任务栏占 48 px，工作区为 (0, 0, 1920, 1032)，初始矩形为 (320, 156, 1280, 720)，底边距任务栏 156 px。左侧任务栏占 48 px 时结果为 (344, 180, 1280, 720)。1024 × 768、工作区 1024 × 720 时，90% 宽度上限使窗口收至 912 × 513。

这里的 90% 是尺寸上限。用户手动移动后允许贴边，松手后校正越界部分。分辨率切换过程中读到无效尺寸时保留原窗口，待下一次有效通知重试。首次定位失败则在激活时重试并记录原因。

## 4. WinUI 接入和多屏定位

[AppWindow.Resize 使用物理像素](https://learn.microsoft.com/en-us/windows/apps/develop/ui/manage-app-windows)。[WorkArea](https://learn.microsoft.com/en-us/windows/windows-app-sdk/api/winrt/microsoft.ui.windowing.displayarea.workarea?view=windows-app-sdk-1.8) 已扣除任务栏，原点相对于所在显示器。[MoveAndResize 的双参数重载](https://learn.microsoft.com/en-us/windows/windows-app-sdk/api/winrt/microsoft.ui.windowing.appwindow.moveandresize?view=windows-app-sdk-1.8) 接受显示器内坐标。不要重复扣任务栏、重复加副屏偏移或再乘 DPI。

在原 ConfigureFixedWindow 中删除固定 Resize 行，先设置 presenter，再调用 ApplyWindowBounds(true)，最后挂接监听。MainWindow.Sizing.cs 的核心片段如下。

```csharp
private void ApplyWindowBounds(bool center)
{
    if (_appWindow is not { } app) return;
    if (app.Presenter is OverlappedPresenter p &&
        p.State == OverlappedPresenterState.Minimized) return;

    var area = DisplayArea.GetFromWindowId(app.Id, DisplayAreaFallback.Nearest);
    if (area is null) return;
    var outer = area.OuterBounds;
    var work = area.WorkArea;
    var pos = app.Position;
    var size = app.Size;
    var current = new BoundsPx(pos.X - outer.X, pos.Y - outer.Y,
                               size.Width, size.Height);
    var next = LauncherWindowPolicy.Calculate(outer.Width, outer.Height,
        new BoundsPx(work.X, work.Y, work.Width, work.Height),
        100, center ? null : current);
    if (next is not { } r || r == current) return;
    app.MoveAndResize(new Windows.Graphics.RectInt32(r.X, r.Y, r.Width, r.Height), area);
}
```

引入 Microsoft.UI.Windowing 与 SteamCNGameLauncher.Services.Windowing。外层调度器负责下列生命周期，片段省略异常处理、事件和日志。

| 触发 | 处理 |
|---|---|
| 首次构造 | 显示前先居中，保留 IsResizable=false、IsMaximizable=false。WindowRoot.Loaded 后核对系统最终尺寸并订阅 XamlRoot.Changed |
| AppWindow.Changed | 只关注 DidPositionChange、DidSizeChange、DidPresenterChange。以约 150 ms 单次 DispatcherQueueTimer 合并通知，回调重新取当前屏幕。原生移动期间只标记待处理，收到 WM_EXITSIZEMOVE 再执行，避免拖到一半被拉回 |
| 进入或离开原生移动 | 在现有 HWND 上用 SetWindowSubclass 观察 WM_ENTERSIZEMOVE / WM_EXITSIZEMOVE，保留委托强引用，始终调用 DefSubclassProc，退出或 WM_NCDESTROY 时 RemoveWindowSubclass。若未能挂接，记录并回退到停止移动后检查 |
| 屏幕热插拔、分辨率或任务栏改变 | UI 线程创建 [DisplayArea.CreateWatcher](https://learn.microsoft.com/en-us/windows/windows-app-sdk/api/winrt/microsoft.ui.windowing.displayarea.createwatcher?view=windows-app-sdk-1.8)，监听 Added、Removed、Updated 后 Start。另在 WM_SETTINGCHANGE 和窗口重新激活时复核。拔屏后由 Nearest 决定落点 |
| DPI 改变 | 保留 app.manifest 的 PerMonitorV2。XamlRoot.Changed 比较前后 RasterizationScale 和实际尺寸，变化时重排并复核外窗。不拦截系统 DPI 默认处理 |
| 托盘与最小化 | 隐藏期间仅标脏。RestoreFromTray 在 presenter.Restore() 后、Show() 前允许一次显式检查，激活后再核对。普通最小化恢复也处理。不要拿最小化坐标当旧位置 |
| 退出 | Closed 中停止计时器和 watcher，解绑所有事件与窗口子类。已排队回调检查关闭标志。托盘隐藏不销毁监听 |

所有窗口调用回到 DispatcherQueue，合并时优先保留首次居中请求。记录最近一次目标、屏幕和工作区，防止系统最小尺寸约束导致重复请求。若实际外窗与目标仍不同，最多补偿一次，记录实际尺寸并按实际客户区重排。相同屏幕内合法平移时计算结果与 current 相等，不触发移动。副屏验证例子为桌面原点 (−1920, 0)，局部 x=320 对应桌面 x=−1600。

## 5. 首页布局和 DPI

### 5.1 坐标与换算

外窗用 px。XAML 的 ActualWidth、ActualHeight、Margin、Width、FontSize 均按 DIP 使用。取 WindowRoot 实际布局尺寸算整窗比例，取 LauncherHomePage 的 ActualWidth/Height 判断内容是否放得下，后者已扣除导航占用，不再减一次侧栏。保留页面构造中的 SizeChanged，Loaded 后和档案变化时也调用 ApplyLayoutProfile。尚未完成布局时先返回，禁止在每次 SizeChanged 里重新导航。

以下为 ApplyLayoutProfile 中的换算示例。可通过 XamlRoot.Content 读取根元素，若外层有额外宿主则由主窗口传递 WindowRoot 的实际尺寸。

```csharp
if (XamlRoot?.Content is not Microsoft.UI.Xaml.FrameworkElement root ||
    root.ActualWidth <= 0 || root.ActualHeight <= 0 ||
    ActualWidth <= 0 || ActualHeight <= 0) return;

var p = _layoutProfiles.Resolve(profileId);
double s = Math.Min(root.ActualWidth / 1920d, root.ActualHeight / 1080d);
double newsW = p.NewsWidth * s, newsH = p.NewsHeight * s;
double dockW = (2 * p.StartButtonWidth + p.LaunchMenuButtonWidth + 24) * s;
double requiredW = p.NewsLeft * s + newsW + 16 + dockW + p.LaunchRight * s;
bool compact = requiredW > ActualWidth ||
    newsH + p.NewsBottom * s + 48 > ActualHeight ||
    15 * s < 12 || p.StartButtonHeight * s < 40;
```

以客户区近似外窗为例，1920 × 1080、150% 时根尺寸约 1280 × 720 DIP，s≈0.667，576 设计像素对应 384 DIP 即 576 px。1280 × 720、150% 时 s≈0.444，15 的资讯字号直接缩放只有约 6.7 DIP。由此可见只等比缩小会让正文难读。12 DIP 和 40 DIP 是本方案建议的可读性阈值，需实机校准。4K 高 DPI 也可能触发文字重排，保证外窗大小，不承诺逐像素复刻旧字体。

### 5.2 常规模式

1. NewsPanel 外框设为 newsW × newsH，左下边距为 p.NewsLeft × s、p.NewsBottom × s。HomeContentPanel.LayoutWidth、LayoutHeight、BannerHeight 继续用原始档案值，让现有 Viewbox 只缩放一次。外框圆角为 14 × s。
2. LaunchDock 右下角按档案偏移乘 s。保留 PlayTimeButton 和启动组合按钮的原有事件、名称、Flyout 和可用状态。两个主按钮宽高、菜单宽度、外层 LaunchDock.Spacing 和内部 LaunchButtonRow.Spacing 都按设计值乘 s，圆角按计算后的高度取半。默认档案两处间距均按 12 计，组合背景必须连续。
3. 删除 CreateDisplayScaleTransform 和三个 RenderTransform 赋值。按钮内部图标、容器、字体、Spacing 按原始 XAML 数值乘 s，或给每个按钮内部的设计内容套一个 Viewbox 并指定原始画布宽高，二选一。背景和命中框须随实际按钮布局。每次都从档案重新计算，禁止对当前 Width 累乘。
4. 仅在模式变化时切换模板，恢复常规模式时清理紧凑模式的 Visibility、Margin、尺寸和 Grid 行列设置。不要把 WindowRoot、标题栏或整个 NavigationView 放入 Viewbox。

### 5.3 紧凑模式

紧凑模式优先保证启动、启动设置、时长、资讯和左侧设置均可操作。以下建议以页面可用 DIP 判断，不能直接比较显示器分辨率。

| 条件 | 布局 |
|---|---|
| 可用宽 ≥ 720 且高 ≥ 360 | 左下资讯宽 320 至 400，右下启动区宽 300，两侧各留 16，间隔至少 16。资讯宽上限取 min(400, 可用宽 − 348)，高度不超过可用高减 64 |
| 宽 < 720 或高 < 360 | 底部单行放资讯入口、时长图标、开始游戏和菜单。资讯入口打开页面内可滚动面板，保留关闭入口和键盘焦点返回。用户关闭资讯时入口同步隐藏 |
| 宽 < 360 或高 < 240 | 底部改成两行，时长与资讯在上，启动和菜单在下。极矮时内容区可滚动，系统按钮和导航独立保留 |

紧凑启动区可分配 100、8、144、48 DIP 给时长、留白、开始和菜单，按钮高度 44。更窄时隐藏装饰图标、时长改为图标加提示，保留 AutomationProperties.Name。长游戏状态文字用 TextTrimming 和完整提示，禁用状态仍由原逻辑控制。

资讯紧凑模板直接按 DIP 排版，正文建议 13 至 14，分类和新闻行高至少 32。先缩 Banner，再滚动新闻列表。复用 HomeBannerAndNews 的数据、当前索引、五秒轮播、悬停暂停和链接校验。将同一个控件放在页面 Grid 中切换行列、层级、可见性，不同时挂载两个副本。狭窄模式对用户可见的变化是资讯可能需点开，需在评审时确认。

## 6. 导航和其他页面

1. MainWindow.xaml 保持设置为 FooterMenuItems 末项。侧栏常规 68 DIP，狭窄时建议 48 DIP。集中更新 NavView.CompactPaneLength、SidebarBackdrop.Width、GameLibraryOverlay.Margin 和 TitleDragRegion.Margin，保留游戏浮层 1 DIP 命中重叠。标题栏系统按钮保留区按 AppWindow.TitleBar.RightInset 转 DIP 并留余量。验证更新角标和浮层不被拖动区域拦截。
2. 当前游戏浮层 MaxWidth=1600 且横排。按根宽减侧栏和留白设置上限，内部横向滚动，添加游戏按钮放在滚动区外。若导航高度不足以同时容纳菜单与页脚，主菜单滚动，固定保留设置入口。实测 NavigationView 默认模板仍裁切时，将设置移到独立底行并复用 NavigateToSettings 的选择与未保存检查，避免出现两个设置入口。
3. SettingsPage、AppearanceSettingsPage、CustomManifestPage、WutheringWavesPage 已有 ScrollViewer，优先调整横向表单。用页面 SizeChanged 切换 Grid 行列，窄于 680 DIP 时标题和输入框上下排，清理会撑宽父级的 MinWidth。避免嵌套整页滚动。
4. ScreenshotGalleryPage 的日期、游戏和排序控件当前宽度分别为 170、至少 220、150。窄屏拆成多行，保留 GridView 自身滚动和虚拟化。检查 SettingsPage.xaml.cs 和 WutheringWavesPage.xaml.cs 的 520 DIP 对话框最小宽度，限制为根可用宽减留白，内容过高时正文滚动，底部操作不滚出窗口。
5. 背景裁切对话框只调整预览框上限。Services/Appearance/BackgroundCropRenderer.cs 与 Tests/BackgroundCrop.Tests 的输出仍为 1920 × 1080。检查裁切预览指针坐标与存储坐标一致。

## 7. 动画播放保护

MediaPlayer 按视频原始大小解码，CopyFrame 按视频尺寸创建槽位纹理，DrawCover 居中裁切至 1920 × 1080，HomeBackdropVideoFrame 通过 UniformToFill 显示。尺寸变化只影响最后的显示区域。静态图和加载图沿用相同对齐方式。

1. 尺寸回调不改 _videoRequest、_activeVideoSlot、播放位置、CanvasImageSource 或缓存文件，不调用 ApplyHomeBackdrop、ApplyAppearance、播放器释放或重新加载首页。原有切游戏、失败回退、托盘暂停与恢复、真正退出时的释放仍由现有代码负责。
2. 等比铺满可能在客户区比例略有差异时裁边，检查人物、标语和过渡帧位置。窗口缩小不会自动降低解码和合成成本。跨显卡拖动可能触发设备异常，需观察现有错误日志和静态回退，不预先承诺零黑帧。
3. 调试时仅在适配前后记录屏幕尺寸、工作区、DPI、外窗、客户区、模式、视频请求号、活动槽位和播放位置。禁止逐帧写日志或保存带参数的媒体地址。排除自然循环和主动切游戏后，比较请求号及播放位置连续性。

## 8. 第二期可选档位

在 [AppearanceSettings](../Models/AppearanceSettings.cs) 派生类中增加全局属性，不放入 AppearanceProfile 或 Pages。旧配置缺失字段自动为 100。AppearanceService 构造加载后用 NormalizePercent 校正非法数字。不要在读旧配置时马上保存。

```csharp
public int WindowScalePercent { get; set; } = 100;
```

在 [AppearanceSettingsPage.xaml](../Views/Pages/AppearanceSettingsPage.xaml) 的 Status 后、背景应用范围之前插入控件。

```xml
<ComboBox x:Name="WindowScaleSelector" Header="启动器窗口大小"
          SelectionChanged="WindowScaleSelector_SelectionChanged">
    <ComboBoxItem Tag="80" Content="80%"/>
    <ComboBoxItem Tag="90" Content="90%"/>
    <ComboBoxItem Tag="100" Content="100%（自动推荐）"/>
    <ComboBoxItem Tag="110" Content="110%"/>
    <ComboBoxItem Tag="120" Content="120%"/>
</ComboBox>
```

1. AppearanceService 增加专用 WindowScaleChanged 事件和 SetWindowScalePercent 方法。相同值直接返回。不同值先保存旧值，更新 Settings.WindowScalePercent 后调用现有 Save()，成功才发送事件，失败恢复旧值并由页面 Report 提示。初始化选择和失败回滚使用布尔标志防止递归。
2. 主窗口订阅专用事件，调用合并调度器，传入已校正档位替换第 4 节的 100。退出解绑。不要为缩放调用 Preview()，该方法会触发通用 Changed 和 ApplyAppearance。
3. 档位只作用于外窗一次，首页从实际尺寸重新计算。受工作区限制时显示“已按当前屏幕可用空间调整”，保留用户选择，换到大屏后恢复。提供一键恢复 100% 的入口。若仅交付第一期，本节全部跳过。

## 9. 验证、交付与回退

### 9.1 可复现的自动化检查

本次已将第 3 节代码抽出，使用临时 .NET 8 控制台项目独立编译。11 种分辨率 × 4 种任务栏位置 × 7 个档位输入 × 3 个初始位置共 924 组组合通过，并额外核对默认宽度、居中示例和无效输入。该结果仅覆盖整数算法。未编译 WinUI 接入片段，也未执行显示器和动画实测。

实施时按 Tests/BackgroundCrop.Tests 的结构新增 Tests/LauncherWindowPolicy.Tests，链接纯计算文件。加入第 3 节样例和下列断言，失败返回非零退出码。

```csharp
Check(r.Width * 9 == r.Height * 16, "16:9");
Check(r.Width * 10 <= work.Width * 9 && r.Height * 10 <= work.Height * 9, "cap");
Check(r.X >= work.X && r.Y >= work.Y &&
      r.X + r.Width <= work.X + work.Width &&
      r.Y + r.Height <= work.Y + work.Height, "work area");
Check(LauncherWindowPolicy.Calculate(w, h, work, percent, r) == r, "stable");
```

矩阵使用 3840×2160、3440×1440、2560×1600、2560×1440、1920×1200、1920×1080、1600×900、1366×768、1280×720、1024×768、1080×1920。任务栏分别从上下左右扣 48 px。档位为五个合法值和 0、133。初始位置为 null、(−400,−500,1920,1080)、(5000,5000,960,540)。补充测试切档阈值前后 1 px、工作区为零、顶部任务栏偏移、DPI 变化时布局切换、配置默认值和保存失败。

实施后的 PowerShell 验证命令如下。新测试项目创建后执行。

```powershell
dotnet build SteamCN-GameLauncher.sln --configuration Debug -p:Platform=x64
if ($LASTEXITCODE -ne 0) { throw '主程序构建失败' }
$root = Join-Path $PWD 'bin\x64\Debug\net8.0-windows10.0.19041.0\Tests'
foreach ($name in 'LauncherWindowPolicy.Tests', 'BackgroundCrop.Tests', 'HomeContentContract.Tests') {
    $out = Join-Path $root $name
    dotnet build "Tests\$name\$name.csproj" --configuration Debug "-p:OutDir=$out"
    if ($LASTEXITCODE -ne 0) { throw "$name 构建失败" }
    dotnet (Join-Path $out "$name.dll")
    if ($LASTEXITCODE -ne 0) { throw "$name 测试失败" }
}
```

### 9.2 实机验收

| 场景 | 通过条件 |
|---|---|
| 1080p，100% / 125% / 150%，底部任务栏 | 默认 1280 × 720，鼠标点到左下齿轮并进入设置，Tab 可达，启动菜单可展开 |
| 4K，150% / 175% / 200% | 默认 1920 × 1080，比较原版截图，检查布局重排、文字、背景主体和标题按钮 |
| 1366 × 768、1280 × 720，100% / 125% | 设置、资讯、时长、启动入口均可达，长列表和对话框能滚到最后一项，输入框无横向截断 |
| 16:10、超宽屏、竖屏、负坐标副屏 | 正确选档、无拉伸、定位到正确显示器，不跨任务栏 |
| 手动拖动、左右任务栏、修改缩放、拔屏和托盘恢复 | 同屏合法位置不跳回中心，跨屏松手后只做必要调整，无来回抖动，仍不能拉伸和最大化 |
| 动画播放中跨屏、循环至少三次、切游戏十次、快速切页 | 尺寸变化不重新发起内容请求，不重置播放，无持续黑屏、画面冻结或反复创建设备资源 |
| 动画关闭、无视频、损坏视频、断网、已有裁切背景 | 回退可见，用户的显示偏好和裁切数据不变，无额外下载 |
| 选配档位、配置只读、重启 | 选项正常恢复，保存失败有提示，切页不会导致窗口改变 |

### 9.3 实施顺序

1. 先落地纯计算、单测和窗口生命周期，再在同一交付中完成首页紧凑布局与导航修正。仅缩外窗的中间版本不发布。
2. 补齐其他页面、对话框和多屏回归。保留 4K 与 1080p 对比截图，记录实际客户区、缩放和任务栏位置。以真实点击齿轮和视频连续播放作为发布验收项。
3. 另行评审缩放档位。档位有问题时禁用选择器并固定传 100，保留工作区限幅。事件异常时可先停用主动监听，保留启动、激活和托盘恢复检查。不要把固定 1920 × 1080 作为小屏回退。
