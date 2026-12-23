using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using ProtoBuf;
using ZstdSharp;

namespace SteamCNGameLauncher.Services.GameUpdate;

// Only the fields required for caching whole Sophon diff blobs. No game files are patched.
[ProtoContract]
internal sealed class DiffManifest
{
    [ProtoMember(1)] public List<Entry> Files { get; set; } = [];
    [ProtoContract] internal sealed class Entry
    {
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
    }
}

internal sealed class GenshinDispatchService(HttpClient client)
{
    private static string Field(JsonElement e, string key) => e.GetProperty(key).GetString()
        ?? throw new InvalidDataException("缺少官方预下载字段。");

    private async Task<byte[]> ReadAsync(HttpMethod method, Uri url, int limit, CancellationToken token)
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
        if (obj.GetProperty("retcode").GetInt32() != 0) throw new InvalidDataException("官方预下载接口暂不可用。");
        return obj.GetProperty("data");
    }

    public async Task<Dictionary<string, PatchFile>> ResolveAsync(PatchSource source, HashSet<string> categories,
        IProgress<PatchProgress> progress, CancellationToken token)
    {
        var options = source.Match.ProviderOptions;
        string Option(string key) => options[key].GetString()!;
        var api = new Uri(Option("updateBranchUrl") + "?launcher_id=" + Uri.EscapeDataString(Option("launcher_id"))
            + "&language=" + Uri.EscapeDataString(Option("language")));
        var data = await MetadataAsync(HttpMethod.Get, api, token);
        var row = data.GetProperty("game_branches").EnumerateArray().Single(x =>
            Field(x.GetProperty("game"), "id") == Option("updateGameId") &&
            Field(x.GetProperty("game"), "biz") == Option("gameBiz"));
        if (Field(row.GetProperty("main"), "tag") != source.Current ||
            !row.TryGetProperty("pre_download", out var pre) || pre.ValueKind != JsonValueKind.Object ||
            Field(pre, "tag") != source.Version || Version.Parse(source.Version) <= Version.Parse(source.Current))
            throw new InvalidDataException("预下载分支已变化，请重新检查更新。");
        if (!pre.TryGetProperty("diff_tags", out var tags) || tags.ValueKind != JsonValueKind.Array ||
            !tags.EnumerateArray().Any(tag => tag.GetString() == source.Current))
            throw new InvalidDataException("此版本未提供适用的差分预下载，请使用官方启动器。");
        var query = string.Join("&", new[] { "branch", "package_id", "password" }
            .Select(k => k + "=" + Uri.EscapeDataString(Field(pre, k))));
        var build = await MetadataAsync(HttpMethod.Post, new Uri(Option("sophonPatchUrl") + "?" + query), token);
        if (Field(build, "tag") != source.Version) throw new InvalidDataException("官方清单目标版本不一致。");
        return await ReadBuildAsync(build, source.Current, new Uri(Option("sophonCdn")), categories, progress, token);
    }

    internal async Task<Dictionary<string, PatchFile>> ReadBuildAsync(JsonElement build, string current, Uri cdn,
        HashSet<string> categories, IProgress<PatchProgress> progress, CancellationToken token)
    {
        Uri Directory(JsonElement e, string kind)
        {
            var uri = new Uri(Field(e, "url_prefix").TrimEnd('/') + "/");
            if (uri.Scheme != "https" || uri.Host != cdn.Host || !uri.IsDefaultPort ||
                uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "" ||
                !uri.AbsolutePath.StartsWith("/client_app/sophon/" + kind + "/", StringComparison.Ordinal)
                || e.GetProperty("encryption").GetInt32() != 0 ||
                (e.TryGetProperty("url_suffix", out var suffix) && !string.IsNullOrEmpty(suffix.GetString())))
                throw new InvalidDataException("不支持此预下载地址，请使用官方启动器。");
            return uri;
        }

        var files = new Dictionary<string, PatchFile>(StringComparer.OrdinalIgnoreCase);
        int count = 0;
        foreach (string category in categories)
        {
            progress.Report(new("核对预下载清单", count++, categories.Count));
            var item = build.GetProperty("manifests").EnumerateArray()
                .Single(x => Field(x, "matching_field") == category);
            var meta = item.GetProperty("manifest");
            var id = Field(meta, "id");
            if (!Regex.IsMatch(id, @"^manifest_[a-zA-Z0-9_-]{1,128}\z") ||
                !int.TryParse(Field(meta, "compressed_size"), out int size) || size is <= 0 or > 16777216 ||
                !int.TryParse(Field(meta, "uncompressed_size"), out int length) || length is <= 0 or > 33554432)
                throw new InvalidDataException("预下载清单格式异常。");
            var url = new Uri(Directory(item.GetProperty("manifest_download"), "manifests"), id);
            var folder = Directory(item.GetProperty("diff_download"), "diffs");
            var bytes = await ReadAsync(HttpMethod.Get, url, size, token);
            if (bytes.Length != size) throw new InvalidDataException("清单下载不完整。");
            using var stream = new DecompressionStream(new MemoryStream(bytes));
            var raw = new byte[length + 1];
            if (await stream.ReadAtLeastAsync(raw, raw.Length, false, token) != length ||
                !Convert.ToHexString(MD5.HashData(raw.AsSpan(0, length))).Equals(Field(meta, "checksum"), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("预下载清单校验失败。");
            var manifest = Serializer.Deserialize<DiffManifest>(new MemoryStream(raw, 0, length));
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
            if (!found) throw new InvalidDataException("未找到适用的差分文件，请使用官方启动器。");
        }
        return files;
    }
}
