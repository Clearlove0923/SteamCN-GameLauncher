using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SteamCNGameLauncher.Services.GameUpdate;

namespace SteamCNGameLauncher.Views.Pages;

public sealed partial class LauncherHomePage
{
    private static readonly HttpClient PatchClient = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(30) };

    private static readonly GenshinPreDownloader PreDownloader = new(PatchClient);

    private async void PreDownload_Click(object sender, RoutedEventArgs args) => await ShowPreDownloadAsync();

    private async Task ShowPreDownloadAsync()
    {
        if (!_gameUpdatesEnabled || _currentGame is not { } game || _resourceCheck?.Source is not { } source || _resourceCancellation != null) return;
        PatchPlan? plan = null;
        var control = new DownloadControl();
        var bar = new ProgressBar { Minimum = 0, Maximum = 100, IsIndeterminate = true };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "正在核对本地文件和官方清单…" };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "原神国服预下载（实验性）", PrimaryButtonText = "开始预下载",
            IsPrimaryButtonEnabled = false, CloseButtonText = "取消", Content = new StackPanel { Spacing = 12, Children = { status, bar } }
        };
        using var cancellation = new CancellationTokenSource();
        bool busy = true, attempted = false, ready = false;
        dialog.Opened += async (_, _) =>
        {
            try
            {
                var exe = game.ClientExePath.Trim();
                var progress = new Progress<PatchProgress>(p =>
                {
                    if (busy && !attempted && !cancellation.IsCancellationRequested)
                        status.Text = $"{p.Stage}  {Math.Min(p.Done + 1, p.Total)} / {p.Total}";
                });
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                plan = await Task.Run(() => PreDownloader.PrepareAsync(exe, source, progress, timeout.Token));
                ready = plan.Files.Count == 0;
                status.Text = ready ? "预下载缓存已就绪，版本开放后请通过官方启动器更新。" :
                    $"预下载 {source.Version}，共 {plan.Files.Count} 个文件，下载量 {plan.Bytes / 1048576d:F2} MiB。仅缓存差分文件，请勿同时运行官方更新。正式安装时官方启动器可能重新下载。";
                dialog.IsPrimaryButtonEnabled = !ready && !cancellation.IsCancellationRequested;
                if (ready) dialog.PrimaryButtonText = "";
            }
            catch (OperationCanceledException)
            {
                status.Text = cancellation.IsCancellationRequested ? "已取消检查。" : "清单检查超时，请稍后重试。";
            }
            catch (HttpRequestException) { status.Text = "官方预下载服务暂不可用，请稍后重试。"; }
            catch (Exception ex) { status.Text = "未能核实预下载清单。" + ex.Message; }
            finally
            {
                dialog.SecondaryButtonText = "";
                busy = false;
                bar.Visibility = Visibility.Collapsed;
                dialog.CloseButtonText = "关闭";
            }
        };
        dialog.SecondaryButtonClick += (_, e) =>
        {
            e.Cancel = true;
            if (control.Paused)
            {
                control.Resume();
                dialog.SecondaryButtonText = "暂停";
                status.Text = "正在继续下载…";
            }
            else
            {
                control.Pause();
                dialog.SecondaryButtonText = "继续";
                status.Text = "已暂停下载，点击继续可续传。";
            }
        };
        void CancelOnUnload(object s, RoutedEventArgs e) => cancellation.Cancel();
        Unloaded += CancelOnUnload;
        dialog.Closing += (_, e) =>
        {
            if (!busy) return;
            e.Cancel = true;
            cancellation.Cancel();
            dialog.SecondaryButtonText = "";
            status.Text = "正在取消，请等待文件处理结束…";
        };
        dialog.PrimaryButtonClick += async (_, e) =>
        {
            e.Cancel = true;
            if (plan == null || attempted || game != _currentGame || cancellation.IsCancellationRequested) return;
            attempted = busy = true;
            dialog.IsPrimaryButtonEnabled = false;
            dialog.CloseButtonText = "取消";
            dialog.SecondaryButtonText = "暂停";
            bar.Visibility = Visibility.Visible;
            bar.IsIndeterminate = true;
            status.Text = "正在准备下载…";
            var progress = new Progress<PatchProgress>(p =>
            {
                if (!busy || cancellation.IsCancellationRequested) return;
                if (!p.Bytes) dialog.SecondaryButtonText = "";
                else if (control.Paused) return;
                bar.IsIndeterminate = p.Total == 0;
                bar.Value = p.Total == 0 ? 0 : 100d * p.Done / p.Total;
                var eta = p.Speed >= 1 && p.Done < p.Total
                    ? $"  ·  约 {Math.Ceiling((p.Total - p.Done) / p.Speed):F0} 秒" : "";
                status.Text = p.Bytes
                    ? $"{p.Stage}  {p.Done / 1048576d:F2} / {p.Total / 1048576d:F2} MiB  ·  {bar.Value:F1}%  ·  {p.Speed / 1048576d:F1} MiB/s{eta}"
                    : $"{p.Stage}  {p.Done} / {p.Total}";
            });
            try
            {
                await Task.Run(() => PreDownloader.PreDownloadAsync(plan, progress, cancellation.Token, control));
                ready = true;
                status.Text = $"已缓存 {plan.Files.Count} 个差分文件，版本开放后请通过官方启动器更新。";
            }
            catch (OperationCanceledException)
            {
                status.Text = cancellation.IsCancellationRequested ? "已取消，已校验的完整文件会保留。" : "请求超时，请重新检查清单。";
            }
            catch (Exception ex) { status.Text = "未完成预下载。" + ex.Message; }
            finally
            {
                dialog.SecondaryButtonText = "";
                busy = false;
                bar.Visibility = Visibility.Collapsed;
                dialog.CloseButtonText = "关闭";
            }
        };
        try { await dialog.ShowAsync(); }
        finally { Unloaded -= CancelOnUnload; }
        if (ready && _currentGame == game && _resourceCheck?.Source == source)
        {
            PreDownloadButton.Content = "重新校验";
            ShowResourceNotice($"{source.Version} 差分文件已缓存，正式安装由官方启动器完成。");
        }
    }
}
