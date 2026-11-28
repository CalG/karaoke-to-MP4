using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using KaraokeToMp4.Audio;
using KaraokeToMp4.Health;
using KaraokeToMp4.Metadata;

namespace KaraokeToMp4.Tests;

public class HealthGroupTests
{
    private static HealthSummary Of(SongHealthStatus status, string summary, string kind = "MP3+G") =>
        SongHealthGroups.Classify(new SongHealth("x.cdg", kind, status, summary, new[] { "a detail" }));

    [Theory]
    [InlineData(SongHealthStatus.NoIssues, "OK - no damage found", HealthGroup.PlayableVerified, "")]
    [InlineData(SongHealthStatus.CannotVerify, "No error-correction data, so graphics damage can't be ruled out.", HealthGroup.PlayableNotVerified, "no error-correction data")]
    [InlineData(SongHealthStatus.CannotRepair, "No error-correction data, and the graphics are 12 s shorter than the MP3 (3:01 vs 3:13): the .cdg is probably cut off.", HealthGroup.PlayableNotVerified, "CDG shorter than the MP3")]
    [InlineData(SongHealthStatus.CannotRepair, "No error-correction data, and the MP3 is 12 s longer than the graphics. Cannot detect if this was intentional.", HealthGroup.PlayableNotVerified, "CDG shorter than the MP3")]
    [InlineData(SongHealthStatus.OnlyMusic, "The .cdg file is empty (music only).", HealthGroup.PlayableNoLyrics, "")]
    [InlineData(SongHealthStatus.Repairable, "1,234 damaged packets (all repairable).", HealthGroup.ErrorRepaired, "1,234 bad CDG frames")]
    [InlineData(SongHealthStatus.CannotRepair, "No error-correction data, and 17 invalid graphics instructions; 3 graphics tiles drawn off-screen.", HealthGroup.ErrorCannotVerify, "17 invalid CDG instructions, 3 CDG tiles off-screen")]
    [InlineData(SongHealthStatus.CannotRepair, "5,000 graphics packets (9.5%) are too damaged to repair.", HealthGroup.ErrorCannotRepair, "5,000 graphics packets too damaged")]
    [InlineData(SongHealthStatus.OnlyLyrics, "No matching audio file, e.g. .mp3 (lyrics only).", HealthGroup.ErrorNoMusic, "")]
    [InlineData(SongHealthStatus.CannotRepair, "No error-correction data, and MP3: the audio has 4 damaged sections (90,000 bytes).", HealthGroup.ErrorMusicDamaged, "MP3 damaged")]
    [InlineData(SongHealthStatus.CannotRepair, "No error-correction data, and the MP3 is 40 s shorter than the graphics (2:00 vs 2:40): the audio is probably cut off.", HealthGroup.ErrorMusicDamaged, "MP3 cut off (shorter than the lyrics)")]
    public void Groups(SongHealthStatus status, string summary, HealthGroup group, string reason)
    {
        var h = Of(status, summary);
        Assert.Equal(group, h.Group);
        Assert.Equal(reason, h.Reason);
    }

    [Fact]
    public void OnlyMissingOrDamagedMusicBlocksPlaying()
    {
        Assert.True(Of(SongHealthStatus.OnlyLyrics, "No matching audio file.").BlocksPlaying);
        Assert.True(Of(SongHealthStatus.CannotRepair, "Not a valid MIDI file.", "KAR").BlocksPlaying);
        Assert.True(Of(SongHealthStatus.CannotRepair, "The file is cut off: part of the song is missing (it plays, but stops early).", "KAR").BlocksPlaying);
        Assert.False(Of(SongHealthStatus.CannotRepair, "5,000 graphics packets (9.5%) are too damaged to repair.").BlocksPlaying);
        Assert.False(Of(SongHealthStatus.Repairable, "Malformed data that can be cleaned up (Track 1: ...)", "MIDI").BlocksPlaying);
    }

    [Fact]
    public void Caution_HasTheGroupReasonAndLengths()
    {
        var h = SongHealthGroups.Classify(new SongHealth("x.cdg", "MP3+G", SongHealthStatus.CannotRepair,
            "No error-correction data, and the graphics are 12 s shorter than the MP3 (3:01 vs 3:13): the .cdg is probably cut off.",
            new[] { "10,860 packets (3:01); error-correction data: no", "MP3: 8,320 frames, 3:13.4" }));
        Assert.Equal("Caution: Playable · not verified: CDG shorter than the MP3 (CDG 3:01, MP3 3:13)", h.Caution);
    }

