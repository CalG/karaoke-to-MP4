using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KaraokeToMp4.Health;

/// <summary>
/// Remembers song health results so a song's full check (graphics, and decoding its whole MP3) is done
/// once. A result is found by the song's content (SHA-256 of its files), so it follows a renamed or moved
/// song, and a repaired or replaced file is checked again. A result from an older version of the rules
/// (<see cref="SongHealthChecker.RulesVersion"/>) is checked again too.
/// <para>
/// It's only a cache: if the file is deleted or unreadable, songs are simply checked again. Songs not
/// seen for <see cref="MaxAge"/> are dropped, and the least recently seen go when there are more than
/// <see cref="MaxEntries"/>.
/// </para>
/// </summary>
public sealed class SongHealthCache
{
    private readonly object _lock = new();
    private Dictionary<string, Entry>? _entries;
    private bool _dirty;
    private DateTime _lastSave = DateTime.MinValue;

    /// <param name="filePath">The database file (created when the first result is saved).</param>
    public SongHealthCache(string filePath)
    {
        FilePath = filePath;
    }

    /// <summary>The database file.</summary>
    public string FilePath { get; }

    /// <summary>Songs not seen for this long are dropped. Default 365 days.</summary>
    public TimeSpan MaxAge { get; set; } = TimeSpan.FromDays(365);

    /// <summary>When there are more results than this, the least recently seen are dropped. Default 20,000.</summary>
    public int MaxEntries { get; set; } = 20_000;

    /// <summary>Unsaved results are written at most this often (and by <see cref="Save"/>). Default 10 s.</summary>
    public TimeSpan SaveInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The clock (replaceable for tests).</summary>
    public Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

    /// <summary>How many songs are remembered.</summary>
    public int Count
    {
        get
        {
            lock (_lock) return Load().Count;
        }
    }

