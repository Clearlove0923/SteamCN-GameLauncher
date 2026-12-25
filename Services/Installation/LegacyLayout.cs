using System.Security.Cryptography;

namespace SteamCNGameLauncher;

internal static class LegacyLayout
{
    // Inno and Kachina share this migration after WinUI has started successfully.
    internal static void Clean(string payload, Action<string> log)
    {
        var root = InstallationPaths.Resolve(payload);
        if (root == payload || !File.Exists(Path.Combine(root, "SteamCN-GameLauncher.deps.json")) ||
            !File.Exists(Path.Combine(root, "SteamCN-GameLauncher.dll")) ||
            !File.Exists(Path.Combine(root, "coreclr.dll"))) return;

        using var manifest = typeof(LegacyLayout).Assembly.GetManifestResourceStream("legacy-3.3.2.sha256");
        if (manifest is null) return;
        using var reader = new StreamReader(manifest);
        // Keep the old installation markers until all other files have been checked.
        foreach (var line in reader.ReadToEnd().Split('\n', StringSplitOptions.TrimEntries)
                     .OrderBy(line => line.EndsWith("  coreclr.dll", StringComparison.Ordinal) ||
                                      line.Contains("  SteamCN-GameLauncher.", StringComparison.Ordinal)))
        {
            if (line.Length <= 66) continue;
            var name = line[66..];
            if (name != Path.GetFileName(name) || name.Contains(':') ||
                name.Equals("SteamCN-GameLauncher.exe", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("SteamCN-GameLauncher.update.exe", StringComparison.OrdinalIgnoreCase)) continue;

            var path = Path.Combine(root, name);
            try
            {
                if (!File.Exists(Path.Combine(payload, name)) || !File.Exists(path) ||
                    (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) continue;
                using (var file = File.OpenRead(path))
                    if (Convert.ToHexString(SHA256.HashData(file)) != line[..64]) continue;
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log(ex.Message);
            }
        }
    }
}
