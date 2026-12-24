using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SteamCNGameLauncher.Models;
using SteamCNGameLauncher.Services;
using SteamCNGameLauncher.Views.Dialogs;
using Windows.UI;

namespace SteamCNGameLauncher.Views.Pages;

/// <summary>
/// 「配置更新」页：列出所有已保存游戏，一键检测本机 Steam 配置文件（appmanifest_*.acf）
/// 与已保存预设是否有更新，并支持行内更新与一键更新全部。
/// </summary>
public sealed partial class ConfigUpdatePage : Page
{
    private readonly SettingsService _settingsService = new();
    private readonly CustomManifestService _customManifestService = CustomManifestService.Instance;
    private readonly ConfigUpdateCheckService _checkService = new();
    private readonly SteamConfigUpdateService _updateService = new();
    private readonly SteamRestartService _restartService = new();
    private readonly SteamDownloadCacheService _cacheService = new();
    private readonly ObservableCollection<ConfigUpdateRow> _rows = [];

    private WorkSession? _work;
    private bool _active;
    private bool _restarting;
    private bool _cacheBusy;
    private string _cacheStage = "";
    private readonly Dictionary<string, string> _pendingChecks = new(StringComparer.OrdinalIgnoreCase);
    private string _restartStage = "";

    public ConfigUpdatePage()
    {
        InitializeComponent();
        UpdateList.ItemsSource = _rows;
        Loaded += async (_, _) =>
        {
            _active = true;
            try
            {
                ReloadRows();
                // 进入页面时自动检测尚未检测的游戏；用户可随时点击「检测配置更新」强制重检。
                await CheckRowsAsync(_rows.Where(row => row.Result == null).ToList());
            }
            catch (Exception ex)
            {
                Log("[配置更新][错误] 初始化页面失败：" + ex);
                ShowStatus("读取配置失败", "读取已保存的游戏配置时出错：" + ex.Message, InfoBarSeverity.Error);
            }
        };
        Unloaded += (_, _) =>
        {
            _active = false;
            CancelWork();
            UpdateButtons();
        };
    }

    private bool IsBusy => _work != null || _restarting || _cacheBusy;

    private void ReloadRows()
    {
        var presets = _customManifestService.GetSidebarItems();
        _rows.Clear();
        foreach (var preset in presets) _rows.Add(new ConfigUpdateRow(preset));
        EmptyState.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateButtons();
    }

    private ConfigUpdateRow? FindRow(string presetId) =>
        _rows.FirstOrDefault(row => string.Equals(row.PresetId, presetId, StringComparison.OrdinalIgnoreCase));

    private WorkSession? TryBeginWork()
    {
        if (IsBusy || !_active) return null;
        _work = new WorkSession();
        return _work;
    }

    private void EndWork(WorkSession work)
    {
        if (!ReferenceEquals(_work, work)) return;
        _work = null;
        UpdateButtons();
    }

    private void CancelWork()
    {
        var work = _work;
        _work = null;
        if (work == null) return;
        try { work.Cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void UpdateButtons()
    {
        var busy = IsBusy;
        RefreshButton.IsEnabled = !busy;
        CheckButton.IsEnabled = !busy && _rows.Count > 0;
        UpdateAllButton.IsEnabled = !busy && _rows.Count > 0;
        RestartSteamButton.IsEnabled = !busy;
        CleanupCacheButton.IsEnabled = !busy && _rows.Count > 0;
        foreach (var row in _rows) row.SetPageBusy(busy);

        BusyRing.IsActive = busy;
        BusyRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        BusyText.Text = _cacheBusy
            ? _cacheStage
            : _restarting
                ? _restartStage
                : busy ? (_work!.Checking ? "正在检测配置更新…" : "正在更新配置…") : "";
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        var total = _rows.Count;
        if (total == 0)
        {
            SummaryText.Text = "";
            return;
        }

        var checkedCount = _rows.Count(row => row.Result != null);
        if (checkedCount == 0)
        {
            SummaryText.Text = $"共 {total} 个已保存游戏";
            return;
        }

        var updatable = _rows.Count(row => row.Result?.State == ConfigUpdateState.UpdateAvailable);
        var upToDate = _rows.Count(row => row.Result?.State == ConfigUpdateState.UpToDate);
        var presetDrift = _rows.Count(row => row.Result?.State == ConfigUpdateState.UpToDate && row.Result.HasPresetDrift);
        var unconfirmed = _rows.Count(row => row.Result?.State == ConfigUpdateState.Unconfirmed);
        SummaryText.Text = $"已检测 {checkedCount}/{total}：{updatable} 可更新 · {upToDate} 已是最新"
            + (presetDrift > 0 ? $"（其中 {presetDrift} 个预设记录落后）" : "")
            + (unconfirmed > 0 ? $" · {unconfirmed} 无法确认" : "");
    }

    private void ShowStatus(string title, string message, InfoBarSeverity severity)
    {
        StatusBar.Title = title;
        StatusBar.Message = message;
        StatusBar.Severity = severity;
        StatusBar.IsOpen = true;
    }

    private static void Log(string message) => LogService.Instance.AddLog(message);

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy) return;
        ReloadRows();
        StatusBar.IsOpen = false;
    }

