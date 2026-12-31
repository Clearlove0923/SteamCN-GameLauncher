using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using ZstdSharp;

namespace SteamCNGameLauncher.Services.Update;

// The patch is a recipe for the exact, complete Kachina EXE, never an installation script.
// Each span replaces bytes omitted from "data" with one deterministic Zstd frame.
internal static class OfflineDelta
{
    internal const int MaxFile = 128 * 1024 * 1024;
    internal const int MaxPackage = 300_000_000;
    internal const int Level = 6;
    internal record Frame(int Offset, int Length, string Path, int Size, string Sha256);
    internal record Plan(int Schema, string From, string To, int Size, Frame[] Frames);

    internal static string Name(string from, string to) =>
        $"SteamCN-GameLauncher.Patch.{from}-{to}.zip";

    internal static byte[] Compress(Compressor encoder, byte[] bytes) => encoder.Wrap(bytes).ToArray();

    private static byte[] ReadBase(string root, Frame frame)
    {
        if (frame.Size is <= 0 or > MaxFile || !frame.Path.StartsWith("app/", StringComparison.Ordinal))
            throw new InvalidDataException("差分来源无效。");
        var path = root;
        foreach (var part in frame.Path.Split('/'))
        {
            if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.Contains('\\') || part.Contains(':'))
                throw new InvalidDataException("差分路径无效。");
            path = Path.Combine(path, part);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("差分路径包含链接。");
        }
        using var input = File.OpenRead(path);
        if (input.Length != frame.Size) throw new InvalidDataException("本地文件长度已变化。");
        var bytes = new byte[frame.Size];
        input.ReadExactly(bytes);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != frame.Sha256)
            throw new InvalidDataException("本地文件内容已变化。");
        return bytes;
    }

    // The caller verifies the ZIP before opening it, and the reconstructed EXE before launching.
    internal static void Rebuild(string patch, string output, string root, string from, string to,
        CancellationToken token, Action<long, long>? progress = null)
    {
        using var archive = ZipFile.OpenRead(patch);
        var manifest = archive.GetEntry("plan.json");
        var data = archive.GetEntry("data");
        if (archive.Entries.Count != 2 || manifest is null || manifest.Length > 4_000_000 ||
            data is null || data.Length > MaxPackage)
            throw new InvalidDataException("差分包格式无效。");
        using var json = manifest.Open();
        var plan = JsonSerializer.Deserialize<Plan>(json);
        if (plan is not { Schema: 1, Size: > 0 and <= MaxPackage, Frames.Length: > 0 and <= 20000 }
            || plan.From != from || plan.To != to)
            throw new InvalidDataException("差分版本不匹配。");

        using var literals = data.Open();
        using var target = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var encoder = new Compressor(Level);
        var buffer = new byte[128 * 1024];
        void CopyUntil(int end)
        {
            while (target.Position < end)
            {
                token.ThrowIfCancellationRequested();
                int count = (int)Math.Min(buffer.Length, end - target.Position);
                literals.ReadExactly(buffer.AsSpan(0, count));
                target.Write(buffer, 0, count);
            }
        }

        long work = 0, lastReport = 0;
        foreach (var frame in plan.Frames)
        {
            token.ThrowIfCancellationRequested();
            if (frame.Offset < target.Position || frame.Length <= 0 || frame.Length > plan.Size - frame.Offset ||
                (work += frame.Size) > 2_000_000_000)
                throw new InvalidDataException("差分片段无效。");
            CopyUntil(frame.Offset);
            var encoded = Compress(encoder, ReadBase(root, frame));
            if (encoded.Length != frame.Length) throw new InvalidDataException("差分压缩结果不一致。");
            target.Write(encoded);
            if (target.Position - lastReport >= 1024 * 1024)
            {
                lastReport = target.Position;
                progress?.Invoke(lastReport, plan.Size);
            }
        }
        CopyUntil(plan.Size);
        if (literals.ReadByte() != -1) throw new InvalidDataException("差分包包含多余数据。");
        progress?.Invoke(plan.Size, plan.Size);
    }
}
