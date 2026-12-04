using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WakfuCompanion;

var root = Directory.CreateTempSubdirectory("wakfu-frontend-test-");
await using var primary = await Mirror.StartAsync();
await using var backup = await Mirror.StartAsync();
try
{
    var script = Asset("startup script");
    var icon = Asset("lazy icon");
    var first = Publish(1, Asset("first index"), script, icon, compressed: true);
    var firstManifest = $"frontend-manifests/{first}.json";
    primary.Delays[firstManifest + ".gz"] = TimeSpan.FromSeconds(9);
    primary.Files[Blob(script)] = Encoding.UTF8.GetBytes("corrupt script");
    primary.Files.TryRemove(Blob(icon), out _);
    using (var store = new FrontendStore(null, root.FullName, [primary.Uri, backup.Uri]))
    {
        await store.CheckAsync(default);
        Require(store.Active?.Id == first, "first version activates after startup fallback");
        Require(primary.Count(firstManifest + ".gz") == 1 && primary.Count(firstManifest) + backup.Count(firstManifest) == 0,
            "slow compressed manifest is accepted without fetching plain JSON");
        Require(backup.Count(Blob(script)) == 1, "corrupt startup asset retries on backup");
        Require(primary.Count(Blob(icon)) + backup.Count(Blob(icon)) == 0, "icons are not prefetched");
        Require(await Read(store, store.Active!, "assets/icon.png") == "lazy icon", "lazy asset retries on backup");
        Require(primary.Count(Blob(icon)) == 1 && backup.Count(Blob(icon)) == 1, "lazy fallback requested the same hash");

        var second = Publish(2, Asset("second index"), script, Asset("new icon"), compressed: true);
        primary.Files.TryRemove($"frontend-manifests/{second}.json.gz", out _);
        await store.CheckAsync(default);
        Require(store.Active?.Id == second, "second version activates");
        Require(primary.Count($"frontend-manifests/{second}.json") == 1, "missing compressed copy falls back to plain manifest");
        Require(primary.Count(Blob(script)) == 1 && backup.Count(Blob(script)) == 1, "unchanged asset reused across versions");
        Require(await Read(store, store.GetBuild(first)!, "assets/icon.png") == "lazy icon", "old tab stays pinned to its release");
        Require(await store.ResolveAssetAsync(store.Active!, "unknown.png", default) is null, "unlisted asset is not fetched");
        Require(backup.Count(Blob(icon)) == 1, "cached icons are not fetched again");

        var third = Publish(3, Asset("third index"), script, icon);
        primary.Files.TryRemove($"frontend-manifests/{third}.json", out _);
        backup.Files[$"frontend-manifests/{third}.json"] = Encoding.UTF8.GetBytes("not the expected manifest");
        await store.CheckAsync(default);
        var failure = JsonSerializer.SerializeToElement(store.Status);
        Require(failure.GetProperty("status").GetString() == "failed" && store.Active?.Id == second,
            "failed update keeps the working build");
        var report = failure.GetProperty("diagnostics")[0].GetString()!;
        Require(report.Contains("HTTP_404") && report.Contains("HASH_MISMATCH") && !report.Contains(root.FullName),
            "report distinguishes mirror errors without exposing local paths");
    }

    var calls = primary.Requests.Count + backup.Requests.Count;
    using var offline = new FrontendStore(null, root.FullName, []);
    await offline.CheckAsync(default);
    Require(offline.Active?.Version == 2 && await Read(offline, offline.Active, "index.html") == "second index",
        "cached startup works offline");
    Require(primary.Requests.Count + backup.Requests.Count == calls, "offline start made no remote requests");
    Console.WriteLine("Frontend cache, release pinning, lazy loading and dual-mirror fallback passed.");
}
finally { root.Delete(recursive: true); }

string Publish(long version, (FrontendStore.Asset Entry, byte[] Data) index,
    (FrontendStore.Asset Entry, byte[] Data) script, (FrontendStore.Asset Entry, byte[] Data) icon, bool compressed = false)
{
    string revision = new('a', 40);
    var manifest = new FrontendStore.Manifest(version, revision, 2, ["index.html", "assets/main.js"],
        new() { ["index.html"] = index.Entry, ["assets/main.js"] = script.Entry, ["assets/icon.png"] = icon.Entry });
    var data = JsonSerializer.SerializeToUtf8Bytes(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    var id = Hash(data);
    using var packed = new MemoryStream();
    using (var gzip = new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true)) gzip.Write(data);
    foreach (var mirror in new[] { primary, backup })
    {
        mirror.Files["frontend-latest.json"] = JsonSerializer.SerializeToUtf8Bytes(new { version, revision, protocol = 2, sha256 = id, manifestGzip = compressed });
        mirror.Files[$"frontend-manifests/{id}.json"] = data;
        if (compressed) mirror.Files[$"frontend-manifests/{id}.json.gz"] = packed.ToArray();
        foreach (var asset in new[] { index, script, icon }) mirror.Files[Blob(asset)] = asset.Data;
    }
    return id;
}

static (FrontendStore.Asset Entry, byte[] Data) Asset(string text)
{
    var data = Encoding.UTF8.GetBytes(text);
    return (new(Hash(data), data.Length), data);
}

static string Blob((FrontendStore.Asset Entry, byte[] Data) asset) =>
    $"frontend-assets/{asset.Entry.Sha256[..2]}/{asset.Entry.Sha256[2..]}";

static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

static async Task<string> Read(FrontendStore store, FrontendStore.Build build, string path) =>
    await File.ReadAllTextAsync((await store.ResolveAssetAsync(build, path, default))!);

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

sealed class Mirror(WebApplication app) : IAsyncDisposable
{
    public Uri Uri => new(app.Urls.Single() + "/");
    public ConcurrentDictionary<string, byte[]> Files { get; } = new();
    public ConcurrentQueue<string> Requests { get; } = new();
    public ConcurrentDictionary<string, TimeSpan> Delays { get; } = new();
    public int Count(string path) => Requests.Count(request => request == path);

    public static async Task<Mirror> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var mirror = new Mirror(app);
        app.Run(async context =>
        {
            var path = context.Request.Path.Value!.TrimStart('/');
            mirror.Requests.Enqueue(path);
            if (mirror.Delays.TryGetValue(path, out var delay)) await Task.Delay(delay, context.RequestAborted);
            if (mirror.Files.TryGetValue(path, out var data)) await context.Response.Body.WriteAsync(data);
            else context.Response.StatusCode = 404;
        });
        await app.StartAsync();
        return mirror;
    }

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync();
        await app.DisposeAsync();
    }
}
