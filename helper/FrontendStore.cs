using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace WakfuCompanion;

internal sealed class FrontendStore(string? developmentSite, string root, IReadOnlyList<Uri> mirrors) : IDisposable
{
    private const int Protocol = 2;
    private const int MaxManifestBytes = 8 * 1024 * 1024;
    private const int MaxAssetBytes = 32 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = MaxAssetBytes };
    private readonly SemaphoreSlim network = new(8);
    private readonly SemaphoreSlim[] blobLocks = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1)).ToArray();
    private volatile Build? active = LoadCached(developmentSite, root);
    private volatile Build? previous;
    private volatile UpdateProgress progress = new("idle");
    private volatile string[] diagnostics = [];
    private int checking;

    public object Status
    {
        get
        {
            var build = active;
            var update = progress;
            return new { ready = build is not null, version = build?.Version ?? 0, revision = build?.Revision,
                status = update.Status, downloadedBytes = update.PreparedBytes, totalBytes = update.TotalBytes,
                frontendProtocol = Protocol, diagnostics };
        }
    }
    public Build? Active => active;

    private static bool IsHash(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= 'a' and <= 'f' or >= '0' and <= '9');

    private static bool Matches(byte[] data, string hash) =>
        Convert.ToHexString(SHA256.HashData(data)).Equals(hash, StringComparison.OrdinalIgnoreCase);

    private static string ManifestUrl(string hash) => $"frontend-manifests/{hash}.json";
    private static string BlobUrl(string hash) => $"frontend-assets/{hash[..2]}/{hash[2..]}";
    private static string ManifestPath(string root, string hash) => Path.Combine(root, ManifestUrl(hash));

    private static Manifest? ParseManifest(byte[] data, string id)
    {
        if (data.Length > MaxManifestBytes || !Matches(data, id)) return null;
        var manifest = JsonSerializer.Deserialize<Manifest>(data, Json);
        if (manifest is not { Protocol: Protocol, Version: > 0, Revision.Length: 40, Files: not null, Startup.Length: > 0 } ||
            !manifest.Startup.Contains("index.html", StringComparer.Ordinal) ||
            manifest.Startup.Any(path => path is null || !manifest.Files.ContainsKey(path)) ||
            manifest.Files.Values.Any(asset => asset is null || !IsHash(asset.Sha256) || asset.Size is < 0 or > MaxAssetBytes))
            return null;
        return manifest;
    }

    private static Build? ReadBuild(string root, string id)
    {
        if (!IsHash(id)) return null;
        try
        {
            if (ParseManifest(File.ReadAllBytes(ManifestPath(root, id)), id) is { } manifest)
                return new(id, manifest.Version, manifest.Revision, manifest, null, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return null;
    }

    private static Build? LoadCached(string? site, string root)
    {
        if (site is not null) return new("development", 0, "development", null, null, site);
        try
        {
            string id = File.ReadAllText(Path.Combine(root, "active-v2.txt")).Trim();
            if (ReadBuild(root, id) is { Manifest: { } manifest } build &&
                manifest.Startup.All(path => IsCached(root, manifest.Files[path]))) return build;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }

        try
        {
            string id = File.ReadAllText(Path.Combine(root, "active.txt")).Trim();
            return ReadLegacyBuild(root, id);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return null;
    }

    // Keep an already-installed ZIP build usable during the protocol transition.
    private static Build? ReadLegacyBuild(string root, string id)
    {
        if (!IsHash(id)) return null;
        try
        {
            string directory = Path.Combine(root, id);
            if (!File.Exists(Path.Combine(directory, "index.html"))) return null;
            var legacy = JsonSerializer.Deserialize<Release>(File.ReadAllText(Path.Combine(directory, "frontend-release.json")), Json);
            if (legacy is { Protocol: 1, Version: > 0, Sha256: not null } && legacy.Sha256 == id)
                return new(id, legacy.Version, legacy.Revision, null, null, directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return null;
    }

    public Build? GetBuild(string id)
    {
        var current = active;
        if (current?.Id == id) return current;
        var retained = previous;
        if (retained?.Id == id) return retained;
        retained = ReadBuild(root, id) ?? ReadLegacyBuild(root, id);
        if (retained is not null) previous = retained;
        return retained;
    }

    public async Task RunAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
        do { await CheckAsync(stop); }
        while (await timer.WaitForNextTickAsync(stop));
    }

    public async Task CheckAsync(CancellationToken stop)
    {
        if (Interlocked.Exchange(ref checking, 1) != 0) return;
        try { await DownloadNewerAsync(stop); }
        finally { Volatile.Write(ref checking, 0); }
    }

    private async Task DownloadNewerAsync(CancellationToken stop)
    {
        progress = new("checking");
        diagnostics = [];
        var notes = new ConcurrentQueue<string>();
        var candidates = await Task.WhenAll(mirrors.Select(async mirror =>
        {
            try
            {
                using var timeout = Deadline(stop, 8);
                using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(mirror, "frontend-latest.json"));
                request.Headers.CacheControl = new() { NoCache = true };
                using var response = await http.SendAsync(request, timeout.Token);
                response.EnsureSuccessStatusCode();
                var release = await response.Content.ReadFromJsonAsync<Release>(Json, timeout.Token);
                if (release is { Protocol: Protocol, Version: > 0, Revision.Length: 40 } && IsHash(release.Sha256))
                    return (mirror, release);
                notes.Enqueue($"{mirror.Host} / frontend-latest.json: INVALID_RELEASE");
            }
            catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException or NotSupportedException)
            {
                notes.Enqueue($"{mirror.Host} / frontend-latest.json: {FailureCode(error)}");
            }
            return (mirror, release: (Release?)null);
        }));

        bool failed = false;
        var attempted = new HashSet<string>();
        foreach (var (mirror, release) in candidates.OrderByDescending(candidate => candidate.release?.Version))
        {
            if (stop.IsCancellationRequested) return;
            var current = active;
            if (release is null || (current is not null && (release.Version < current.Version ||
                (release.Version == current.Version && current.Manifest is not null))) || !attempted.Add(release.Sha256)) continue;
            try
            {
                active = await InstallAsync(mirror, release, stop);
                progress = new("updated");
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
                HttpRequestException or JsonException or OperationCanceledException)
            {
                failed = true;
                notes.Enqueue($"{release.Revision[..7]} / {progress.Status}: " +
                    (error is FrontendFetchException ? error.Message : FailureCode(error)));
            }
        }
        diagnostics = notes.ToArray();
        progress = new(failed ? "failed" : candidates.Any(entry => entry.release is not null) ? "current" : "offline");
    }

    private async Task<Build> InstallAsync(Uri mirror, Release release, CancellationToken stop)
    {
        progress = new("manifest");
        var data = await FetchVerifiedAsync(ManifestUrl(release.Sha256), release.Sha256, null, mirror, stop, release.ManifestGzip);
        var manifest = ParseManifest(data, release.Sha256);
        if (manifest is null || manifest.Version != release.Version || manifest.Revision != release.Revision)
            throw new InvalidDataException("Frontend manifest does not match release.");

        var needed = manifest.Startup.Select(path => manifest.Files[path]).DistinctBy(asset => asset.Sha256)
            .Where(asset => !IsCached(root, asset)).ToArray();
        long total = needed.Sum(asset => (long)asset.Size);
        long prepared = 0;
        var build = new Build(release.Sha256, release.Version, release.Revision, manifest, mirror, null);
        progress = new("downloading", 0, total);
        await Parallel.ForEachAsync(needed, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = stop },
            async (asset, token) =>
            {
                await EnsureBlobAsync(asset, build.PreferredMirror, token);
                lock (needed)
                {
                    prepared += asset.Size;
                    progress = new("downloading", prepared, total);
                }
            });

        progress = new("activating");
        await WriteAtomicAsync(ManifestPath(root, build.Id), data, stop);
        await WriteAtomicAsync(Path.Combine(root, "active-v2.txt"), System.Text.Encoding.ASCII.GetBytes(build.Id), stop);
        return build;
    }

    public async Task<string?> ResolveAssetAsync(Build build, string path, CancellationToken stop)
    {
        if (build.Directory is { } directory)
        {
            if (Path.IsPathRooted(path) || path.Contains(':')) return null;
            string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;
            string file = Path.GetFullPath(path, folder);
            return file.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && File.Exists(file) ? file : null;
        }
        return build.Manifest!.Files.TryGetValue(path, out var asset) ? await EnsureBlobAsync(asset, build.PreferredMirror, stop) : null;
    }

    private static bool IsCached(string root, Asset asset)
    {
        var file = new FileInfo(Path.Combine(root, BlobUrl(asset.Sha256)));
        return file.Exists && file.Length == asset.Size;
    }

    private async Task<string> EnsureBlobAsync(Asset asset, Uri? mirror, CancellationToken stop)
    {
        string relative = BlobUrl(asset.Sha256);
        string file = Path.Combine(root, relative);
        if (IsCached(root, asset)) return file;
        var gate = blobLocks[Convert.ToInt32(asset.Sha256[..2], 16)];
        await gate.WaitAsync(stop);
        try
        {
            if (!IsCached(root, asset))
            {
                var data = await FetchVerifiedAsync(relative, asset.Sha256, asset.Size, mirror, stop);
                await WriteAtomicAsync(file, data, stop);
            }
            return file;
        }
        finally { gate.Release(); }
    }

    private async Task<byte[]> FetchVerifiedAsync(string path, string hash, int? size, Uri? preferred, CancellationToken stop,
        bool preferGzip = false)
    {
        var failures = new List<string>();
        foreach (var mirror in mirrors.OrderByDescending(mirror => mirror == preferred))
        {
            await network.WaitAsync(stop);
            try
            {
                using var timeout = Deadline(stop, size is null ? 35 : 15);
                var data = await FetchAsync(mirror, path, hash, preferGzip, timeout.Token);
                if (data.Length > (size ?? MaxManifestBytes) || (size is not null && size != data.Length))
                    failures.Add($"{mirror.Host}: SIZE_MISMATCH ({data.Length} bytes)");
                else if (!Matches(data, hash)) failures.Add($"{mirror.Host}: HASH_MISMATCH");
                else return data;
            }
            catch (Exception error) when (!stop.IsCancellationRequested && (error is HttpRequestException or OperationCanceledException))
            {
                failures.Add($"{mirror.Host}: {FailureCode(error)}");
            }
            finally { network.Release(); }
        }
        throw new FrontendFetchException($"{path} — {string.Join("; ", failures)}");
    }

    private async Task<byte[]> FetchAsync(Uri mirror, string path, string hash, bool preferGzip, CancellationToken stop)
    {
        if (preferGzip)
        {
            try
            {
                var packed = await http.GetByteArrayAsync(new Uri(mirror, path + ".gz"), stop);
                using var input = new GZipStream(new MemoryStream(packed), CompressionMode.Decompress);
                using var output = new MemoryStream();
                var buffer = new byte[64 * 1024];
                int count;
                while ((count = await input.ReadAsync(buffer, stop)) != 0)
                {
                    if (output.Length + count > MaxManifestBytes) throw new InvalidDataException("Expanded manifest too large.");
                    output.Write(buffer, 0, count);
                }
                var data = output.ToArray();
                if (Matches(data, hash)) return data;
            }
            catch (Exception error) when (error is InvalidDataException || error is HttpRequestException { StatusCode: HttpStatusCode.NotFound }) { }
            // Older mirrors may not have the sidecar yet. The plain manifest has the same content hash.
        }
        return await http.GetByteArrayAsync(new Uri(mirror, path), stop);
    }

    private static CancellationTokenSource Deadline(CancellationToken stop, int seconds)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        return timeout;
    }

    private static string FailureCode(Exception error) => error switch
    {
        HttpRequestException { StatusCode: { } code } => $"HTTP_{(int)code}",
        HttpRequestException request => $"NETWORK_{request.HttpRequestError}",
        OperationCanceledException => "TIMEOUT_OR_CANCELLED",
        UnauthorizedAccessException => "CACHE_ACCESS_DENIED",
        InvalidDataException => "INVALID_MANIFEST",
        JsonException or NotSupportedException => "INVALID_JSON",
        IOException io => $"CACHE_IO_0x{io.HResult:X8}",
        _ => "UNKNOWN"
    };

    private static async Task WriteAtomicAsync(string target, byte[] data, CancellationToken stop)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string temp = $"{target}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, data, stop);
            File.Move(temp, target, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    public void Dispose() => http.Dispose();
    private sealed class FrontendFetchException(string message) : IOException(message);
    private sealed record UpdateProgress(string Status, long PreparedBytes = 0, long? TotalBytes = null);
    private sealed record Release(long Version, string Revision, int Protocol, string Sha256, bool ManifestGzip = false);
    public sealed record Asset(string Sha256, int Size);
    public sealed record Manifest(long Version, string Revision, int Protocol, string[] Startup, Dictionary<string, Asset> Files);
    public sealed record Build(string Id, long Version, string Revision, Manifest? Manifest, Uri? PreferredMirror, string? Directory);
}
