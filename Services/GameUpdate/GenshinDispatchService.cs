using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using ProtoBuf;
using ZstdSharp;

namespace SteamCNGameLauncher.Services.GameUpdate;

// Shared Sophon manifest for preview downloads and main-branch installation.
[ProtoContract]
internal sealed class DiffManifest
{
    [ProtoMember(1)] public List<Entry> Files { get; set; } = [];
    [ProtoMember(2)] public List<Removal> Removals { get; set; } = [];
    [ProtoMember(3)] public int Mode { get; set; }
    [ProtoContract] internal sealed class Removal
    {
        [ProtoMember(1)] public string Tag { get; set; } = "";
        [ProtoMember(2)] public DiffManifest? Collection { get; set; }
    }
    [ProtoContract] internal sealed class Entry
    {
        [ProtoMember(1)] public string Path { get; set; } = "";
        [ProtoMember(2)] public long Size { get; set; }
        [ProtoMember(3)] public string Md5 { get; set; } = "";
        [ProtoMember(4)] public List<Delta> Deltas { get; set; } = [];
    }
    [ProtoContract] internal sealed class Delta
    {
        [ProtoMember(1)] public string Tag { get; set; } = "";
        [ProtoMember(2)] public Blob? File { get; set; }
    }
    [ProtoContract] internal sealed class Blob
    {
        [ProtoMember(1)] public string Id { get; set; } = "";
        [ProtoMember(4)] public long Size { get; set; }
        [ProtoMember(5)] public string Md5 { get; set; } = "";
        [ProtoMember(6)] public long Offset { get; set; }
        [ProtoMember(7)] public long Length { get; set; }
        [ProtoMember(8)] public string Original { get; set; } = "";
        [ProtoMember(9)] public long OriginalSize { get; set; }
        [ProtoMember(10)] public string OriginalMd5 { get; set; } = "";
    }
}

[ProtoContract]
internal sealed class ChunkManifest
{
    [ProtoMember(1)] public List<Entry> Files { get; set; } = [];
    [ProtoContract] internal sealed class Entry
    {
        [ProtoMember(1)] public string Path { get; set; } = "";
        [ProtoMember(2)] public List<Block> Blocks { get; set; } = [];
        [ProtoMember(3)] public int Type { get; set; }
        [ProtoMember(4)] public long Size { get; set; }
        [ProtoMember(5)] public string Md5 { get; set; } = "";
    }
    [ProtoContract] internal sealed class Block
    {
        [ProtoMember(1)] public string Id { get; set; } = "";
        [ProtoMember(2)] public string Md5 { get; set; } = "";
        [ProtoMember(3)] public long Offset { get; set; }
        [ProtoMember(4)] public long Packed { get; set; }
        [ProtoMember(5)] public long Size { get; set; }
        [ProtoMember(7)] public string PackedMd5 { get; set; } = "";
    }
}

internal sealed class GenshinDispatchService(HttpClient client)
{
    private static string Field(JsonElement e, string key) => e.GetProperty(key).GetString()
        ?? throw new InvalidDataException("缺少官方资源字段。");

    internal async Task<byte[]> ReadAsync(HttpMethod method, Uri url, int limit, CancellationToken token)
    {
        using var request = new HttpRequestMessage(method, url);
        using var result = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        result.EnsureSuccessStatusCode();
        if (result.Content.Headers.ContentLength > limit) throw new InvalidDataException("官方清单超过大小限制。");
        await using var body = await result.Content.ReadAsStreamAsync(token);
        var buffer = new byte[(int)(result.Content.Headers.ContentLength ?? limit) + 1];
        int length = await body.ReadAtLeastAsync(buffer, buffer.Length, false, token);
        if (length > limit) throw new InvalidDataException("官方清单超过大小限制。");
        return buffer[..length];
    }

    private async Task<JsonElement> MetadataAsync(HttpMethod method, Uri url, CancellationToken token)
    {
        var obj = JsonSerializer.Deserialize<JsonElement>(await ReadAsync(method, url, 2 * 1024 * 1024, token));
        if (obj.GetProperty("retcode").GetInt32() != 0) throw new InvalidDataException("官方资源接口暂不可用。");
        return obj.GetProperty("data");
    }