    /// <summary>
    /// The song's health: remembered, or checked now with <paramref name="check"/> (the full check) and
    /// remembered. Results that depend on something missing at the time (ffmpeg not found, a file that
    /// couldn't be read) aren't remembered.
    /// </summary>
    public SongHealth GetOrCheck(string path, Func<string, SongHealth> check)
    {
        string? key;
        try
        {
            key = KeyFor(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            key = null;
        }
        if (key is null) return check(path);

        lock (_lock)
        {
            if (Load().TryGetValue(key, out var known) && known.Rules == SongHealthChecker.RulesVersion)
            {
                var now = Now();
                if (now - known.LastSeen > TimeSpan.FromDays(1))
                {
                    known.LastSeen = now;
                    _dirty = true;
                    SaveIfDue();
                }
                return new SongHealth(path, known.Kind, known.Status, known.Summary, known.Details);
            }
        }

        var health = check(path);
        if (!Remembered(health)) return health;
        lock (_lock)
        {
            var now = Now();
            Load()[key] = new Entry
            {
                Rules = SongHealthChecker.RulesVersion, Kind = health.Kind, Status = health.Status, Summary = health.Summary,
                Details = health.Details.ToList(), FirstChecked = now, LastSeen = now, Name = System.IO.Path.GetFileName(path),
            };
            _dirty = true;
            SaveIfDue();
        }
        return health;
    }

    /// <summary>Forgets the song's result, so it's checked again next time.</summary>
    public void Forget(string path)
    {
        var key = KeyFor(path);
        if (key is null) return;
        lock (_lock)
        {
            if (Load().Remove(key)) _dirty = true;
        }
    }

    /// <summary>
    /// Drops songs not seen for <see cref="MaxAge"/> (or <paramref name="olderThan"/>), then the least recently
    /// seen beyond <see cref="MaxEntries"/>, and saves. Returns how many were dropped.
    /// </summary>
    public int Purge(TimeSpan? olderThan = null)
    {
        lock (_lock)
        {
            var entries = Load();
            var before = entries.Count;
            PurgeLocked(entries, olderThan ?? MaxAge);
            _dirty |= entries.Count != before;
            Save();
            return before - entries.Count;
        }
    }

    /// <summary>Forgets every result (all songs get their full check again). Returns how many there were.</summary>
    public int Clear()
    {
        lock (_lock)
        {
            var count = Load().Count;
            _entries!.Clear();
            _dirty = true;
            Save();
            return count;
        }
    }

    /// <summary>How many songs haven't been seen for at least <paramref name="age"/>.</summary>
    public int CountUnseenFor(TimeSpan age)
    {
        lock (_lock)
        {
            var cutoff = Now() - age;
            return Load().Values.Count(e => e.LastSeen < cutoff);
        }
    }

    /// <summary>Writes unsaved results now (call when closing).</summary>
    public void Save()
    {
        lock (_lock)
        {
            if (!_dirty || _entries is null) return;
            try
            {
                var dir = System.IO.Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var temp = FilePath + ".saving";
                File.WriteAllText(temp, JsonSerializer.Serialize(new Database { Songs = _entries }, JsonOptions));
                File.Move(temp, FilePath, overwrite: true);
                _dirty = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Can't write it now (disk full, read-only...): try again next time. It's only a cache.
            }
            _lastSave = Now();
        }
    }

    /// <summary>
    /// What identifies the song's content: its type, plus a SHA-256 of each file the check reads (for a .cdg,
    /// the .cdg and its audio). Null for paths that aren't worth caching.
    /// </summary>
    internal static string? KeyFor(string path)
    {
        var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        var parts = new List<string> { ext };
        if (ext == ".cdg")
        {
            parts.Add(Hash(path));
            var audio = Cdg.CdgConverter.FindAudioForCdg(path);
            parts.Add(audio is null ? "no audio" : System.IO.Path.GetExtension(audio).ToLowerInvariant() + ":" + Hash(audio));
        }
        else if (File.Exists(path) && new FileInfo(path).Length > 0)
        {
            parts.Add(Hash(path));
        }
        else
        {
            return null;
        }
        return string.Join("|", parts);
    }

    private static string Hash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    /// <summary>Results that depend on something missing at the time are checked again next time.</summary>
    private static bool Remembered(SongHealth health) =>
        !health.Summary.StartsWith("Could not read the file", StringComparison.OrdinalIgnoreCase)
        && !health.Details.Any(d => d.StartsWith("MP3 not decoded", StringComparison.Ordinal));

    private void SaveIfDue()
    {
        if (Now() - _lastSave >= SaveInterval) Save();
    }

    private Dictionary<string, Entry> Load()
    {
        if (_entries is not null) return _entries;
        try
        {
            _entries = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<Database>(File.ReadAllText(FilePath), JsonOptions)?.Songs ?? new()
                : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            _entries = new(); // damaged or unreadable: start again (songs are just checked again)
        }
        var before = _entries.Count;
        PurgeLocked(_entries, MaxAge);
        _dirty = _entries.Count != before;
        _lastSave = Now();
        return _entries;
    }

    private void PurgeLocked(Dictionary<string, Entry> entries, TimeSpan olderThan)
    {
        var cutoff = Now() - olderThan;
        foreach (var key in entries.Where(e => e.Value.LastSeen < cutoff || e.Value.Rules != SongHealthChecker.RulesVersion).Select(e => e.Key).ToList())
            entries.Remove(key);
        if (entries.Count > MaxEntries)
            foreach (var key in entries.OrderBy(e => e.Value.LastSeen).Take(entries.Count - MaxEntries).Select(e => e.Key).ToList())
                entries.Remove(key);
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
    };

    private sealed class Database
    {
        public int Format { get; set; } = 1;
        public Dictionary<string, Entry> Songs { get; set; } = new();
    }

    private sealed class Entry
    {
        public int Rules { get; set; }
        public string Name { get; set; } = "";
        public string Kind { get; set; } = "";
        public SongHealthStatus Status { get; set; }
        public string Summary { get; set; } = "";
        public List<string> Details { get; set; } = new();
        public DateTime FirstChecked { get; set; }
        public DateTime LastSeen { get; set; }
    }
}
