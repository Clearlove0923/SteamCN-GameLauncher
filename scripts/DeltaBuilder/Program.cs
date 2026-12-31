using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SteamCNGameLauncher.Services.Update;
using ZstdSharp;
using static SteamCNGameLauncher.Services.Update.OfflineDelta;

if (args.Length < 2) throw new ArgumentException("prepare|pack <release directory> [previous publish directories]");
var run = Path.GetFullPath(args[1]);
var publish = Path.Combine(run, "publish");
var metadata = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(run, "kachina.metadata.json"))).RootElement;
var version = Version.Parse(metadata.GetProperty("tag_name").GetString()!);
var state = Path.Combine(run, "delta-input.json");
var package = Path.Combine(run, $"SteamCN-GameLauncher.Update.{version}.exe");

if (args[0] == "prepare")
{
    // Explicit publish directories take precedence. Automatic discovery only uses completed releases.
    var roots = args.Skip(2).Select(Path.GetFullPath).ToList();
    if (roots.Count == 0)
        roots.AddRange(Directory.EnumerateDirectories(Path.GetDirectoryName(run)!, "v*-*")
            .Where(d => File.Exists(Path.Combine(d, "SHA256SUMS.txt")))
            .OrderByDescending(Directory.GetLastWriteTimeUtc).Select(d => Path.Combine(d, "publish")));
    var baselines = new Dictionary<Version, string>();
    foreach (var root in roots)
    {
        var exe = Path.Combine(root, "app", "SteamCN-GameLauncher.exe");
        if (!File.Exists(exe)) continue;
        var info = FileVersionInfo.GetVersionInfo(exe);
        var v = new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
        if (v < version && v.Major > 0) baselines.TryAdd(v, root);
    }
    var inputs = baselines.OrderByDescending(x => x.Key).Take(3)
        .Select(x => new Baseline(x.Key.ToString(), x.Value, new())).ToArray();
    if (inputs.Length > 0)
    {
        using var encoder = new Compressor(Level);
        using var decoder = new Decompressor();
        var seen = new HashSet<string>();
        foreach (var item in metadata.GetProperty("hashed").EnumerateArray())
        {
            var name = item.GetProperty("file_name").GetString()!.Replace('\\', '/');
            var size = item.GetProperty("size").GetInt64();
            var id = item.GetProperty("xxh").GetString()!;
            if (!name.StartsWith("app/") || size is < 1024 or > MaxFile || !seen.Add(id)) continue;
            var current = File.ReadAllBytes(Path.Combine(publish, name));
            var hash = Convert.ToHexString(SHA256.HashData(current));
            var reuse = false;
            foreach (var input in inputs)
            {
                var previous = new FileInfo(Path.Combine(input.Root, name));
                if (!previous.Exists || previous.Length != size) continue;
                using var stream = previous.OpenRead();
                if (Convert.ToHexString(SHA256.HashData(stream)) != hash) continue;
                input.Files.Add(id, new Frame(0, 0, name, current.Length, hash));
                reuse = true;
            }
            if (!reuse) continue;

            // Kachina names Zstd frames by the hash of the *uncompressed* content.
            // Normalize only the frames reused by patches, before the builder generates offsets.
            var blob = Path.Combine(run, "kachina-hashed", id);
            var encoded = Compress(encoder, current);
            if (!decoder.Unwrap(encoded, current.Length).SequenceEqual(current))
                throw new InvalidDataException($"Zstd round trip failed: {name}");
            File.WriteAllBytes(blob, encoded);
        }
    }
    File.WriteAllText(state, JsonSerializer.Serialize(inputs));
    Console.WriteLine($"Delta baselines: {inputs.Length}");
    return;
}

if (args[0] != "pack") throw new ArgumentException(args[0]);
var sources = JsonSerializer.Deserialize<Baseline[]>(File.ReadAllText(state))!;
if (sources.Length == 0 || new FileInfo(package).Length > MaxPackage)
{
    Console.WriteLine("No compatible baseline or full package over patch limit. Shipping full update only.");
    return;
}
var full = File.ReadAllBytes(package);
var offsets = FindFrames(full);
foreach (var input in sources)
{
    var frames = offsets.Where(x => input.Files.ContainsKey(x.Id))
        .Select(x => input.Files[x.Id] with { Offset = x.Offset, Length = x.Length }).ToArray();
    if (frames.Length == 0) continue;
    var plan = new Plan(1, input.Version, version.ToString(), full.Length, frames);
    var file = Path.Combine(run, OfflineDelta.Name(plan.From, plan.To));
    using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
    {
        using (var json = zip.CreateEntry("plan.json").Open()) JsonSerializer.Serialize(json, plan);
        using var data = zip.CreateEntry("data", CompressionLevel.Fastest).Open();
        int cursor = 0;
        foreach (var frame in frames)
        {
            data.Write(full, cursor, frame.Offset - cursor);
            cursor = frame.Offset + frame.Length;
        }
        data.Write(full, cursor, full.Length - cursor);
    }
    if (new FileInfo(file).Length >= full.Length)
    {
        File.Delete(file);
        continue;
    }
    var check = file + ".check";
    try
    {
        Rebuild(file, check, input.Root, plan.From, plan.To, CancellationToken.None);
        using var stream = File.OpenRead(check);
        if (!SHA256.HashData(stream).SequenceEqual(SHA256.HashData(full)))
            throw new InvalidDataException($"Reconstruction failed: {file}");
    }
    finally { File.Delete(check); }
    Console.WriteLine($"Verified {Path.GetFileName(file)}: {new FileInfo(file).Length} bytes, {frames.Length} frames");
}

// Kachina 0.5.1 TLV: !IN\0, big-endian name size, name, big-endian payload size, payload.
// Leave the PE, config, index, metadata and any non-reusable blobs byte-for-byte intact.
static List<(string Id, int Offset, int Length)> FindFrames(byte[] full)
{
    int pos = full.AsSpan().IndexOf("!IN\0\0\u0006\0INDEX"u8);
    if (pos < 0) throw new InvalidDataException("Missing Kachina index");
    var frames = new List<(string, int, int)>();
    while (pos < full.Length)
    {
        if (!full.AsSpan(pos).StartsWith("!IN\0"u8)) throw new InvalidDataException("Invalid Kachina TLV");
        int n = BinaryPrimitives.ReadUInt16BigEndian(full.AsSpan(pos + 4));
        var key = Encoding.ASCII.GetString(full, pos + 6, n);
        int length = BinaryPrimitives.ReadInt32BigEndian(full.AsSpan(pos + 6 + n));
        pos += 10 + n;
        if (length < 0 || length > full.Length - pos) throw new InvalidDataException("Invalid Kachina length");
        frames.Add((key, pos, length));
        pos += length;
    }
    return frames;
}

record Baseline(string Version, string Root, Dictionary<string, Frame> Files);
