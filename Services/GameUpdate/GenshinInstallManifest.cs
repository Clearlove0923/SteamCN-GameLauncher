using System.Text.RegularExpressions;

namespace SteamCNGameLauncher.Services.GameUpdate;

internal sealed record InstallTarget(DiffManifest.Entry File, DiffManifest.Blob? Delta, int Mode, string Category);

internal sealed class InstallManifest
{
    public bool IsZenless { get; private set; }
    public Uri ChunkUrl { get; set; } = null!;
    public Dictionary<string, InstallTarget> Targets { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, DiffManifest.Entry> Removed { get; } = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _removedFrom = new(StringComparer.OrdinalIgnoreCase);
    public long Space { get; private set; }

    public void Add(DiffManifest manifest, string current, string category)
    {
        if (manifest.Mode is < 0 or > 2 || manifest.Files.Count == 0)
            throw new InvalidDataException("不支持此补丁格式。");
        foreach (var file in manifest.Files)
        {
            var delta = file.Deltas.SingleOrDefault(x => x.Tag == current)?.File;
            if (delta != null && (delta.Offset < 0 || delta.Length <= 0 || delta.Length > delta.Size ||
                delta.Offset > delta.Size - delta.Length || (delta.Original.Length > 0 && !Valid(delta.OriginalSize, delta.OriginalMd5))))
                throw new InvalidDataException("补丁范围或源文件信息异常。");
            if (!Valid(file.Size, file.Md5) || !Targets.TryAdd(file.Path, new(file, delta, manifest.Mode, category)))
                throw new InvalidDataException("目标文件重复或校验信息异常。");
        }
        foreach (var group in manifest.Removals.Where(x => x.Tag == current))
        foreach (var old in group.Collection?.Files ?? [])
        {
            if (!Valid(old.Size, old.Md5) || !Removed.TryAdd(old.Path, old))
                throw new InvalidDataException("旧文件信息异常。");
            _removedFrom[old.Path] = category;
        }
    }

    private static bool Valid(long size, string hash) =>
        size >= 0 && Regex.IsMatch(hash, @"^[a-fA-F0-9]{32}\z");

    public void Validate(string exe)
    {
        IsZenless = Path.GetFileName(exe).Equals("ZenlessZoneZero.exe", StringComparison.OrdinalIgnoreCase);
        if (!Targets.ContainsKey(IsZenless ? "ZenlessZoneZero.exe" : "YuanShen.exe") || !Targets.ContainsKey("pkg_version") ||
            !Targets.Values.Any(t => t.Delta != null))
            throw new InvalidDataException("正式更新清单不完整，请使用官方启动器。");
        string root = Path.GetDirectoryName(exe)!;
        if (Directory.EnumerateDirectories(root, ".steamcn-install-*").Any(dir => File.Exists(Path.Join(dir, "pending"))))
            throw new IOException("上次安装未完成，备份已保留。请通过官方启动器修复。");
        long extra = 0, scratch = 0;
        foreach (var (name, target) in Targets)
        {
            var path = Resolve(root, name, IsZenless);
            if (target.Delta is { } delta)
            {
                if (delta.Original.Length > 0) Resolve(root, delta.Original, IsZenless);
                scratch = Math.Max(scratch, delta.Length);
            }
            if (target.Delta != null || !File.Exists(path) || new FileInfo(path).Length != target.File.Size)
                extra = checked(extra + target.File.Size);
        }
        // A chapter may move between bundles. The new owner must keep its verified target.
        if (IsZenless)
        {
            foreach (var (path, category) in _removedFrom)
                if (Targets.TryGetValue(path, out var target) && target.Category != category && target.File.Path == path)
                    Removed.Remove(path);
        }
        foreach (string name in Removed.Keys)
        {
            Resolve(root, name, IsZenless);
            if (Targets.ContainsKey(name)) throw new InvalidDataException("清单同时要求写入和删除同一文件。");
        }
        Space = checked(extra + scratch);
    }

    private static bool ZenlessFile(string name) => name is
        "ZenlessZoneZero.exe" or "file_category_launcher" or "version_info" or "UnityPlayer.dll" or
        "GameAssembly.dll" or "UnityCrashHandler64.exe" or "WinPixEventRuntime.dll" or
        "APMCrashReporter/APMLog.dll" or "APMCrashReporter/Astrolabe.dll" or "APMCrashReporter/crashreport.exe" or
        "amd_ags_x64.dll" or "amd_fidelityfx_framegeneration_dx12.dll" or "amd_fidelityfx_loader_dx12.dll" or
        "amd_fidelityfx_upscaler_dx12.dll" or "libxell.dll" or "libxess.dll" or "libxess_fg.dll" or
        "nvngx_dlss.dll" or "nvngx_dlssd.dll" or "nvngx_dlssg.dll" or "sl.common.dll" or "sl.dlss_g.dll" or
        "sl.dlss.dll" or "sl.interposer.dll" or "sl.nis.dll" or "sl.pcl.dll" or "sl.reflex.dll";

    public static string Resolve(string root, string name, bool zenless = false)
    {
        // Only game data and known official root files. Refuse aliases, ADS and junctions.
        string data = zenless ? "ZenlessZoneZero_Data/" : "YuanShen_Data/";
        if (name.StartsWith(data + "Persistent/", StringComparison.OrdinalIgnoreCase) ||
            name.Equals(data + "Persistent", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("游戏内资源不属于本体更新范围。");
        if (!name.StartsWith(data, StringComparison.Ordinal) &&
            !(zenless ? ZenlessFile(name) : name is "YuanShen.exe" or "rtlbase.dll") &&
            name is not ("mhypbase.dll" or "HoYoKProtect.sys" or "pkg_version"
                or "Audio_Chinese_pkg_version" or "Audio_Japanese_pkg_version" or "Audio_English(US)_pkg_version"
                or "Audio_Korean_pkg_version"))
            throw new InvalidDataException("清单含未识别的游戏路径，请使用官方启动器。");
        string path = root;
        foreach (string segment in name.Split('/'))
        {
            if (segment.Length == 0 || segment.EndsWith('.') || segment.EndsWith(' ') || segment.Contains('~') ||
                segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                Regex.IsMatch(segment, @"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])(\.|$)", RegexOptions.IgnoreCase))
                throw new InvalidDataException("清单路径异常。");
            path = Path.Combine(path, segment);
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("游戏资源路径包含链接。");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return path;
    }
}
