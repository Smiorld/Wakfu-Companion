using System.Security.Cryptography;

namespace WakfuCompanion;

internal sealed class LogSource(string appData, string stateDirectory, string? explicitDirectory)
{
    public static readonly string[] Names = ["wakfu.log", "wakfu_chat.log"];
    private readonly string preference = Path.Combine(stateDirectory, "log-directory.txt");
    private readonly Dictionary<string, LogState> files = new();
    private readonly object gate = new();
    private string? directory = explicitDirectory ?? ReadPreference(stateDirectory);
    private DateTime nextSearch;
    private readonly Dictionary<string, (long Main, long Chat)> observed = new(StringComparer.OrdinalIgnoreCase);

    public string? DirectoryPath { get { lock (gate) return directory; } }

    private static string? ReadPreference(string root)
    {
        try { return File.ReadAllText(Path.Combine(root, "log-directory.txt")).Trim(); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static bool HasPair(string path) => Names.All(name => File.Exists(Path.Combine(path, name)));

    public bool SelectDirectory(string path)
    {
        if (!HasPair(path)) return false;
        lock (gate)
        {
            if (!string.Equals(directory, path, StringComparison.OrdinalIgnoreCase))
            {
                directory = path;
                files.Clear();
            }
            File.WriteAllText(preference, path);
        }
        return true;
    }

    private string? Discover()
    {
        string root = Path.Combine(appData, "zaap", "gamesLogs");
        var candidates = new List<string> { Path.Combine(root, "wakfu", "logs") };
        var gameRoots = new EnumerationOptions { IgnoreInaccessible = true };
        if (Directory.Exists(root))
        {
            candidates.AddRange(Directory.EnumerateDirectories(root, "*", gameRoots)
                .Where(path => Path.GetFileName(path).StartsWith("wakfu", StringComparison.OrdinalIgnoreCase))
                .Select(path => Path.Combine(path, "logs")));
        }
        var ranked = candidates.Distinct(StringComparer.OrdinalIgnoreCase).Where(HasPair)
            .Select(path =>
            {
                var main = new FileInfo(Path.Combine(path, Names[0]));
                var chat = new FileInfo(Path.Combine(path, Names[1]));
                var pair = (main.Length, chat.Length);
                bool growing = observed.TryGetValue(path, out var last) &&
                    (pair.Item1 > last.Main || pair.Item2 > last.Chat);
                observed[path] = pair;
                return new { path, growing, recent = new[] { main.LastWriteTimeUtc, chat.LastWriteTimeUtc }.Max() };
            }).OrderByDescending(entry => entry.growing).ThenByDescending(entry => entry.recent).ToList();
        if (ranked.Count > 1 && ranked.All(entry => !entry.growing) && !sampledMultipleDirectories)
        {
            sampledMultipleDirectories = true;
            return null;
        }
        return ranked.FirstOrDefault()?.path;
    }

    private bool sampledMultipleDirectories;

    public async Task MonitorAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        do
        {
            try { Status(); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        } while (await timer.WaitForNextTickAsync(stop));
    }

    public object Status()
    {
        lock (gate)
        {
            if (string.IsNullOrWhiteSpace(directory) && DateTime.UtcNow >= nextSearch)
            {
                nextSearch = DateTime.UtcNow.AddSeconds(2);
                directory = Discover();
            }
            return new
            {
                directory,
                files = Names.Select(name =>
                {
                    try
                    {
                        var info = Inspect(name);
                        return new { name, ready = true, info.Size, info.Generation, info.Modified, error = (string?)null };
                    }
                    catch (IOException error)
                    {
                        return new { name, ready = false, Size = 0L, Generation = "", Modified = 0L, error = (string?)error.Message };
                    }
                    catch (UnauthorizedAccessException error)
                    {
                        return new { name, ready = false, Size = 0L, Generation = "", Modified = 0L, error = (string?)error.Message };
                    }
                }).ToArray()
            };
        }
    }

    public LogInfo Inspect(string name)
    {
        lock (gate)
        {
            using var stream = Open(name);
            return Inspect(name, stream);
        }
    }

    public byte[] Read(string name, string generation, long start, long end)
    {
        lock (gate)
        {
            using var stream = Open(name);
            var info = Inspect(name, stream);
            if (info.Generation != generation || end > info.Size)
                throw new IOException("Log changed while reading.");
            if (start < 0 || end < start || end - start > 64L * 1024 * 1024)
                throw new ArgumentOutOfRangeException(nameof(start));
            var bytes = new byte[end - start];
            stream.Position = start;
            stream.ReadExactly(bytes);
            return bytes;
        }
    }

    private FileStream Open(string name)
    {
        if (!Names.Contains(name)) throw new ArgumentException("Unknown log.");
        if (directory is null) throw new FileNotFoundException("Waiting for the Wakfu log directory.");
        return new FileStream(Path.Combine(directory, name), FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
    }

    private LogInfo Inspect(string name, FileStream stream)
    {
        var file = new FileInfo(stream.Name);
        long length = stream.Length;
        if (!files.TryGetValue(name, out var state) || state.Created != file.CreationTimeUtc ||
            length < state.PhysicalLength ||
            !Fingerprint(stream, state.Size).SequenceEqual(state.Fingerprint))
        {
            state = new LogState(file.CreationTimeUtc, Guid.NewGuid().ToString("N"));
            files[name] = state;
        }

        // A snapshot ends at a line boundary, so a partially written UTF-8 line is read next time.
        if (length != state.PhysicalLength)
        {
            state.Size = LastCompleteLine(stream, state.Size, length);
            state.PhysicalLength = length;
            state.Fingerprint = Fingerprint(stream, state.Size);
        }
        return new LogInfo(state.Size, state.Generation, new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeMilliseconds());
    }

    private static byte[] Fingerprint(FileStream stream, long boundary)
    {
        int count = (int)Math.Min(boundary, 128);
        if (count == 0) return [];
        Span<byte> sample = stackalloc byte[count * 2];
        stream.Position = 0;
        stream.ReadExactly(sample[..count]);
        stream.Position = boundary - count;
        stream.ReadExactly(sample[count..]);
        return SHA256.HashData(sample);
    }

    private static long LastCompleteLine(FileStream stream, long start, long end)
    {
        Span<byte> block = stackalloc byte[4096];
        while (end > start)
        {
            int count = (int)Math.Min(end - start, block.Length);
            long offset = end - count;
            stream.Position = offset;
            stream.ReadExactly(block[..count]);
            int newline = block[..count].LastIndexOf((byte)'\n');
            if (newline >= 0) return offset + newline + 1;
            end = offset;
        }
        return start;
    }

    private sealed class LogState(DateTime created, string generation)
    {
        public DateTime Created { get; } = created;
        public string Generation { get; } = generation;
        public long PhysicalLength { get; set; }
        public long Size { get; set; }
        public byte[] Fingerprint { get; set; } = [];
    }
}

internal record LogInfo(long Size, string Generation, long Modified);