    [Theory]
    [InlineData(HealthGroup.PlayableNotVerified, "CDG shorter than the MP3", "3:01", "3:13")]
    [InlineData(HealthGroup.ErrorRepaired, "1,234 bad CDG frames", "3:01", null)]
    [InlineData(HealthGroup.PlayableVerified, "", null, null)]
    public void Tag_RoundTrips(HealthGroup group, string reason, string? cdg, string? mp3)
    {
        var summary = new HealthSummary(group, reason) { CdgLength = cdg, Mp3Length = mp3 };
        Assert.StartsWith("KaraokeToMp4: ", summary.ToTag());
        Assert.Equal(summary, HealthSummary.FromTag(summary.ToTag()));
    }

    [Fact]
    public void Tag_ReadsTheLegacyPrefix_AndIgnoresOtherComments()
    {
        Assert.Equal(HealthGroup.ErrorRepaired, HealthSummary.FromTag("KaraokeRecorder: Error · repaired: 12 bad CDG frames (CDG 3:01)")!.Group);
        Assert.Null(HealthSummary.FromTag("Encoded by someone else"));
    }
}

public class Mp4TagsTests
{
    private static byte[] Box(string type, params byte[][] children)
    {
        var body = children.SelectMany(c => c).ToArray();
        var box = new byte[8 + body.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(box, (uint)box.Length);
        Encoding.Latin1.GetBytes(type).CopyTo(box, 4);
        body.CopyTo(box, 8);
        return box;
    }

    [Fact]
    public void ReadsTheComment_WhereverMoovIs()
    {
        var text = "KaraokeToMp4: Error · repaired: 12 bad CDG frames (CDG 3:01)";
        var data = Box("data", new byte[] { 0, 0, 0, 1 }, new byte[4], Encoding.UTF8.GetBytes(text));
        var moov = Box("moov", Box("mvhd", new byte[100]), Box("udta", Box("meta", new byte[4], Box("hdlr", new byte[25]),
            Box("ilst", Box("©too", Box("data", new byte[] { 0, 0, 0, 1 }, new byte[4], Encoding.UTF8.GetBytes("Lavf"))), Box("©cmt", data)))));
        using var dir = new TempDir();
        var path = dir.File("a.mp4");
        File.WriteAllBytes(path, Box("ftyp", Encoding.ASCII.GetBytes("isom")).Concat(Box("mdat", new byte[1000])).Concat(moov).ToArray());
        Assert.Equal(text, Mp4Tags.ReadComment(path));
        File.WriteAllBytes(path, Box("ftyp", Encoding.ASCII.GetBytes("isom")).Concat(Box("moov", Box("mvhd", new byte[100]))).ToArray());
        Assert.Null(Mp4Tags.ReadComment(path));
    }
}

public class MusicalKeyTests
{
    [Theory]
    [InlineData("Am", -2, "Gm (orig. Am)")]
    [InlineData("Am", 0, "Am")]
    [InlineData("C", 1, "Db (orig. C)")]
    [InlineData("C", 6, "F# (orig. C)")]
    [InlineData("Em", 2, "F#m (orig. Em)")]
    [InlineData("Dm", -4, "Bbm (orig. Dm)")]
    [InlineData("Bb minor", 12, "Bbm")]
    [InlineData("Gb major", 0, "F#")]
    [InlineData("c#m", 1, "Dm (orig. C#m)")]
    [InlineData("E♭", -1, "D (orig. Eb)")]
    [InlineData(null, 3, "—")]
    [InlineData("not a key", 0, "—")]
    public void Describe(string? key, int semitones, string expected) => Assert.Equal(expected, MusicalKey.Describe(key, semitones));

    [Fact]
    public void Transpose_WrapsRoundTheOctave()
    {
        Assert.Equal("B", MusicalKey.Parse("C")!.Transpose(-1).Name);
        Assert.Equal("C#m", MusicalKey.Parse("Bm")!.Transpose(2).Name);
        Assert.Equal("Ab", MusicalKey.Parse("A")!.Transpose(-13).Name);
    }
}

/// <summary>Needs ffmpeg to make the MP3s; passes trivially without it.</summary>
[Collection("Tools")]
public class Mp3SilenceTests
{
    internal static bool Ffmpeg(params string[] args)
    {
        var psi = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in new[] { "-v", "error", "-y" }.Concat(args)) psi.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(psi)!;
            p.WaitForExit(60000);
            return p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static byte[]? Mp3(string source, params string[] filter)
    {
        using var dir = new TempDir();
        var path = dir.File("t.mp3");
        var args = new[] { "-f", "lavfi", "-i", source }.Concat(filter).Concat(new[] { "-c:a", "libmp3lame", "-b:a", "128k", path }).ToArray();
        return Ffmpeg(args) ? File.ReadAllBytes(path) : null;
    }

    [Fact]
    public void ToneThenSilence()
    {
        if (Mp3("sine=frequency=440:duration=10:sample_rate=44100", "-af", "apad=pad_dur=6") is not { } mp3) return;
        var (duration, silence) = Mp3Silence.Measure(mp3);
        Assert.InRange(duration.TotalSeconds, 15.8, 16.3);
        Assert.InRange(silence.TotalSeconds, 5.5, 6.3);
    }

