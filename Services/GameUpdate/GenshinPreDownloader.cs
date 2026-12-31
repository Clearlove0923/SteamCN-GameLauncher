using System.Security.Cryptography;

namespace SteamCNGameLauncher.Services.GameUpdate;

internal record PatchProgress(string Stage, long Done, long Total, bool Bytes = false, double Speed = 0);
internal record PatchFile(Uri Url, string Relative, long Size, string Md5, bool ReplaceInvalid = false);
internal record PatchPlan(string Exe, PatchSource Source, IReadOnlyList<PatchFile> Files, long Bytes, string Languages, InstallManifest? Install = null)
{
    public string Root => Path.Combine(Path.GetDirectoryName(Exe)!, "ldiff");
}

// Both modes share the ldiff cache. Only a confirmed main-branch plan can enter installation.
internal sealed partial class GenshinPreDownloader(HttpClient client)
{
    private static readonly SemaphoreSlim Gate = new(1);

    private static string EnsureSafe(string root, string relative)
    {
        var path = Path.GetFullPath(Path.Combine(root, relative));
        if (Path.GetFileName(path) != relative || relative.Contains(':'))
            throw new InvalidDataException("预下载缓存路径异常。");
        for (string? p = path; p != null; p = Path.GetDirectoryName(p))
        {
            try
            {
                if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("缓存目录包含链接，已停止预下载。");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return path;
    }

    private static string Languages(string exe, PatchSource source)
    {
        if (GenshinResourceService.ReadLocal(exe, source.Match).ToString() != source.Current)
            throw new IOException("游戏版本已变化，请重新检查。");
        var root = Path.GetDirectoryName(exe)!;
        var languages = new SortedSet<string>(StringComparer.Ordinal) { "game" };
        foreach (var path in Directory.EnumerateFiles(root, "Audio_*_pkg_version"))
        {
            languages.Add(Path.GetFileName(path) switch
            {
                "Audio_Chinese_pkg_version" => "zh-cn",
                "Audio_Japanese_pkg_version" => "ja-jp",
                "Audio_English(US)_pkg_version" => "en-us",
                "Audio_Korean_pkg_version" => "ko-kr",
                _ => throw new InvalidDataException("无法确认已安装语音，请使用官方启动器。")
            });
        }
        if (languages.Count == 1) throw new InvalidDataException("未识别到已安装语音，请使用官方启动器。");
        return string.Join(",", languages);
    }

    public async Task<PatchPlan> PrepareAsync(string exe, PatchSource source, IProgress<PatchProgress> progress, CancellationToken token)
    {
        var languages = Languages(exe, source);
        var install = source.IsUpdate ? new InstallManifest() : null;
        var files = await new GenshinDispatchService(client).ResolveAsync(source, languages.Split(',').ToHashSet(), progress, token, install);
        install?.Validate(exe);
        var pending = new List<PatchFile>();
        string root = Path.Combine(Path.GetDirectoryName(exe)!, "ldiff");
        int count = 0;
        foreach (var file in files.Values)
        {
            token.ThrowIfCancellationRequested();
            var path = EnsureSafe(root, file.Relative);
            if (!File.Exists(path)) pending.Add(file);
            else
            {
                progress.Report(new("校验已有预下载", count, files.Count));
                await using var input = File.OpenRead(path);
                if (input.Length != file.Size || !Convert.ToHexString(await MD5.HashDataAsync(input, token))
                    .Equals(file.Md5, StringComparison.OrdinalIgnoreCase))
                {
                    if (install == null) throw new IOException("已有差分缓存损坏，请通过官方启动器修复。");
                    pending.Add(file with { ReplaceInvalid = true });
                }
            }
            count++;
        }
        return new(exe, source, pending.AsReadOnly(), pending.Sum(x => x.Size), languages, install);
    }

    public async Task ExecuteAsync(PatchPlan plan, IProgress<PatchProgress> progress, CancellationToken token, DownloadControl? control = null)
    {
        if (!await Gate.WaitAsync(0, token)) throw new IOException("已有游戏资源任务正在运行。");
        try
        {
            if (Languages(plan.Exe, plan.Source) != plan.Languages)
                throw new IOException("语音包已变化，请重新检查。");
            using var taskLock = new FileStream(EnsureSafe(Path.GetDirectoryName(plan.Exe)!, ".steamcn-update.lock"),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            if (plan.Install != null) EnsureStopped(plan.Exe);
            if (new DriveInfo(Path.GetPathRoot(plan.Root)!).AvailableFreeSpace < checked(plan.Bytes + (plan.Install?.Space ?? 0) + 67108864))
                throw new IOException("游戏所在磁盘空间不足。");
            string staging = EnsureSafe(plan.Root, ".steamcn-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try { await DownloadAsync(plan, staging, progress, token, control); }
            finally
            {
                foreach (string file in Directory.EnumerateFiles(staging, "*.part")) File.Delete(file);
                Directory.Delete(staging);
            }
            if (plan.Install != null)
                await InstallAsync(plan, progress, token);
        }
        finally { Gate.Release(); }
    }
}
