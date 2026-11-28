using KaraokeToMp4.Health;

namespace KaraokeToMp4.Tests;

public class SongHealthCacheTests
{
    private static string Song(TempDir dir, string name = "Song", int seconds = 2)
    {
        File.WriteAllBytes(dir.File(name + ".mp3"), Mp3InspectorTests.Mp3(seconds));
        return TestFiles.WriteTemp(dir.Path, name + ".cdg", TestFiles.SimpleCdg(seconds));
    }

    private sealed class Counter
    {
        public int Checks;
        public SongHealth Check(string path)
        {
            Checks++;
            return new SongHealth(path, "MP3+G", SongHealthStatus.CannotVerify, "No error-correction data.", new[] { "MP3: 77 frames" });
        }
    }

    [Fact]
    public void ASongIsCheckedOnce_AndRemembered_EvenAfterTheProgramRestarts()
    {
        using var dir = new TempDir();
        var song = Song(dir);
        var db = dir.File("health.json");
        var counter = new Counter();

        var cache = new SongHealthCache(db);
        var first = cache.GetOrCheck(song, counter.Check);
        var second = cache.GetOrCheck(song, counter.Check);
        cache.Save();
        var third = new SongHealthCache(db).GetOrCheck(song, counter.Check); // a new run of the program

        Assert.Equal(1, counter.Checks);
        Assert.Equal(first.Summary, second.Summary);
        Assert.Equal(first.Details, third.Details);
        Assert.Equal(song, third.Path);
    }

    [Fact]
    public void ARenamedOrMovedSong_KeepsItsResult()
    {
        using var dir = new TempDir();
        var song = Song(dir);
        var counter = new Counter();
        var cache = new SongHealthCache(dir.File("health.json"));
        cache.GetOrCheck(song, counter.Check);

        Directory.CreateDirectory(dir.File("moved"));
        File.Move(dir.File("Song.mp3"), dir.File("moved/Other name.mp3"));
        File.Move(song, dir.File("moved/Other name.cdg"));
        var moved = cache.GetOrCheck(dir.File("moved/Other name.cdg"), counter.Check);

        Assert.Equal(1, counter.Checks);
        Assert.EndsWith("Other name.cdg", moved.Path);
    }

    [Fact]
    public void AChangedFile_IsCheckedAgain_GraphicsOrAudio()
    {
        using var dir = new TempDir();
        var song = Song(dir);
        var counter = new Counter();
        var cache = new SongHealthCache(dir.File("health.json"));
        cache.GetOrCheck(song, counter.Check);

        File.WriteAllBytes(dir.File("Song.mp3"), Mp3InspectorTests.Mp3(3)); // e.g. repaired, or replaced
        cache.GetOrCheck(song, counter.Check);
        File.WriteAllBytes(song, TestFiles.SimpleCdg(3));
        cache.GetOrCheck(song, counter.Check);

        Assert.Equal(3, counter.Checks);
    }

    [Fact]
    public void ResultsMissingTheDecode_AreNotRemembered()
    {
        using var dir = new TempDir();
        var song = Song(dir);
        var checks = 0;
        var cache = new SongHealthCache(dir.File("health.json"));
        SongHealth NoFfmpeg(string p)
        {
            checks++;
            return new SongHealth(p, "MP3+G", SongHealthStatus.CannotVerify, "No error-correction data.",
                new[] { "MP3 not decoded (ffmpeg not found): noise bursts and undecodable frames can't be ruled out." });
        }
        cache.GetOrCheck(song, NoFfmpeg);
        cache.GetOrCheck(song, NoFfmpeg);
        Assert.Equal(2, checks);
    }

    [Fact]
    public void SongsNotSeenForAYear_AreDropped()
    {
        using var dir = new TempDir();
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var cache = new SongHealthCache(dir.File("health.json")) { Now = () => now };
        var counter = new Counter();
        var old = Song(dir, "Old");
        var recent = Song(dir, "Recent", 3);
        cache.GetOrCheck(old, counter.Check);
        now = now.AddDays(300);
        cache.GetOrCheck(recent, counter.Check);
        now = now.AddDays(100);                                  // "Old" last seen 400 days ago

        Assert.Equal(1, cache.CountUnseenFor(TimeSpan.FromDays(365)));
        Assert.Equal(1, cache.Purge());
        Assert.Equal(1, cache.Count);
        cache.GetOrCheck(recent, counter.Check);
        Assert.Equal(2, counter.Checks);                         // "Recent" still remembered
    }

    [Fact]
    public void SeeingASong_KeepsItFresh()
    {
        using var dir = new TempDir();
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var cache = new SongHealthCache(dir.File("health.json")) { Now = () => now };
        var song = Song(dir);
        var counter = new Counter();
        cache.GetOrCheck(song, counter.Check);
        now = now.AddDays(300);
        cache.GetOrCheck(song, counter.Check);                   // seen again
        now = now.AddDays(300);
        Assert.Equal(0, cache.Purge());
    }

    [Fact]
    public void TooManySongs_DropsTheLeastRecentlySeen()
    {
        using var dir = new TempDir();
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var cache = new SongHealthCache(dir.File("health.json")) { Now = () => now, MaxEntries = 2 };
        var counter = new Counter();
        var songs = Enumerable.Range(1, 3).Select(i => Song(dir, $"S{i}", i + 1)).ToList();
        foreach (var s in songs)
        {
            cache.GetOrCheck(s, counter.Check);
            now = now.AddDays(2);
        }
        cache.Purge();
        Assert.Equal(2, cache.Count);
        cache.GetOrCheck(songs[0], counter.Check);              // the oldest one went
        Assert.Equal(4, counter.Checks);
    }

    [Fact]
    public void ADeletedOrDamagedDatabase_JustMeansCheckingAgain()
    {
        using var dir = new TempDir();
        var song = Song(dir);
        var db = dir.File("health.json");
        var counter = new Counter();
        var cache = new SongHealthCache(db);
        cache.GetOrCheck(song, counter.Check);
        cache.Save();

        File.WriteAllText(db, "{ this is not json");
        new SongHealthCache(db).GetOrCheck(song, counter.Check);
        File.Delete(db);
        new SongHealthCache(db).GetOrCheck(song, counter.Check);
        Assert.Equal(3, counter.Checks);
    }

    [Fact]
    public void ResultsFromOlderRules_AreCheckedAgain()
    {
        using var dir = new TempDir();
        var song = Song(dir);
        var db = dir.File("health.json");
        var counter = new Counter();
        var cache = new SongHealthCache(db);
        cache.GetOrCheck(song, counter.Check);
        cache.Save();
        File.WriteAllText(db, File.ReadAllText(db).Replace($"\"Rules\":{SongHealthChecker.RulesVersion}", "\"Rules\":0"));

        new SongHealthCache(db).GetOrCheck(song, counter.Check);
        Assert.Equal(2, counter.Checks);
    }

    [Fact]
    public void Clear_ForgetsEverything()
    {
        using var dir = new TempDir();
        var counter = new Counter();
        var cache = new SongHealthCache(dir.File("health.json"));
        var song = Song(dir);
        cache.GetOrCheck(song, counter.Check);
        Assert.Equal(1, cache.Clear());
        cache.GetOrCheck(song, counter.Check);
        Assert.Equal(2, counter.Checks);
    }
}
