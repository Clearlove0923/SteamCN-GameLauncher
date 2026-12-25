namespace SteamCNGameLauncher;

internal static class InstallationPaths
{
    // Only the installer layout has a separate entry point above the WinUI payload.
    internal static string Root { get; } = Resolve(AppContext.BaseDirectory);

    internal static string Resolve(string baseDirectory)
    {
        var payload = new DirectoryInfo(baseDirectory);
        if (payload.Name.Equals("app", StringComparison.OrdinalIgnoreCase) &&
            payload.Parent is { } root &&
            File.Exists(Path.Combine(root.FullName, "SteamCN-GameLauncher.exe")))
            return root.FullName + Path.DirectorySeparatorChar;

        return baseDirectory;
    }
}
