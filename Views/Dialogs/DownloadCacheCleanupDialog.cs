using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SteamCNGameLauncher.Services;

namespace SteamCNGameLauncher.Views.Dialogs;

/// <summary>逐项选择缓存删除和 ACF 复位，默认不选中任何操作。</summary>
internal sealed class DownloadCacheCleanupDialog : ContentDialog
{
    private readonly List<(CheckBox Box, SteamDownloadCacheItem Item)> _rows = [];
    private readonly TextBlock _selectionText = new()
    {
        FontWeight = FontWeights.SemiBold,
        VerticalAlignment = VerticalAlignment.Center,
    };

    public IReadOnlyList<SteamDownloadCacheItem> SelectedItems { get; private set; } =
        Array.Empty<SteamDownloadCacheItem>();

    public DownloadCacheCleanupDialog(SteamDownloadCacheScanResult scan)
    {
        Title = "清理下载缓存";
        PrimaryButtonText = "清理所选";
        CloseButtonText = "取消";
        DefaultButton = ContentDialogButton.Close;
        IsPrimaryButtonEnabled = false;
        Resources["ContentDialogMaxWidth"] = 720d;

        var root = new StackPanel { Spacing = 10 };
        root.Children.Add(new TextBlock
        {
            Text = "只勾选确定要放弃的下载。删除缓存与复位 ACF 可分别选择。复位前会备份 ACF，保留 BuildID 和 Depot。缓存删除后无法恢复。",
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            FontSize = 12,
        });

        if (scan.Errors.Count > 0)
        {
            root.Children.Add(new InfoBar
            {
                Severity = InfoBarSeverity.Warning,
                IsOpen = true,
                IsClosable = false,
                Title = "部分项目已跳过",
                Message = string.Join("\n", scan.Errors.Take(2)) + (scan.Errors.Count > 2 ? $"（共 {scan.Errors.Count} 项）" : ""),
            });
        }

        root.Children.Add(_selectionText);

        var list = new StackPanel { Spacing = 8 };
        foreach (var item in scan.Items)
        {
            var box = new CheckBox { IsChecked = false, HorizontalAlignment = HorizontalAlignment.Stretch };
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
                Text = item.IsReset ? "仅复位 ACF" : item.Kind == SteamDownloadCacheKind.Downloading ? "下载目录" : "临时目录",
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            });
            content.Children.Add(header);
            content.Children.Add(new TextBlock
            {
                Text = $"AppID {item.AppId} · {item.Status}"
                    + (item.IsReset ? "" : $" · {SteamDownloadCacheService.FormatBytes(item.Bytes)} · {item.FileCount} 个文件"),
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
    }

    private void UpdateSelection()
    {
        var selected = _rows.Where(row => row.Box.IsChecked == true).Select(row => row.Item).ToList();
        var bytes = selected.Sum(item => item.Bytes);
        var resets = selected.Count(item => item.IsReset);
        _selectionText.Text = $"删除 {selected.Count - resets} 项缓存（{SteamDownloadCacheService.FormatBytes(bytes)}） · 复位 {resets} 个 ACF";
        PrimaryButtonText = selected.Count > 0 && resets == selected.Count ? "复位所选" : "清理所选";
        IsPrimaryButtonEnabled = selected.Count > 0;
    }
}