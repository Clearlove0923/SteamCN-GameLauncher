namespace SteamCNGameLauncher.Services.Update;

internal readonly record struct UpdateLaunchResult(bool Started, string? Error)
{
    internal static UpdateLaunchResult Running => new(true, null);
    internal static UpdateLaunchResult Failed(string message) => new(false, message);
    internal static UpdateLaunchResult Cancelled => new(false, null);
}

internal static class UpdateHandoff
{
    // Keep the UI context. A dismissed dialog alone says nothing about Process.Start.
    internal static async Task<string?> CompleteAsync(Task<UpdateLaunchResult> launch, Action exit,
        Task dialog, Action hide, CancellationTokenSource cancellation)
    {
        if (await Task.WhenAny(dialog, launch) == dialog)
            cancellation.Cancel();
        else
            hide();
        await dialog;
        return await CompleteAsync(launch, exit);
    }

    internal static async Task<string?> CompleteAsync(Task<UpdateLaunchResult> launch, Action exit)
    {

        // A late cancel may race with a successful launch. Never leave the running
        // updater blocked on this process once it has taken over.
        var result = await launch;
        if (result.Started) exit();
        return result.Error;
    }
}
