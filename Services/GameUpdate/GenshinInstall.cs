using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SharpHPatchZ;
using ZstdSharp;

namespace SteamCNGameLauncher.Services.GameUpdate;

internal sealed partial class GenshinPreDownloader
{
    private static void EnsureStopped(string exe)
    {
        foreach (var name in new[] { Path.GetFileNameWithoutExtension(exe), "HYP" })
        {
            var processes = Process.GetProcessesByName(name);
            foreach (var process in processes) process.Dispose();
            if (processes.Length > 0) throw new IOException("请先退出游戏和米哈游启动器（包括托盘），再进行安装。");
        }
    }

    private static async Task<bool> MatchesAsync(string path, long size, string md5, CancellationToken token)
    {
        if (!File.Exists(path)) return false;
        await using var file = File.OpenRead(path);
        return file.Length == size && Convert.ToHexString(await MD5.HashDataAsync(file, token))
            .Equals(md5, StringComparison.OrdinalIgnoreCase);
    }

    private async Task InstallAsync(PatchPlan plan, IProgress<PatchProgress> progress, CancellationToken token)
    {
        var install = plan.Install!;
        string root = Path.GetDirectoryName(plan.Exe)!;
        string ini = EnsureSafe(root, "config.ini");
        string work = EnsureSafe(root, ".steamcn-install-" + Guid.NewGuid().ToString("N"));
        string original = await File.ReadAllTextAsync(ini, new UTF8Encoding(false, true), token);
        var version = new Regex(@"(?m)^([ \t]*game_version[ \t]*=[ \t]*)" +
            Regex.Escape(plan.Source.Current) + @"(?=[ \t]*\r?$)");
        if (version.Matches(original).Count != 1) throw new IOException("版本配置发生变化。");
        string updated = version.Replace(original, m => m.Groups[1].Value + plan.Source.Version);
        var skipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string blockList = EnsureSafe(root, "CutsceneBlockList.jsonl");
        if (!install.IsZenless && File.Exists(blockList))
        {
            foreach (var line in File.ReadLines(blockList).Where(x => !string.IsNullOrWhiteSpace(x)))
            {
                using var json = JsonDocument.Parse(line);
                if (json.RootElement.TryGetProperty("fileName", out var name) &&
                    name.GetString() is string path && path.StartsWith("YuanShen_Data/StreamingAssets/VideoAssets/"))
                    skipped.Add(path);
            }
        }
        var changes = new List<(string Name, string? Staged)>();
        var repairs = new Dictionary<string, (Uri Folder, Dictionary<string, ChunkManifest.Entry> Files)>();
        var dispatch = new GenshinDispatchService(client);
        EnsureStopped(plan.Exe);
        Directory.CreateDirectory(work);
        var locks = new List<FileStream>();
        var blobs = install.Targets.Values.Select(x => x.Delta).OfType<DiffManifest.Blob>().DistinctBy(x => x.Id).ToList();
        try
        {
            // Planning precedes user confirmation. Pin verified inputs against writes while patching.
            foreach (var blob in blobs)
            {
                token.ThrowIfCancellationRequested();
                var file = File.OpenRead(EnsureSafe(plan.Root, blob.Id));
                locks.Add(file);
                progress.Report(new("复核安装包", locks.Count, blobs.Count));
                if (file.Length != blob.Size || !Convert.ToHexString(await MD5.HashDataAsync(file, token))
                    .Equals(blob.Md5, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("差分缓存已变化，请重新检查更新。");
            }
            int done = 0;
            foreach (var (name, item) in install.Targets)
            {
                token.ThrowIfCancellationRequested();
                progress.Report(new("校验并合并游戏文件", ++done, install.Targets.Count));
                string path = InstallManifest.Resolve(root, name, install.IsZenless);
                if (skipped.Contains(name) || await MatchesAsync(path, item.File.Size, item.File.Md5, token)) continue;
                string output = Path.Join(work, done + ".new");
                if (!await TryPatchAsync(plan, item, output, token) ||
                    !await MatchesAsync(output, item.File.Size, item.File.Md5, token))
                {
                    token.ThrowIfCancellationRequested();
                    progress.Report(new("正在修复游戏文件", done, install.Targets.Count));
                    if (!repairs.TryGetValue(item.Category, out var manifest))
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                        timeout.CancelAfter(TimeSpan.FromMinutes(3));
                        var result = await dispatch.RepairManifestAsync(plan, item.Category, timeout.Token);
                        manifest = (result.Folder, result.Files.Files.Where(x => x.Type == 0).ToDictionary(x => x.Path));
                        repairs.Add(item.Category, manifest);
                    }
                    if (!manifest.Files.TryGetValue(name, out var target) || target.Size != item.File.Size ||
                        target.Md5 != item.File.Md5) throw new InvalidDataException("修复清单与更新清单不一致。");
                    await RepairAsync(dispatch, manifest.Folder, target, output, token);
                    if (!await MatchesAsync(output, item.File.Size, item.File.Md5, token))
                        throw new InvalidDataException("新版文件校验失败，已停止安装。");
                }
                changes.Add((name, output));
            }
            foreach (var (name, old) in install.Removed)
            {
                if (await MatchesAsync(InstallManifest.Resolve(root, name, install.IsZenless), old.Size, old.Md5, token))
                    changes.Add((name, null));
            }

            string newIni = Path.Join(work, "new.ini");
            var bytes = await File.ReadAllBytesAsync(ini, token);
            bool bom = bytes.AsSpan().StartsWith(Encoding.UTF8.GetPreamble());
            if (Encoding.UTF8.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0)) != original ||
                Languages(plan.Exe, plan.Source) != plan.Languages)
                throw new IOException("安装期间游戏配置已改变，请重新检查。");
            await File.WriteAllTextAsync(newIni, updated, new UTF8Encoding(bom), token);
            EnsureStopped(plan.Exe);
            token.ThrowIfCancellationRequested();
            progress.Report(new("正在替换文件，请勿退出", 0, changes.Count + 1));
            Commit(root, work, changes, newIni, install.IsZenless);
            // Clean only blobs referenced by this main branch. Leave unrelated previews untouched.
            foreach (var file in locks) file.Dispose();
            locks.Clear();
            foreach (var delta in blobs)
            {
                try { File.Delete(EnsureSafe(plan.Root, delta.Id)); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        finally
        {
            foreach (var file in locks) file.Dispose();
            // Never discard backups if rollback failed.
            if (!File.Exists(Path.Join(work, "pending")))
            {
                try { Directory.Delete(work, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    internal static async Task<bool> TryPatchAsync(PatchPlan plan, InstallTarget item, string output, CancellationToken token)
    {
        if (item.Delta is not { } delta) return false;
        var root = Path.GetDirectoryName(plan.Exe)!;
        var source = delta.Original.Length == 0 ? null : InstallManifest.Resolve(root, delta.Original, plan.Install?.IsZenless == true);
        if (source != null && !await MatchesAsync(source, delta.OriginalSize, delta.OriginalMd5, token)) return false;
        bool copy = source == null && item.Mode is 0 or 1;
        string slice = copy ? output : output + ".diff";
        await using (var input = File.OpenRead(EnsureSafe(plan.Root, delta.Id)))
        await using (var dest = File.Create(slice))
        {
            input.Position = delta.Offset;
            var buffer = new byte[65536];
            for (long left = delta.Length; left > 0;)
            {
                var part = buffer.AsMemory(0, (int)Math.Min(buffer.Length, left));
                await input.ReadExactlyAsync(part, token);
                await dest.WriteAsync(part, token);
                left -= part.Length;
            }
        }
        if (copy) return true;
        try
        {
            // Only single-file patches are allowed. A directory patch could supply its own paths.
            using (var header = File.OpenRead(slice))
            {
                byte[] magic = new byte[8];
                if (header.Read(magic) != 8 || !magic.AsSpan().SequenceEqual("HDIFF13&"u8)) return false;
            }
            if (source == null)
            {
                source = output + ".empty";
                File.WriteAllBytes(source, []);
            }
            using var info = HPatch.CreateInstance(slice);
            var result = HPatch.Patch(info, slice, source, output, token: token);
            token.ThrowIfCancellationRequested();
            if (!result) return false;
            return true;
        }
        finally { File.Delete(slice); }
    }

    private static async Task RepairAsync(GenshinDispatchService dispatch, Uri folder, ChunkManifest.Entry target,
        string output, CancellationToken token)
    {
        await using var dest = File.Create(output);
        using var zstd = new Decompressor();
        foreach (var block in target.Blocks.OrderBy(x => x.Offset))
        {
            if (block.Offset != dest.Position || block.Size is <= 0 or > 16777216 ||
                block.Size > target.Size - dest.Position || block.Packed is <= 0 or > 16777216 ||
                !Regex.IsMatch(block.Id, @"^[0-9a-f]{16}_[0-9a-f]{32}\z"))
                throw new InvalidDataException("修复分块范围异常。");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            var packed = await dispatch.ReadAsync(HttpMethod.Get, new Uri(folder, block.Id), (int)block.Packed, timeout.Token);
            if (packed.Length != block.Packed || !Convert.ToHexString(MD5.HashData(packed))
                .Equals(block.PackedMd5, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("下载分块校验失败。");
            byte[] data = new byte[block.Size];
            if (zstd.Unwrap(packed, data) != block.Size || !Convert.ToHexString(MD5.HashData(data))
                .Equals(block.Md5, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("解压分块校验失败。");
            await dest.WriteAsync(data, token);
        }
    }

    // The replacement phase is deliberately non-cancellable. Restore in reverse order on failure.
    internal static void Commit(string root, string work, List<(string Name, string? Staged)> changes, string newIni, bool zenless = false)
    {
        string pending = Path.Join(work, "pending");
        File.WriteAllLines(pending, changes.Select(x => x.Name).Append("config.ini"));
        var undo = new Stack<(string Path, string? Backup)>();
        try
        {
            foreach (var (name, staged) in changes.Append(("config.ini", newIni)))
            {
                var path = name == "config.ini" ? EnsureSafe(root, name) : InstallManifest.Resolve(root, name, zenless);
                string backup = Path.Join(work, undo.Count + ".bak");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (staged == null) File.Move(path, backup);
                else if (File.Exists(path)) File.Replace(staged, path, backup);
                else
                {
                    File.Move(staged, path);
                    undo.Push((path, null));
                    continue;
                }
                undo.Push((path, backup));
            }
            File.Delete(pending);
        }
        catch
        {
            bool restored = true;
            foreach (var (path, backup) in undo)
            {
                try
                {
                    if (backup == null) File.Delete(path);
                    else File.Move(backup, path, true);
                }
                catch (Exception) { restored = false; }
            }
            if (!restored) throw new IOException($"回滚未完成，已保留备份 {work}，请使用官方启动器修复。");
            File.Delete(pending);
            throw;
        }
    }
}