    [Fact]
    public void ToneToTheEnd_AndQuietMusic_AreNotSilence()
    {
        if (Mp3("sine=frequency=440:duration=8:sample_rate=48000") is not { } loud) return;
        Assert.InRange(Mp3Silence.Measure(loud).TrailingSilence.TotalSeconds, 0, 0.1);
        var quiet = Mp3("sine=frequency=440:duration=6:sample_rate=44100", "-af", "volume=-40dB")!;
        Assert.InRange(Mp3Silence.Measure(quiet).TrailingSilence.TotalSeconds, 0, 0.1);
    }

    private static string MakeSong(TempDir dir, int lyricsSeconds, string mp3Args)
    {
        File.WriteAllBytes(dir.File("song.cdg"), new byte[24 * 300 * lyricsSeconds]); // no error-correction data
        return Ffmpeg(("-f lavfi -i " + mp3Args + " -c:a libmp3lame -b:a 128k").Split(' ').Append(dir.File("song.mp3")).ToArray())
            ? dir.File("song.cdg") : "";
    }

    [Fact]
    public void HealthCheck_SilenceAfterTheLyrics_IsRepairable_TimeMismatchedSilenceTrimmed()
    {
        using var dir = new TempDir();
        // 10 s of lyrics; the MP3 is 10 s of music + 6 s of silence.
        var cdg = MakeSong(dir, 10, "sine=frequency=440:duration=10:sample_rate=44100 -af apad=pad_dur=6");
        if (cdg == "") return;
        var health = SongHealthChecker.Check(cdg);
        Assert.Equal(SongHealthStatus.Repairable, health.Status);
        Assert.Contains(health.Details, d => d.Contains("all of it silence"));
        var summary = SongHealthGroups.Classify(health);
        Assert.Equal(HealthGroup.ErrorRepaired, summary.Group);
        Assert.Equal("time mismatched, silence trimmed", summary.Reason);
        Assert.False(summary.BlocksPlaying);
    }

    [Fact]
    public void HealthCheck_MusicAfterTheLyrics_IsStillCdgShorter()
    {
        using var dir = new TempDir();
        var cdg = MakeSong(dir, 10, "sine=frequency=440:duration=16:sample_rate=44100");
        if (cdg == "") return;
        Assert.Equal(SongHealthGroups.CdgShorterReason, SongHealthGroups.Check(cdg).Reason);
        Assert.Contains("the MP3 is 6 s longer than the graphics. Cannot detect if this was intentional", SongHealthChecker.Check(cdg).Summary);
    }

    [Fact]
    public void Repair_LeavesTwoSecondsOfSilence_KeepingABackup()
    {
        using var dir = new TempDir();
        var cdg = MakeSong(dir, 10, "sine=frequency=440:duration=10:sample_rate=44100 -af apad=pad_dur=6");
        if (cdg == "") return;
        var before = File.ReadAllBytes(dir.File("song.mp3"));

        SongHealthChecker.Repair(cdg);

        var after = File.ReadAllBytes(dir.File("song.mp3"));
        Assert.Equal(before, File.ReadAllBytes(dir.File("song.mp3.bak")));
        var (duration, silence) = Mp3Silence.Measure(after);
        Assert.InRange(duration.TotalSeconds, 11.8, 12.3);   // the lyrics + 2 s
        Assert.InRange(silence.TotalSeconds, 1.6, 2.3);
        Assert.Equal(HealthGroup.PlayableNotVerified, SongHealthGroups.Check(cdg).Group); // now only "no error-correction data"
    }

    [Fact]
    public void Repair_TrimsTheMp3InsideAZip()
    {
        using var dir = new TempDir();
        var cdg = MakeSong(dir, 10, "sine=frequency=440:duration=10:sample_rate=44100 -af apad=pad_dur=6");
        if (cdg == "") return;
        var zipPath = dir.File("song.zip");
        using (var zip = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create))
        {
            zip.CreateEntryFromFile(dir.File("song.mp3"), "Artist - Title.mp3");
            zip.CreateEntryFromFile(cdg, "Artist - Title.cdg");
        }
        Assert.Equal(SongHealthStatus.Repairable, SongHealthChecker.Check(zipPath).Status);

        SongHealthChecker.Repair(zipPath);

        Assert.True(File.Exists(zipPath + ".bak"));
        using var repaired = System.IO.Compression.ZipFile.OpenRead(zipPath);
        using var stream = repaired.GetEntry("Artist - Title.mp3")!.Open();
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        Assert.InRange(Mp3Silence.Measure(copy.ToArray()).Duration.TotalSeconds, 11.8, 12.3);
    }

