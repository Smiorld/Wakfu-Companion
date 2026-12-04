using System.IO.Compression;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace WakfuCompanion;

internal sealed class FrontendStore(string? developmentSite, string root, IReadOnlyList<Uri> mirrors) : IDisposable
{
    private const int Protocol = 1;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(8)
    };
    private volatile Build? active = LoadActive(developmentSite, root);
    private volatile string status = "idle";
    private int checking;

    public object Status
    {
        get
        {
            var build = active;
            return new { ready = build is not null, version = build?.Release.Version ?? 0, revision = build?.Release.Revision, status };
        }
    }
    public Build? Active => active;

    private static Build? LoadActive(string? developmentSite, string root)
    {
        if (developmentSite is not null)
            return new Build(developmentSite, new Release(0, "development", Protocol, "", ""));

        try
        {
            string id = File.ReadAllText(Path.Combine(root, "active.txt")).Trim();
            return FindBuild(root, id);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    private static Build? ReadBuild(string directory)
    {
        if (!File.Exists(Path.Combine(directory, "index.html")) ||
            !File.Exists(Path.Combine(directory, "frontend-release.json"))) return null;
        try
        {
            var release = JsonSerializer.Deserialize<Release>(
                File.ReadAllText(Path.Combine(directory, "frontend-release.json")), Json);
            return release is { Protocol: Protocol } ? new Build(directory, release) : null;
        }
        catch (JsonException) { return null; }
    }

    private static Build? FindBuild(string root, string id)
    {
        if (id.Length != 64 || !id.All(Uri.IsHexDigit)) return null;
        return ReadBuild(Path.Combine(root, id));
    }

    public Build? GetBuild(string id)
    {
        var current = active;
        if (id == current?.Id) return current;
        return FindBuild(root, id);
    }

    public async Task RunAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
        do
        {
            await CheckAsync(stop);
        } while (await timer.WaitForNextTickAsync(stop));
    }

    public async Task CheckAsync(CancellationToken stop)
    {
        if (Interlocked.Exchange(ref checking, 1) != 0) return;
        try { await DownloadNewerAsync(stop); }
        finally { Volatile.Write(ref checking, 0); }
    }

    private async Task DownloadNewerAsync(CancellationToken stop)
    {
        status = "checking";
        var candidates = await Task.WhenAll(mirrors.Select(async mirror =>
        {
            try
            {
                var release = await http.GetFromJsonAsync<Release>(
                    new Uri(mirror, "frontend-update.json"), stop);
                return (mirror, release: Valid(release) ? release : null);
            }
            catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException)
            {
                return (mirror, release: (Release?)null);
            }
        }));

        bool failed = false;
        foreach (var (mirror, release) in candidates.OrderByDescending(candidate => candidate.release?.Version))
        {
            if (stop.IsCancellationRequested) return;
            if (release is null || release.Version <= (active?.Release.Version ?? 0)) continue;
            try
            {
                status = "downloading";
                active = await InstallAsync(mirror, release, stop);
                status = "updated";
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                InvalidDataException or HttpRequestException or OperationCanceledException)
            {
                failed = true;
            }
        }
        status = failed ? "failed" : candidates.Any(entry => entry.release is not null) ? "current" : "offline";
    }

    private static bool Valid(Release? release) => release is { Protocol: Protocol, Version: > 0, Sha256.Length: 64 } &&
        release.Sha256.All(Uri.IsHexDigit) && release.Package == $"frontend-{release.Version}.zip";

    private async Task<Build> InstallAsync(Uri mirror, Release release, CancellationToken stop)
    {
        var stage = Path.Combine(root, $".stage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stage);
        try
        {
            string zip = Path.Combine(stage, "bundle.zip");
            using (var response = await http.GetAsync(new Uri(mirror, release.Package), HttpCompletionOption.ResponseHeadersRead, stop))
            {
                response.EnsureSuccessStatusCode();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
                await using var output = File.Create(zip);
                byte[] buffer = new byte[64 * 1024];
                int count;
                while ((count = await input.ReadAsync(buffer, timeout.Token)) > 0)
                {
                    if (output.Length + count > 128L * 1024 * 1024) throw new InvalidDataException("Update too large.");
                    await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token);
                }
            }

            await using (var input = File.OpenRead(zip))
                if (!Convert.ToHexString(await SHA256.HashDataAsync(input, stop)).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Update hash mismatch.");

            string extracted = Path.Combine(stage, "site");
            using (var archive = ZipFile.OpenRead(zip))
            {
                if (archive.Entries.Sum(entry => entry.Length) > 256L * 1024 * 1024)
                    throw new InvalidDataException("Expanded update too large.");
                archive.ExtractToDirectory(extracted);
            }
            var build = ReadBuild(extracted);
            if (build is null || build.Release.Version != release.Version || build.Release.Revision != release.Revision)
                throw new InvalidDataException("Update version mismatch.");

            string id = release.Sha256.ToLowerInvariant();
            string target = Path.Combine(root, id);
            // Store the transport hash locally so older open tabs can keep using this immutable route.
            await File.WriteAllTextAsync(Path.Combine(extracted, "frontend-release.json"),
                JsonSerializer.Serialize(release, Json), stop);
            if (!Directory.Exists(target)) Directory.Move(extracted, target);
            var installed = FindBuild(root, id) ?? throw new InvalidDataException("Invalid installed update.");
            string pointer = Path.Combine(stage, "active.txt");
            await File.WriteAllTextAsync(pointer, id, stop);
            File.Move(pointer, Path.Combine(root, "active.txt"), overwrite: true);
            return installed;
        }
        finally
        {
            try { Directory.Delete(stage, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public void Dispose() => http.Dispose();
    public sealed record Release(long Version, string Revision, int Protocol, string Package, string Sha256);
    public sealed record Build(string Directory, Release Release)
    {
        public string Id => string.IsNullOrEmpty(Release.Sha256) ? "development" : Release.Sha256.ToLowerInvariant();
    }
}
