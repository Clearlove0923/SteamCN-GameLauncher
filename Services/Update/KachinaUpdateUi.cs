using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SteamCNGameLauncher.Models;

namespace SteamCNGameLauncher.Services.Update;

/// <summary>为 CNB 差分、合成及完整包回退提供可取消的进度窗口。</summary>
public static class KachinaUpdateUi
{
    public static async Task<string?> ShowAsync(
        XamlRoot xamlRoot,
        string? sourceId,
        LauncherUpdateInfo? update = null)
    {
        var normalizedSource = UpdateSourcePolicy.Normalize(sourceId);
        if (normalizedSource != UpdateSourceIds.Cnb)
            return await KachinaUpdateService.Instance.ShowAsync(normalizedSource, update);

        if (CnbRequestGate.Shared.Notice is { } notice)
            return await ShowLimitAsync(xamlRoot, notice);

        var visuals = UpdateDialogVisuals.CreateDownloadProgressDialog(xamlRoot);
        var dialog = visuals.Dialog;
        var status = visuals.Status;
        var progressBar = visuals.ProgressBar;

        using var cancellation = new CancellationTokenSource();
        var progress = new Progress<UpdatePackageDownloadProgress>(value =>
        {
            var receivedMb = value.BytesReceived / 1024d / 1024d;
            if (value.TotalBytes is > 0)
            {
                var totalMb = value.TotalBytes.Value / 1024d / 1024d;
                var percent = Math.Clamp(value.BytesReceived * 100d / value.TotalBytes.Value, 0, 100);
                progressBar.IsIndeterminate = false;
                progressBar.Value = percent;
                status.Text = $"{value.Stage}：{receivedMb:F1} / {totalMb:F1} MB（{percent:F0}%）";
            }
            else
            {
                progressBar.IsIndeterminate = true;
                status.Text = value.BytesReceived == 0 ? value.Stage + "……" : $"{value.Stage}：{receivedMb:F1} MB";
            }
        });

        var dialogTask = dialog.ShowAsync().AsTask();
        var launchTask = KachinaUpdateService.Instance.ShowAsync(
            normalizedSource, update, progress, cancellation.Token);
        var completed = await Task.WhenAny(dialogTask, launchTask);
        if (completed == dialogTask)
        {
            cancellation.Cancel();
            await launchTask;
            return null;
        }

        var error = await launchTask;
        dialog.Hide();
        await dialogTask;
        if (error != null && CnbRequestGate.Shared.Notice is { } limited)
            return await ShowLimitAsync(xamlRoot, limited);
        return error;
    }

    private static async Task<string?> ShowLimitAsync(XamlRoot root, string message)
    {
        await new ContentDialog
        {
            XamlRoot = root,
            Title = "CNB 暂时限制了更新请求",
            Content = message,
            CloseButtonText = "知道了"
        }.ShowAsync();
        // 已提示切换来源，不再弹出前往同一 CNB 下载页的对话框。
        return null;
    }
}