    public async Task<Dictionary<string, PatchFile>> ResolveAsync(PatchSource source, HashSet<string> categories,
        IProgress<PatchProgress> progress, CancellationToken token, InstallManifest? install = null)
    {
        if (source.IsUpdate != (install != null)) throw new InvalidOperationException("更新模式不一致。");
        var options = source.Match.ProviderOptions;
        string Option(string key) => options[key].GetString()!;
        var api = new Uri(Option("updateBranchUrl") + "?launcher_id=" + Uri.EscapeDataString(Option("launcher_id"))
            + "&language=" + Uri.EscapeDataString(Option("language")));
        var data = await MetadataAsync(HttpMethod.Get, api, token);
        var row = data.GetProperty("game_branches").EnumerateArray().Single(x =>
            Field(x.GetProperty("game"), "id") == Option("updateGameId") &&
            Field(x.GetProperty("game"), "biz") == Option("gameBiz"));
        var main = row.GetProperty("main");
        var branch = source.IsUpdate ? main : row.GetProperty("pre_download");
        if ((!source.IsUpdate && Field(main, "tag") != source.Current) ||
            branch.ValueKind != JsonValueKind.Object || Field(branch, "tag") != source.Version ||
            Version.Parse(source.Version) <= Version.Parse(source.Current))
            throw new InvalidDataException("官方分支已变化，请重新检查更新。");
        if (!branch.TryGetProperty("diff_tags", out var tags) || tags.ValueKind != JsonValueKind.Array ||
            !tags.EnumerateArray().Any(tag => tag.GetString() == source.Current))
            throw new InvalidDataException("此版本未提供适用的差分更新，请使用官方启动器。");
        var query = string.Join("&", new[] { "branch", "package_id", "password" }
            .Select(k => k + "=" + Uri.EscapeDataString(Field(branch, k))));
        var build = await MetadataAsync(HttpMethod.Post, new Uri(Option("sophonPatchUrl") + "?" + query), token);
        if (Field(build, "tag") != source.Version) throw new InvalidDataException("官方清单目标版本不一致。");
        if (install != null)
            install.ChunkUrl = new Uri(Option("sophonChunkUrl") + "?" + query);
        return await ReadBuildAsync(build, source.Current, new Uri(Option("sophonCdn")), categories, progress, token, install,
            splitChapters: source.Match.GameId == "zenless-zone-zero");
    }

    private static Uri Directory(JsonElement e, string kind, Uri cdn)
    {
        var uri = new Uri(Field(e, "url_prefix").TrimEnd('/') + "/");
        if (uri.Scheme != "https" || uri.Host != cdn.Host || !uri.IsDefaultPort ||
            uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "" ||
            !uri.AbsolutePath.StartsWith((cdn.AbsolutePath == "/" ? "/client_app/sophon/" : cdn.AbsolutePath) + kind + "/", StringComparison.Ordinal)
            || e.GetProperty("encryption").GetInt32() != 0 ||
            (e.TryGetProperty("url_suffix", out var suffix) && !string.IsNullOrEmpty(suffix.GetString())))
            throw new InvalidDataException("不支持此资源地址，请使用官方启动器。");
        return uri;
    }