    private async void CheckButton_Click(object sender, RoutedEventArgs e)
        => await CheckRowsAsync(_rows.ToList());

    private async Task<bool> CheckRowsAsync(IReadOnlyList<ConfigUpdateRow> targets)
    {
        if (targets.Count == 0) return false;
        var work = TryBeginWork();
        if (work == null) return false;
        work.Checking = true;

        foreach (var row in targets) row.BeginCheck();
        StatusBar.IsOpen = false;
        UpdateButtons();

        try
        {
            var settings = _settingsService.Load();
            var presets = targets.Select(row => row.Preset).ToList();
            var progress = new InlineProgress<ConfigUpdateCheckProgress>(update =>
            {
                if (update.Result is not { } result) return;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_active || !ReferenceEquals(_work, work) || work.Cts.IsCancellationRequested) return;
                    FindRow(result.PresetId)?.ApplyResult(result);
                    UpdateButtons();
                });
            });

            var results = await _checkService.CheckAllAsync(presets, settings, progress, work.Cts.Token);
            if (!_active || !ReferenceEquals(_work, work) || work.Cts.IsCancellationRequested) return false;
            foreach (var result in results) FindRow(result.PresetId)?.ApplyResult(result);
            ShowCheckSummary(results);
            return true;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log($"[配置更新][错误] 检测失败：{ex}");
            if (ReferenceEquals(_work, work))
                ShowStatus("检测失败", "检测配置更新时出现错误：" + ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            foreach (var row in targets) row.EndCheck();
            EndWork(work);
        }
        return false;
    }

    private void ShowCheckSummary(IReadOnlyList<ConfigUpdateCheckResult> results)
    {
        var updatable = results.Count(result => result.State == ConfigUpdateState.UpdateAvailable);
        var upToDate = results.Count(result => result.State == ConfigUpdateState.UpToDate);
        var presetDrift = results.Count(result => result.State == ConfigUpdateState.UpToDate && result.HasPresetDrift);
        var unconfirmed = results.Count(result => result.State == ConfigUpdateState.Unconfirmed);
        var notApplicable = results.Count(result => result.State == ConfigUpdateState.NotApplicable);

        var parts = new List<string>
        {
            $"共检测 {results.Count} 个已保存游戏",
            $"{updatable} 个可更新",
            $"{upToDate} 个已是最新",
        };
        if (presetDrift > 0) parts.Add($"{presetDrift} 个预设记录落后");
        if (unconfirmed > 0) parts.Add($"{unconfirmed} 个无法确认");
        if (notApplicable > 0) parts.Add($"{notApplicable} 个不适用");
        var message = string.Join("，", parts) + "。";
        if (updatable > 0)
            message += "可点击行内「更新」或「一键检测并更新」写入配置，更新后可直接点击「重启 Steam」使其生效。";
        else if (presetDrift > 0)
            message += "可点击行内「更新」同步已保存的预设记录。";

        var severity = updatable > 0
            ? InfoBarSeverity.Informational
            : unconfirmed > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success;
        ShowStatus("检测完成", message, severity);
        Log($"[配置更新] 检测完成：{message}");
    }

    private async void UpdateRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ConfigUpdateRow row } || !row.CanUpdate) return;
        await UpdateRowsAsync([row]);
    }

    private async void UpdateAllButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || !_active) return;
        ReloadRows();
        if (!await CheckRowsAsync(_rows.ToList())) return;
        var targets = _rows.Where(row => row.CanUpdate).ToList();
        if (targets.Count == 0 || IsBusy || XamlRoot == null) return;

        var anyConfig = targets.Any(row => row.Result?.NeedsConfigUpdate == true);
        var list = string.Join("\n", targets.Select(row =>
        {
            var latest = row.Result?.LatestBuildId;
            var suffix = row.Result?.NeedsConfigUpdate == true && !string.IsNullOrWhiteSpace(latest)
                ? $" → BuildID {latest}"
                : "（仅同步预设记录）";
            return $"• {row.Name}（AppID {row.AppIdText}）{suffix}";
        }));
        var lead = anyConfig
            ? $"将更新以下 {targets.Count} 个游戏的 Steam 配置文件（写入前会自动备份原 ACF）："
            : $"以下 {targets.Count} 个游戏的 Steam 配置文件均已是最新，将只同步 SteamCN 助手中保存的预设记录（ACF 内容一致时不会重写）：";
        var dialog = new ContentDialog
        {
            Title = anyConfig ? "一键检测并更新" : "同步预设记录",
            Content = $"{lead}\n\n{list}{(anyConfig ? "\n\n全部成功且 ACF 有变化时才重启 Steam。请先保存游戏进度。" : "")}",
            PrimaryButtonText = anyConfig ? "更新并重启 Steam" : "同步预设",
            SecondaryButtonText = anyConfig ? "仅更新" : "",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        var choice = await dialog.ShowAsync();
        if (!_active || choice == ContentDialogResult.None) return;
        await UpdateRowsAsync(targets, restart: anyConfig && choice == ContentDialogResult.Primary);
    }

    private async Task UpdateRowsAsync(IReadOnlyList<ConfigUpdateRow> targets, bool? restart = null)
    {
        if (targets.Count == 0) return;
        var work = TryBeginWork();
        if (work == null) return;
        work.Checking = false;

        StatusBar.IsOpen = false;
        UpdateButtons();

        var succeeded = 0;
        var anyConfigChanged = false;
        var failures = new List<string>();
        try
        {
            var settings = _settingsService.Load();
            if (string.IsNullOrWhiteSpace(settings.SteamInstallPath)
                || string.IsNullOrWhiteSpace(settings.SteamLibraryPath)
                || string.IsNullOrWhiteSpace(settings.SteamId))
            {
                ShowStatus("无法更新", "请先在「设置」中填写 Steam 安装路径、SteamLibrary 路径和 SteamID64。", InfoBarSeverity.Warning);
                return;
            }

            foreach (var row in targets)
            {
                if (work.Cts.IsCancellationRequested) break;
                var preset = _customManifestService.GetById(row.PresetId);
                if (preset == null)
                {
                    failures.Add($"{row.Name}：预设已不存在，可能已被删除。");
                    row.EndUpdateFailure("预设已不存在，可能已被删除。");
                    continue;
                }

                row.BeginUpdate();
                try
                {
                    var outcome = await _updateService.ApplyAsync(preset, settings, work.Cts.Token,
                        presetOnly: row.Result?.NeedsConfigUpdate != true);
                    if (outcome.WrittenContent != null)
                        _pendingChecks[Path.Combine(settings.SteamLibraryPath.Trim(), "steamapps",
                            $"appmanifest_{outcome.UpdatedPreset.AppId}.acf")] = outcome.WrittenContent;
                    if (outcome.Changed) anyConfigChanged = true;
                    row.MarkUpdated(outcome);
                    succeeded++;
                    Log($"[配置更新][完成] {row.Name}（AppID {row.AppIdText}）已更新到 BuildID {outcome.BuildId}，"
                        + $"Depot：{string.Join(", ", outcome.DepotIds)}"
                        + (outcome.Changed ? "" : "（ACF 内容原本已一致）"));
                }
                catch (OperationCanceledException) when (work.Cts.IsCancellationRequested)
                {
                    row.EndUpdate();
                    break;
                }
                catch (Exception ex)
                {
                    var message = ex is SteamAppInfoException ? ex.Message : "更新失败：" + ex.Message;
                    failures.Add($"{row.Name}：{message}");
                    row.EndUpdateFailure(message);
                    Log($"[配置更新][错误] {row.Name}（AppID {row.AppIdText}）更新失败：{ex}");
                }
                finally
                {
                    row.EndUpdate();
                }
            }
        }
        catch (Exception ex)
        {
            Log($"[配置更新][错误] 更新流程异常：{ex}");
            failures.Add("更新流程异常：" + ex.Message);
        }
        finally
        {
            foreach (var row in targets) row.EndUpdate();
            EndWork(work);
        }

        if (work.Cts.IsCancellationRequested || !_active) return;

        if (failures.Count == 0)
        {
            if (succeeded > 0)
            {
                if (anyConfigChanged)
                {
                    ShowStatus("更新完成",
                        $"已更新 {succeeded} 个游戏的配置。请完全重启 Steam 使新配置生效（可点击「重启 Steam」）。",
                        InfoBarSeverity.Success);
                    if (restart == true) await RestartSteamAsync();
                    else if (restart == null) await PromptRestartSteamAsync(succeeded);
                }
                else
                {
                    ShowStatus("更新完成",
                        $"已同步 {succeeded} 个游戏的预设记录（ACF 内容原本已是最新），无需重启 Steam。",
                        InfoBarSeverity.Success);
                }
            }
        }
        else
        {
            ShowStatus("部分更新未完成",
                $"成功 {succeeded} 个，失败 {failures.Count} 个：\n" + string.Join("\n", failures)
                    + (anyConfigChanged ? "\n已更新的配置需完全重启 Steam 后生效（可点击「重启 Steam」）。" : ""),
                InfoBarSeverity.Warning);
        }
    }

    /// <summary>写入新的 ACF 后询问是否立即重启 Steam，让新配置生效。</summary>
    private async Task PromptRestartSteamAsync(int updatedCount, string title = "更新完成", string? summary = null)
    {
        if (!_active || XamlRoot == null) return;
        var dialog = new ContentDialog
        {
            Title = title,
            Content = (summary ?? $"已更新 {updatedCount} 个游戏的 Steam 配置文件。")
                + "\n\nSteam 需要完全重启后才会重新读取新的 ACF 配置，是否现在重启？",
            PrimaryButtonText = "立即重启 Steam",
            CloseButtonText = "稍后",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (!_active) return;
        await RestartSteamAsync();
    }

    private async void RestartSteamButton_Click(object sender, RoutedEventArgs e) => await RestartSteamAsync();

    /// <summary>一键重启 Steam：优雅关闭正在运行的 Steam，等待退出后再启动。</summary>
    private async Task<bool> RestartSteamAsync()
    {
        if (_work != null || _restarting || _cacheBusy) return false;
        _restarting = true;
        _restartStage = "正在准备重启 Steam…";
        StatusBar.IsOpen = false;
        UpdateButtons();

        var succeeded = false;
        try
        {
            var settings = _settingsService.Load();
            var progress = new InlineProgress<string>(stage =>
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_active || !_restarting) return;
                    _restartStage = stage;
                    UpdateButtons();
                });
            });
            var running = await Task.Run(() => SteamRestartService.FindRunningGame(settings.CustomManifestPresets));
            if (!_active) return false;
            if (running != null)
            {
                ShowStatus("暂缓重启 Steam", $"检测到 {running} 正在运行，请退出游戏后点击“重启 Steam”。", InfoBarSeverity.Warning);
                return false;
            }
            var result = await _restartService.RestartAsync(settings.SteamInstallPath, progress,
                expectedConfigs: new Dictionary<string, string>(_pendingChecks));
            if (result.IsSuccess) _pendingChecks.Clear();
            succeeded = result.IsSuccess;
            Log("[配置更新] " + result.Message);
            if (_active)
            {
                if (result.IsSuccess)
                    ShowStatus("Steam 已启动", result.Message, InfoBarSeverity.Success);
                else if (result.Status == SteamRestartStatus.ConfigurationChanged)
                {
                    ReloadRows();
                    _pendingChecks.Clear();
                    ShowStatus("请重新检测配置", result.Message, InfoBarSeverity.Warning);
                }
                else
                    ShowStatus("重启 Steam 未完成", result.Message, InfoBarSeverity.Warning);
            }
        }
        catch (Exception ex)
        {
            Log("[配置更新][错误] 重启 Steam 失败：" + ex);
            if (_active)
                ShowStatus("重启 Steam 失败", "重启 Steam 时出现错误：" + ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _restarting = false;
            _restartStage = "";
            UpdateButtons();
        }
        return succeeded;
    }

    private async void CleanupCacheButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || !_active || XamlRoot == null) return;
        _cacheBusy = true;
        _cacheStage = "正在扫描下载缓存…";
        StatusBar.IsOpen = false;
        UpdateButtons();
        SteamDownloadCacheCleanupResult result;
        try
        {
            var settings = _settingsService.Load();
            var presets = _customManifestService.GetSidebarItems();
            var scan = await Task.Run(() => _cacheService.Scan(settings, presets));
            if (!_active || XamlRoot == null) return;
            if (scan.Items.Count > 0 && _restartService.IsRunning())
            {
                var exit = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = "先退出 Steam 再清理",
                    Content = "Steam 可能正在写入下载文件。退出会中断下载，请先保存游戏进度。退出后会重新扫描，由你选择清理项。",
                    PrimaryButtonText = "退出 Steam 并重新扫描",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close,
                };
                if (await exit.ShowAsync() != ContentDialogResult.Primary || !_active) return;
                var game = await Task.Run(() => SteamRestartService.FindRunningGame(settings.CustomManifestPresets));
                if (!_active) return;
                if (game != null)
                {
                    ShowStatus("暂缓清理", $"请先退出游戏 {game} 后重试。", InfoBarSeverity.Warning);
                    return;
                }
                _cacheStage = "正在等待 Steam 退出…";
                UpdateButtons();
                var error = await _restartService.ExitAsync(settings.SteamInstallPath);
                if (!_active) return;
                if (error != null || _restartService.IsRunning())
                {
                    ShowStatus("暂缓清理", error?.Message ?? "Steam 仍在运行，请退出后重试。", InfoBarSeverity.Warning);
                    return;
                }
                _cacheStage = "正在重新扫描…";
                UpdateButtons();
                scan = await Task.Run(() => _cacheService.Scan(settings, presets));
            }
            if (!_active || XamlRoot == null) return;
            if (scan.Items.Count == 0)
            {
                if (scan.Errors.Count > 0)
                    ShowStatus("部分项目无法检查", string.Join("\n", scan.Errors), InfoBarSeverity.Warning);
                else
                    ShowStatus("无需清理", "未发现下载缓存或需要复位的 ACF。", InfoBarSeverity.Success);
                return;
            }

            var dialog = new DownloadCacheCleanupDialog(scan) { XamlRoot = XamlRoot };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || !_active) return;
            var selected = dialog.SelectedItems;
            if (selected.Any(item => item.Warning != null))
            {
                var confirm = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = "确认放弃下载进度？",
                    Content = "所选项目包含未完成下载、近期写入或状态不明的记录。继续后可能需要重新下载。若要保留下载进度，请取消。",
                    PrimaryButtonText = "确认放弃并继续",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close,
                };
                if (await confirm.ShowAsync() != ContentDialogResult.Primary || !_active) return;
            }
            _cacheStage = "正在清理下载缓存…";
            UpdateButtons();
            var current = _settingsService.Load();
            result = await Task.Run(() => _cacheService.CleanupAsync(current, current.CustomManifestPresets, selected));
        }
        catch (Exception ex)
        {
            Log("[配置更新][错误] 清理下载缓存失败：" + ex);
            if (_active) ShowStatus("清理下载缓存失败", "清理下载缓存时出现错误：" + ex.Message, InfoBarSeverity.Error);
            return;
        }
        finally
        {
            _cacheBusy = false;
            _cacheStage = "";
            UpdateButtons();
        }
        if (!_active) return;

        var lines = new List<string>();
        if (result.DeletedCount > 0)
            lines.Add($"已删除 {result.DeletedCount} 项缓存，释放 {SteamDownloadCacheService.FormatBytes(result.RemovedBytes)}。");
        if (result.ResetAppIds.Count > 0)
            lines.Add($"已复位 {result.ResetAppIds.Count} 个游戏的 ACF 下载状态（写入前已自动备份原 ACF）。");
        if (lines.Count == 0) lines.Add("没有删除或修改任何内容。");
        var issues = result.Failures.Concat(result.ResetFailures).ToList();
        if (issues.Count > 0)
        {
            lines.Add("未完成项：");
            lines.AddRange(issues.Select(text => "• " + text));
        }
        if (result.Notices.Count > 0)
            lines.AddRange(result.Notices.Take(5).Select(text => "提示：" + text));

        var title = issues.Count > 0 ? "清理完成（部分未完成）" : "清理完成";
        var severity = issues.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success;
        ShowStatus(title, string.Join("\n", lines), severity);
        Log("[配置更新][缓存清理] " + string.Join(" ", lines));

        if (result.WrittenConfigs.Count > 0)
        {
            foreach (var pair in result.WrittenConfigs) _pendingChecks[pair.Key] = pair.Value;
            // ACF 已变更，清空旧检测结果避免页面继续显示过期的“可更新”状态。
            ReloadRows();
        }
        if (result.ResetAppIds.Count > 0)
            await PromptRestartSteamAsync(result.ResetAppIds.Count, "配置复位完成",
                $"已复位 {result.ResetAppIds.Count} 个游戏的 ACF 下载状态。");
    }

    private async void DetailsRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ConfigUpdateRow row } || XamlRoot == null) return;
        var dialog = new ContentDialog
        {
            Title = row.Name,
            Content = BuildDetailsContent(row),
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        await dialog.ShowAsync();
    }

    private static UIElement BuildDetailsContent(ConfigUpdateRow row)
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = $"AppID：{row.AppIdText}　当前 BuildID：{row.CurrentBuildIdText}　最新 BuildID：{row.LatestBuildIdText}",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new TextBlock { Text = $"状态：{row.StatusText}", FontWeight = FontWeights.SemiBold });

        if (!string.IsNullOrWhiteSpace(row.Error))
            panel.Children.Add(new TextBlock { Text = "上次更新失败：" + row.Error, TextWrapping = TextWrapping.Wrap });

        var result = row.Result;
        if (result == null)
        {
            panel.Children.Add(new TextBlock { Text = "该游戏尚未完成检测。", TextWrapping = TextWrapping.Wrap });
        }
        else
        {
            if (result.Reasons.Count > 0)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = result.State == ConfigUpdateState.UpdateAvailable ? "可更新（将产生以下变更）：" : "原因：",
                    FontWeight = FontWeights.SemiBold,
                });
                foreach (var reason in result.Reasons)
                    panel.Children.Add(new TextBlock { Text = "• " + reason, TextWrapping = TextWrapping.Wrap });
            }
            else if (result.State == ConfigUpdateState.UpToDate)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = "本机 Steam 配置文件（ACF）与占位 EXE 均与最新版本一致，无需更新。",
                    TextWrapping = TextWrapping.Wrap,
                });
            }

            if (result.HasPresetDrift)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = "保存的预设记录落后（仅影响 SteamCN 助手，不影响 Steam）：",
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                });
                foreach (var reason in result.PresetSyncReasons)
                    panel.Children.Add(new TextBlock { Text = "• " + reason, TextWrapping = TextWrapping.Wrap });
                if (result.State == ConfigUpdateState.UpToDate)
                {
                    panel.Children.Add(new TextBlock
                    {
                        Text = "点击「更新」只会同步预设记录，ACF 内容一致时不会重写。",
                        TextWrapping = TextWrapping.Wrap,
                    });
                }
            }

            if (!string.IsNullOrWhiteSpace(result.Source))
                panel.Children.Add(new TextBlock { Text = "信息来源：" + result.Source, TextWrapping = TextWrapping.Wrap });
        }

        return new ScrollViewer
        {
            Content = panel,
            MaxHeight = 420,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
    }

    private void OpenConfigRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ConfigUpdateRow row }) return;
        if (App.MainWindow is MainWindow main) main.OpenGameConfiguration(row.PresetId);
    }

    private void GoToConfiguration_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is MainWindow main) main.OpenGameConfiguration(null);
    }

    private sealed class WorkSession
    {
        public CancellationTokenSource Cts { get; } = new();
        public bool Checking { get; set; }
    }

    private sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    /// <summary>列表行视图模型：保存检测结果、更新中状态与绑定文案。</summary>
    private sealed class ConfigUpdateRow : INotifyPropertyChanged
    {
        private static readonly SolidColorBrush UpToDateBrush = new(Color.FromArgb(255, 63, 174, 106));
        private static readonly SolidColorBrush UpdateBrush = new(Color.FromArgb(255, 63, 154, 235));
        private static readonly SolidColorBrush UnconfirmedBrush = new(Color.FromArgb(255, 222, 152, 30));
        private static readonly SolidColorBrush NeutralBrush = new(Color.FromArgb(255, 138, 138, 138));

        private ConfigUpdateCheckResult? _result;
        private string? _note;
        private string? _error;
        private bool _checkingRow;
        private bool _updatingRow;
        private bool _pageBusy;

        public ConfigUpdateRow(CustomManifestPreset preset)
        {
            Preset = preset;
            PresetId = preset.Id;
            Name = string.IsNullOrWhiteSpace(preset.Name)
                ? (string.IsNullOrWhiteSpace(preset.AppId) ? "未命名游戏" : preset.AppId.Trim())
                : preset.Name.Trim();
            AppIdText = string.IsNullOrWhiteSpace(preset.AppId) ? "—" : preset.AppId.Trim();
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public CustomManifestPreset Preset { get; }
        public string PresetId { get; }
        public string Name { get; }
        public string AppIdText { get; }
        public ConfigUpdateCheckResult? Result => _result;
        public string? Error => _error;

        public bool CanUpdate => _result?.CanUpdate == true
            && !_pageBusy && !_checkingRow && !_updatingRow;

        public bool HasDetails => _result != null || !string.IsNullOrWhiteSpace(_error);

        /// <summary>显示磁盘上现有 ACF 的 BuildID（检测完成前显示占位符）。</summary>
        public string CurrentBuildIdText
        {
            get
            {
                var local = _result?.LocalBuildId;
                return string.IsNullOrWhiteSpace(local) ? "—" : local!.Trim();
            }
        }

        public string LatestBuildIdText =>
            string.IsNullOrWhiteSpace(_result?.LatestBuildId) ? "—" : _result!.LatestBuildId!.Trim();

        public string UpdateButtonText => _updatingRow ? "更新中…" : "更新";

        public string StatusText
        {
            get
            {
                if (_updatingRow) return "更新中…";
                if (_checkingRow) return "检测中…";
                return _result?.State switch
                {
                    ConfigUpdateState.UpToDate => "已是最新",
                    ConfigUpdateState.UpdateAvailable => "可更新",
                    ConfigUpdateState.Unconfirmed => "无法确认",
                    ConfigUpdateState.NotApplicable => "不适用",
                    _ => "未检测",
                };
            }
        }

        public string StatusGlyph
        {
            get
            {
                if (_updatingRow || _checkingRow) return "\uE895";
                return _result?.State switch
                {
                    ConfigUpdateState.UpToDate => "\uE73E",
                    ConfigUpdateState.UpdateAvailable => "\uE896",
                    ConfigUpdateState.Unconfirmed => "\uE7BA",
                    _ => "\uE946",
                };
            }
        }

        public Brush StatusBrush
        {
            get
            {
                if (_updatingRow) return UpdateBrush;
                if (_checkingRow) return NeutralBrush;
                return _result?.State switch
                {
                    ConfigUpdateState.UpToDate => UpToDateBrush,
                    ConfigUpdateState.UpdateAvailable => UpdateBrush,
                    ConfigUpdateState.Unconfirmed => UnconfirmedBrush,
                    _ => NeutralBrush,
                };
            }
        }

        public string Subtitle
        {
            get
            {
                if (_updatingRow) return "正在获取最新信息并写入配置…";
                if (_checkingRow) return "正在检测…";
                if (!string.IsNullOrWhiteSpace(_error)) return "上次更新失败：" + FirstLine(_error!);
                if (_result == null) return "尚未检测，点击「检测配置更新」";
                if (_result.State == ConfigUpdateState.UpToDate)
                {
                    if (!string.IsNullOrWhiteSpace(_note)) return _note!;
                    if (_result.HasPresetDrift)
                    {
                        var drift = _result.PresetSyncReasons;
                        return drift.Count == 1
                            ? "配置文件已是最新；预设记录落后：" + drift[0]
                            : $"配置文件已是最新；预设记录落后：{drift[0]} 等 {drift.Count} 项";
                    }
                    return "本机配置与已保存预设均与最新版本一致";
                }
                if (!string.IsNullOrWhiteSpace(_note)) return _note!;
                var reasons = _result.Reasons;
                var summary = reasons.Count switch
                {
                    0 => "",
                    1 => reasons[0],
                    _ => reasons[0] + $" 等 {reasons.Count} 项",
                };
                return _result.HasPresetDrift ? summary + "；另有预设记录待同步" : summary;
            }
        }

        public string ToolTip
        {
            get
            {
                var lines = new List<string>();
                if (!string.IsNullOrWhiteSpace(_error)) lines.Add("上次更新失败：" + _error);
                if (_result != null)
                {
                    lines.Add("状态：" + StatusText);
                    foreach (var reason in _result.Reasons) lines.Add("• " + reason);
                    foreach (var reason in _result.PresetSyncReasons) lines.Add("• （预设记录）" + reason);
                    if (!string.IsNullOrWhiteSpace(_result.Source)) lines.Add("信息来源：" + _result.Source);
                }
                else if (!_checkingRow && !_updatingRow)
                {
                    lines.Add("尚未检测。");
                }
                return lines.Count == 0 ? StatusText : string.Join("\n", lines);
            }
        }

        public void BeginCheck()
        {
            _checkingRow = true;
            _result = null;
            _error = null;
            _note = null;
            NotifyAll();
        }

        public void ApplyResult(ConfigUpdateCheckResult result)
        {
            _checkingRow = false;
            _error = null;
            _note = null;
            _result = result;
            NotifyAll();
        }

        public void EndCheck()
        {
            if (!_checkingRow) return;
            _checkingRow = false;
            NotifyAll();
        }

        public void BeginUpdate()
        {
            _updatingRow = true;
            _error = null;
            _note = null;
            NotifyAll();
        }

        public void EndUpdate()
        {
            if (!_updatingRow) return;
            _updatingRow = false;
            NotifyAll();
        }

        public void EndUpdateFailure(string message)
        {
            _updatingRow = false;
            _error = message;
            NotifyAll();
        }

        public void MarkUpdated(SteamConfigUpdateOutcome outcome)
        {
            _updatingRow = false;
            _error = null;
            _note = outcome.Changed
                ? $"已更新到 BuildID {outcome.BuildId}，请点击「重启 Steam」使其生效"
                : $"已同步预设记录（BuildID {outcome.BuildId}），ACF 内容原本已是最新，无需重启 Steam";
            _result = new ConfigUpdateCheckResult(PresetId, Name, AppIdText, ConfigUpdateState.UpToDate,
                Array.Empty<string>(), outcome.BuildId, outcome.Source, outcome.BuildId, Array.Empty<string>());
            NotifyAll();
        }

        public void SetPageBusy(bool busy)
        {
            if (_pageBusy == busy) return;
            _pageBusy = busy;
            OnPropertyChanged(nameof(CanUpdate));
        }

        private static string FirstLine(string text)
        {
            var index = text.IndexOfAny(['\r', '\n']);
            return index < 0 ? text : text[..index];
        }

        private void NotifyAll()
        {
            foreach (var name in new[]
            {
                nameof(Result), nameof(StatusText), nameof(StatusGlyph), nameof(StatusBrush),
                nameof(Subtitle), nameof(ToolTip), nameof(CurrentBuildIdText), nameof(LatestBuildIdText),
                nameof(UpdateButtonText), nameof(CanUpdate), nameof(HasDetails),
            })
                OnPropertyChanged(name);
        }

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}