    [Fact]
    public void HealthCheck_AFadeOutPastTheLyrics_ThenSilence_IsStillSilenceTrimmed()
    {
        using var dir = new TempDir();
        // 10 s of lyrics; the music runs 2.5 s longer (a fade-out), then 6 s of silence.
        var cdg = MakeSong(dir, 10, "sine=frequency=440:duration=12.5:sample_rate=44100 -af apad=pad_dur=6");
        if (cdg == "") return;
        var health = SongHealthChecker.Check(cdg);
        Assert.Equal(SongHealthStatus.Repairable, health.Status);
        Assert.Contains(health.Details, d => d.Contains("fade-out"));
        var end = Mp3Silence.TrimPoint(File.ReadAllBytes(dir.File("song.mp3")), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(2));
        Assert.InRange(end!.Value.TotalSeconds, 14.3, 14.8);  // the music + 2 s: the fade-out isn't cut

        SongHealthChecker.Repair(cdg);                          // 4.5 s past the lyrics now: no longer a mismatch
        var after = SongHealthChecker.Check(cdg);
        Assert.Equal(SongHealthStatus.CannotVerify, after.Status);
        Assert.Contains(after.Details, d => d.Contains("already trimmed"));
    }

    [Fact]
    public void MusicLongPastTheLyrics_ThenSilence_KeepsTheMusic_AndTrimsOnlyTheSilence()
    {
        using var dir = new TempDir();
        var cdg = MakeSong(dir, 10, "sine=frequency=440:duration=20:sample_rate=44100 -af apad=pad_dur=8");
        if (cdg == "") return;
        var health = SongHealthChecker.Check(cdg);
        Assert.Equal(SongHealthGroups.CdgShorterReason, SongHealthGroups.Classify(health).Reason);
        Assert.Contains(health.Details, d => d.Contains("converting trims it to 2 s"));
        var end = Mp3Silence.TrimPoint(File.ReadAllBytes(dir.File("song.mp3")), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(2));
        Assert.InRange(end!.Value.TotalSeconds, 21.8, 22.3);
    }

    [Fact]
    public void SilentFramesPaddedWithFillerBits_AreStillSilence()
    {
        // Some encoders fill silent frames at a constant bitrate: part2_3_length says 3056 bits, but there
        // are no big values. Patch a LAME file's silent frames to look like that.
        if (Mp3("sine=frequency=440:duration=4:sample_rate=44100", "-af", "apad=pad_dur=6") is not { } mp3) return;
        var before = Mp3Silence.Measure(mp3).TrailingSilence;
        var patched = (byte[])mp3.Clone();
        for (var pos = 0; pos + 8 < patched.Length; pos++)
        {
            if (patched[pos] != 0xFF || (patched[pos + 1] & 0xE6) != 0xE2) continue; // MPEG-1 Layer III sync
            var side = pos + 4 + ((patched[pos + 1] & 1) == 0 ? 2 : 0);
            if (ReadBits(patched, side, 20 + 12, 9) == 0 && ReadBits(patched, side, 20, 12) <= 40)
                WriteBits(patched, side, 20, 12, 3056); // granule 0, channel 0 (stereo: after 9 + 3 + 8 bits)
        }
        Assert.InRange(before.TotalSeconds, 5.5, 6.3);
        Assert.InRange(Mp3Silence.Measure(patched).TrailingSilence.TotalSeconds, before.TotalSeconds - 0.1, before.TotalSeconds + 0.1);
    }

    private static int ReadBits(byte[] d, int start, int bit, int count)
    {
        var v = 0;
        for (var i = 0; i < count; i++, bit++) v = v << 1 | (d[start + (bit >> 3)] >> (7 - (bit & 7))) & 1;
        return v;
    }

    private static void WriteBits(byte[] d, int start, int bit, int count, int value)
    {
        for (var i = count - 1; i >= 0; i--, bit++)
        {
            var mask = 1 << (7 - (bit & 7));
            d[start + (bit >> 3)] = (byte)(((value >> i) & 1) != 0 ? d[start + (bit >> 3)] | mask : d[start + (bit >> 3)] & ~mask);
        }
    }

    [Fact]
    public void TrimAfter_CutsOnAFrameBoundary_WithoutReencoding()
    {
        if (Mp3("sine=frequency=440:duration=10:sample_rate=44100", "-af", "apad=pad_dur=6") is not { } mp3) return;
        var trimmed = Mp3Silence.TrimAfter(mp3, TimeSpan.FromSeconds(11));
        Assert.True(trimmed.AsSpan(0, trimmed.Length - 200).SequenceEqual(mp3.AsSpan(0, trimmed.Length - 200))); // same bytes, just fewer
        Assert.InRange(Mp3Silence.Measure(trimmed).Duration.TotalSeconds, 10.95, 11.1);
    }
}