    private async Task<T> ReadManifestAsync<T>(JsonElement item, Uri cdn, CancellationToken token)
    {
        var meta = item.GetProperty("manifest");
        var id = Field(meta, "id");
        if (!Regex.IsMatch(id, @"^manifest_[a-zA-Z0-9_-]{1,128}\z") ||
            !int.TryParse(Field(meta, "compressed_size"), out int size) || size is <= 0 or > 16777216 ||
            !int.TryParse(Field(meta, "uncompressed_size"), out int length) || length is <= 0 or > 33554432)
            throw new InvalidDataException("资源清单格式异常。");
        var url = new Uri(Directory(item.GetProperty("manifest_download"), "manifests", cdn), id);
        var bytes = await ReadAsync(HttpMethod.Get, url, size, token);
        if (bytes.Length != size) throw new InvalidDataException("清单下载不完整。");
        using var stream = new DecompressionStream(new MemoryStream(bytes));
        var raw = new byte[length + 1];
        if (await stream.ReadAtLeastAsync(raw, raw.Length, false, token) != length ||
            !Convert.ToHexString(MD5.HashData(raw.AsSpan(0, length))).Equals(Field(meta, "checksum"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("资源清单校验失败。");
        return Serializer.Deserialize<T>(new MemoryStream(raw, 0, length));
    }

    internal async Task<(Uri Folder, ChunkManifest Files)> RepairManifestAsync(PatchPlan plan, string category, CancellationToken token)
    {
        var build = await MetadataAsync(HttpMethod.Get, plan.Install!.ChunkUrl, token);
        if (Field(build, "tag") != plan.Source.Version) throw new InvalidDataException("修复版本已变化。");
        var cdn = new Uri(plan.Source.Match.ProviderOptions["sophonCdn"].GetString()!);
        var item = build.GetProperty("manifests").EnumerateArray().Single(x => Field(x, "matching_field") == category);
        var folder = Directory(item.GetProperty("chunk_download"), "chunks", cdn);
        return (folder, await ReadManifestAsync<ChunkManifest>(item, cdn, token));
    }

    internal async Task<Dictionary<string, PatchFile>> ReadBuildAsync(JsonElement build, string current, Uri cdn,
        HashSet<string> categories, IProgress<PatchProgress> progress, CancellationToken token, InstallManifest? install = null,
        bool splitChapters = false)
    {
        var files = new Dictionary<string, PatchFile>(StringComparer.OrdinalIgnoreCase);
        int count = 0;
        var index = build.GetProperty("manifests").EnumerateArray()
            .ToDictionary(x => Field(x, "matching_field"));
        var selected = new HashSet<string>(categories);
        if (splitChapters)
        {
            foreach (var field in index.Keys)
            {
                if (Regex.IsMatch(field, @"^[0-9]+\z")) selected.Add(field);
                else if (Regex.IsMatch(field, @"^(zh-cn|ja-jp|ko-kr|en-us)-[0-9]+\z"))
                {
                    if (categories.Contains(field[..5])) selected.Add(field);
                }
                else if (field is not ("game" or "zh-cn" or "ja-jp" or "ko-kr" or "en-us"))
                    throw new InvalidDataException("无法识别资源分组，请使用官方启动器。");
            }
        }
        foreach (var batch in selected.Chunk(6))
        {
            if (batch.Any(key => !index.ContainsKey(key)))
                throw new InvalidDataException("缺少游戏或已安装语音清单。");
            var manifests = await Task.WhenAll(batch.Select(key =>
                ReadManifestAsync<DiffManifest>(index[key], cdn, token)));
            foreach (var (category, manifest) in batch.Zip(manifests))
            {
                progress.Report(new(install == null ? "核对预下载清单" : "核对正式更新清单", count++, selected.Count));
                var item = index[category];
                var folder = Directory(item.GetProperty("diff_download"), "diffs", cdn);
                install?.Add(manifest, current, category);
                bool found = false;
                foreach (var delta in manifest.Files.SelectMany(x => x.Deltas).Where(x => x.Tag == current))
                {
                    token.ThrowIfCancellationRequested();
                    var file = delta.File;
                    if (file == null || file.Size <= 0 || !Regex.IsMatch(file.Id, @"^[0-9a-f]{16}_[0-9a-f]{32}\z")
                        || file.Id[17..] != file.Md5)
                        throw new InvalidDataException("差分文件标识异常。");
                    var patch = new PatchFile(new Uri(folder, file.Id), file.Id, file.Size, file.Md5);
                    if (files.TryGetValue(file.Id, out var old) && (old.Size != patch.Size || old.Md5 != patch.Md5))
                        throw new InvalidDataException("差分文件信息冲突。");
                    files.TryAdd(file.Id, patch);
                    found = true;
                }
                if (!found && install == null && categories.Contains(category)) throw new InvalidDataException("未找到适用的差分文件，请使用官方启动器。");
            }
        }
        return files;
    }
}
