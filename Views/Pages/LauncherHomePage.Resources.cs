using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SteamCNGameLauncher.Models;
using SteamCNGameLauncher.Services.GameUpdate;
using SteamCNGameLauncher.Services.Home;

namespace SteamCNGameLauncher.Views.Pages;

public sealed partial class LauncherHomePage
{
    private readonly IResourceService _resources = new GenshinResourceService();
    private static readonly HttpClient ReleaseClient = new(new HttpClientHandler { AllowAutoRedirect = false });
    private CancellationTokenSource? _resourceCancellation;
    private ResourceCheck? _resourceCheck;
    private bool _returnFromLauncher;
    private bool _gameUpdatesEnabled;

    private void ResetResources()
    {
        _resourceCancellation?.Cancel();
        _returnFromLauncher = false;
        _resourceCheck = null;
        ResourceNotice.IsOpen = false;
        PreDownloadButton.Visibility = ResourceCheckItem.Visibility = ResourceLaunchItem.Visibility = Visibility.Collapsed;
        ToolTipService.SetToolTip(StartGameButton, null);
        RenderResourceButton();
    }

    private void RenderResourceButton()
    {
        StartGameText.Text = _gameUpdatesEnabled && _resourceCheck is { NeedsClient: true }
            ? "更新游戏" : "开始游戏";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(StartGameButton, StartGameText.Text);
    }

    private void ResourceWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated &&
            _returnFromLauncher) RefreshResources();
    }

    private void ResourceCheck_Click(object sender, RoutedEventArgs args) => RefreshResources(true);
    private async void ResourceLaunch_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            if (!_gameUpdatesEnabled || _currentGame == null) return;
            _resources.OpenLauncher(_currentGame.LauncherExePath.Trim());
            _returnFromLauncher = true;
        }
        catch (Exception ex) { await ShowInfoAsync(ex.Message); }
    }

    private void ShowResourceNotice(string message)
    {
        ResourceNotice.Message = message;
        ResourceNotice.IsOpen = true;
    }

    private async void RefreshResources(bool showDetails = false)
    {
        if (_navigatedAway || _currentGame is not { } game || _activeHomeMatch is not { } match ||
            game.HomeLaunchModeId == HomeLaunchModeIds.SteamInternational ||
            !_resources.Supports(match, game.ClientExePath.Trim())) return;
        var settings = _settingsService.Load();
        _gameUpdatesEnabled = settings.GameUpdatesEnabled;
        if (!_gameUpdatesEnabled)
        {
            ResetResources();
            return;
        }
        _resourceCancellation?.Cancel();
        using var cancellation = new CancellationTokenSource();
        _resourceCancellation = cancellation;
        var token = cancellation.Token;
        ResourceCheckItem.Visibility = Visibility.Visible;
        PreDownloadButton.Visibility = Visibility.Collapsed;
        ResourceLaunchItem.Visibility = Visibility.Visible;

        try
        {
            // Coalesce activation and navigation bursts before asking the shared worker.
            if (!showDetails) await Task.Delay(300, token);
            IHomeContentTransport? transport = null;
            var url = settings.HomeContentWorkerBaseUrl;
            if (Uri.TryCreate(url, UriKind.Absolute, out var remote) && remote.Scheme == "https")
            {
                transport = new HttpHomeContentTransport(ReleaseClient, new Uri(remote, "/v1/game-release"));
            }
            else
            {
                if (App.WorkerStartupTask is { } startup) await startup.WaitAsync(token);
                if (App.WorkerSpawner is { OwnsProcess: true, IsRunning: true } worker)
                    url = worker.BaseUrl;
                else if (settings.SpawnPythonWorkerOnLaunch)
                    url = null;
                if (Uri.TryCreate(url, UriKind.Absolute, out var local) && local.Scheme == "http" && local.IsLoopback)
                    transport = new HttpHomeContentTransport(ReleaseClient, new Uri(local, "/v1/game-release"));
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(settings.HomeContentWorkerTimeoutSeconds, 2, 60)));
            ResourceCheck check;
            try
            {
                check = await _resources.CheckAsync(match, game.ClientExePath.Trim(), transport, timeout.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && timeout.IsCancellationRequested)
            {
                check = await _resources.CheckAsync(match, game.ClientExePath.Trim(), null, token);
            }
            if (token.IsCancellationRequested || _currentGame != game) return;
            _resourceCheck = check;
            _returnFromLauncher = false;
            PreDownloadButton.Visibility = check.Source != null ? Visibility.Visible : Visibility.Collapsed;
            PreDownloadButton.Content = $"预下载 {check.Source?.Version}";
            ToolTipService.SetToolTip(StartGameButton, check.Message);
            RenderResourceButton();
            if (showDetails || check.NeedsClient || check.Source != null)
                ShowResourceNotice(check.Message);
            else ResourceNotice.IsOpen = false;
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            _logService.AddLog("[资源检查] " + ex.Message);
            if (showDetails) ShowResourceNotice("资源状态暂时无法确认，请稍后重试。");
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        finally
        {
            if (_resourceCancellation == cancellation) _resourceCancellation = null;
        }
    }
}
