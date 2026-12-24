using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SteamCNGameLauncher.Services;

namespace SteamCNGameLauncher.Views.Dialogs;

/// <summary>
/// 「配置更新」页的下载缓存清理对话框：仅展示已添加游戏的残留缓存条目，
/// 默认全部勾选，可选择性清理，并在 ACF 存在未复位下载状态时提供同步复位选项。
/// </summary>
internal sealed class DownloadCacheCleanupDialog : ContentDialog
{
    private readonly List<(CheckBox Box, SteamDownloadCacheItem Item)> _rows = [];
    private readonly CheckBox? _resetCheckBox;
    private readonly TextBlock _selectionText = new()
    {
        FontWeight = FontWeights.SemiBold,
        VerticalAlignment = VerticalAlignment.Center,
    };

    public IReadOnlyList<SteamDownloadCacheItem> SelectedItems { get; private set; } =
        Array.Empty<SteamDownloadCacheItem>();

    public bool ResetAcfState { get; private set; }

    public DownloadCacheCleanupDialog(SteamDownloadCacheScanResult scan, bool steamRunning)
    {
        Title = "清理下载缓存";
        PrimaryButtonText = "清理所选";
        CloseButtonText = "取消";
        DefaultButton = ContentDialogButton.Close;
        Resources["ContentDialogMaxWidth"] = 720d;

        var root = new StackPanel { Spacing = 10 };
        root.Children.Add(new TextBlock
        {
            Text = "仅扫描已添加到 SteamCN 助手的游戏，清理其 steamapps\\downloading\\<AppID> 与 "
                + "steamapps\\temp\\<AppID> 残留缓存；不会删除游戏本体、ACF 或未添加游戏的缓存。",
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            FontSize = 12,
        });

        if (steamRunning)
        {
            root.Children.Add(new InfoBar
            {
                Severity = InfoBarSeverity.Warning,
                IsOpen = true,
                IsClosable = false,
                Title = "Steam 正在运行",
                Message = "建议先完全退出 Steam 再清理，避免客户端继续写入下载目录。",
            });
        }

        if (scan.Errors.Count > 0)
        {
            root.Children.Add(new InfoBar
            {
                Severity = InfoBarSeverity.Warning,
                IsOpen = true,
                IsClosable = false,
                Title = "部分缓存目录未纳入清理",
                Message = string.Join("\n", scan.Errors),
            });
        }

        root.Children.Add(_selectionText);

        var list = new StackPanel { Spacing = 8 };
        foreach (var item in scan.Items)
        {
            var box = new CheckBox { IsChecked = true, HorizontalAlignment = HorizontalAlignment.Stretch };
            var content = new StackPanel { Spacing = 2 };
            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            header.Children.Add(new TextBlock
            {
                Text = item.GameName,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 360,
            });
            header.Children.Add(new TextBlock
            {
                Text = item.Kind == SteamDownloadCacheKind.Downloading ? "下载目录" : "临时目录",
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            });
            content.Children.Add(header);
            content.Children.Add(new TextBlock
            {
                Text = $"AppID {item.AppId} · {SteamDownloadCacheService.FormatBytes(item.Bytes)}"
                    + $" · {item.FileCount} 个文件"
                    + (item.AcfNeedsStateRepair ? " · ACF 下载状态未复位" : ""),
                FontSize = 12,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                TextWrapping = TextWrapping.Wrap,
            });
            content.Children.Add(new TextBlock
            {
                Text = item.Path,
                FontSize = 11,
                FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                TextWrapping = TextWrapping.Wrap,
            });
            box.Content = content;
            box.Checked += (_, _) => UpdateSelection();
            box.Unchecked += (_, _) => UpdateSelection();
            _rows.Add((box, item));

            var card = new Border
            {
                Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 4, 8, 4),
                Child = box,
            };
            list.Children.Add(card);
        }

        if (scan.Items.Any(item => item.AcfNeedsStateRepair))
        {
            _resetCheckBox = new CheckBox
            {
                IsChecked = true,
                Content = "同时复位所选游戏的 ACF 下载状态（保留 BuildID 与 Depot，写入前自动备份）",
            };
            root.Children.Add(_resetCheckBox);
            root.Children.Add(new TextBlock
            {
                Text = "复位 ACF 后需要完全重启 Steam 才会生效；取消勾选则只删除上面的残留缓存文件。",
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            });
        }

        root.Children.Add(new ScrollViewer
        {
            Content = list,
            MaxHeight = 340,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        });

        Content = root;
        PrimaryButtonClick += OnPrimaryButtonClick;
        Opened += (_, _) => UpdateSelection();
    }

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var selected = _rows
            .Where(row => row.Box.IsChecked == true)
            .Select(row => row.Item)
            .ToList();
        if (selected.Count == 0)
        {
            args.Cancel = true;
            UpdateSelection();
            return;
        }
        SelectedItems = selected;
        ResetAcfState = _resetCheckBox?.IsChecked == true;
    }

    private void UpdateSelection()
    {
        var selected = _rows.Where(row => row.Box.IsChecked == true).Select(row => row.Item).ToList();
        var bytes = selected.Sum(item => item.Bytes);
        _selectionText.Text = selected.Count == 0
            ? "未选择任何缓存条目"
            : $"已选择 {selected.Count} 项，共 {SteamDownloadCacheService.FormatBytes(bytes)}"
                + (selected.Count == _rows.Count ? $"（全部 {_rows.Count} 项）" : $"（共 {_rows.Count} 项）");
        IsPrimaryButtonEnabled = selected.Count > 0;
    }
}