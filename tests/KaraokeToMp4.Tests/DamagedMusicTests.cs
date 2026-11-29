using KaraokeToMp4.Audio;
using KaraokeToMp4.Cdg;
using KaraokeToMp4.Health;

namespace KaraokeToMp4.Tests;

/// <summary>
/// Damaged music must not be played: missing music (the rest runs early against the lyrics), frames the
/// decoder can't play, and loud noise bursts that could damage speakers.
/// </summary>
public class DamagedMusicTests
{
    [Fact]
    public void ABreakInTheMiddle_IsMissingMusic_HoweverSmall()
    {
        var good = Mp3InspectorTests.Frames(400);
        var r = Mp3Inspector.Inspect(good[..(417 * 200)].Concat(new byte[1000]).Concat(good[(417 * 200 + 1000)..]).ToArray());
        Assert.Equal(1, r.Breaks);
        Assert.Contains("music missing", r.Problem);
        Assert.InRange(r.FirstBreakAt!.Value.TotalSeconds, 5.1, 5.3);
    }

    [Fact]
    public void JunkBeforeTheFirstFrame_IsNotABreak()
    {
        var r = Mp3Inspector.Inspect(new byte[3000].Concat(Mp3InspectorTests.Frames(200)).ToArray());
        Assert.Equal(0, r.Breaks);
        Assert.Null(r.Problem);
        Assert.Equal(3000, r.AudioStart);
        Assert.Equal(3000 + 417 * 200, r.AudioEnd);
    }

    // Peaks per 576-sample block, and per 64-sample fine block (9 per block).
    private static (List<float> Blocks, List<float> Fine) Signal(Func<int, float> fine, int blocks = 200)
    {
        var f = Enumerable.Range(0, blocks * 9).Select(fine).ToList();
        var b = Enumerable.Range(0, blocks).Select(i => f.Skip(i * 9).Take(9).Max()).ToList();
        return (b, f);
    }

    [Fact]
    public void ASmoothShortBurstInSilence_IsDamage()
    {
        // A damaged frame: fades in and out over about 25 ms, no step over ~15 dB.
        var (b, f) = Signal(j => j is >= 900 and < 918 ? (float)Math.Sin(Math.PI * (j - 900 + 0.5) / 18) : 0f);
        Assert.Single(Mp3DecodeCheck.FindBursts(b, f, 44100));
    }

    [Fact]
    public void ADrumHitOrCountInStick_IsNot()
    {
        // An instant attack (with the encoder's faint pre-echo just before it), then ringing: real.
        var (b, f) = Signal(j => j >= 900 ? (float)Math.Exp(-(j - 900) / 4.0) : j >= 896 ? 0.03f : 0f);
        Assert.Empty(Mp3DecodeCheck.FindBursts(b, f, 44100));
    }

    [Fact]
    public void MusicStartingAfterSilence_IsNot()
    {
        var (b, f) = Signal(j => j >= 900 ? 0.5f * (float)Math.Min(1, (j - 900) / 18.0) : 0f);
        Assert.Empty(Mp3DecodeCheck.FindBursts(b, f, 44100));
    }

    [Fact]
    public void AnythingFarOverFullScale_IsDamage()
    {
        var (b, f) = Signal(j => j == 500 ? 3f : 0.5f);
        Assert.Single(Mp3DecodeCheck.FindBursts(b, f, 44100));
    }
}

/// <summary>Real MP3s damaged on purpose, decoded with ffmpeg; passes trivially without it.</summary>
[Collection("Tools")]
public class DamagedMusicDecodeTests
{
    private static byte[]? Song(TempDir dir, int seconds = 12)
    {
        var path = dir.File("music.mp3");
        return Mp3SilenceTests.Ffmpeg("-f", "lavfi", "-i", $"sine=frequency=440:duration={seconds - 4}:sample_rate=44100",
            "-af", "apad=pad_dur=4", "-ac", "2", "-c:a", "libmp3lame", "-b:a", "128k", path) ? File.ReadAllBytes(path) : null;
    }

    private static string Pair(TempDir dir, byte[] mp3, bool verified)
    {
        var cdg = TestFiles.SimpleCdg(12);
        if (verified)
            for (int i = 0; i < cdg.Length; i += 24) CdgParity.ComputeParity(cdg.AsSpan(i, 24));
        File.WriteAllBytes(dir.File("song.mp3"), mp3);
        File.WriteAllBytes(dir.File("song.cdg"), cdg);
        return dir.File("song.cdg");
    }

    [Fact]
    public void UndamagedMusic_Plays()
    {
        using var dir = new TempDir();
        if (Song(dir) is not { } mp3) return;
        var health = SongHealthChecker.Check(Pair(dir, mp3, verified: true));
        Assert.Equal(SongHealthStatus.NoIssues, health.Status);
        Assert.Contains(health.Details, d => d.StartsWith("MP3 decoded"));
    }

    [Fact]
    public void MissingMusic_BlocksEvenAVerifiedSong()
    {
        using var dir = new TempDir();
        if (Song(dir) is not { } mp3) return;
        var mid = mp3.Length / 3;
        var damaged = mp3[..mid].Concat(new byte[5000]).Concat(mp3[(mid + 5000)..]).ToArray();
        var summary = SongHealthGroups.Check(Pair(dir, damaged, verified: true));
        Assert.Equal(HealthGroup.ErrorMusicDamaged, summary.Group);
        Assert.Equal("MP3 damaged: music missing", summary.Reason);
        Assert.True(summary.BlocksPlaying);
    }

    [Fact]
    public void ANoiseBurstInTheSilence_Blocks()
    {
        using var dir = new TempDir();
        if (Song(dir) is not { } mp3) return;
        // Turn one silent frame near the end into garbage the decoder plays at full gain: set big_values
        // and the data length in its side information, so the filler bytes are read as sound.
        var frames = Mp3InspectorTests_FramePositions(mp3);
        var pos = frames[^30];
        var side = pos + 4;
        for (int i = 0; i < 17; i++) mp3[side + i] = 0;
        // granule 0, channel 0: part2_3_length = 3000 bits, big_values = 288, global_gain = 210, table 15
        SetBits(mp3, side, 20, 12, 3000); SetBits(mp3, side, 32, 9, 288); SetBits(mp3, side, 41, 8, 210);
        SetBits(mp3, side, 54, 5, 15); SetBits(mp3, side, 59, 5, 15); SetBits(mp3, side, 64, 5, 15);
        var rnd = new Random(7);
        for (int i = pos + 36; i < pos + 400; i++) mp3[i] = (byte)(rnd.Next(256) & 0x7F);
        var summary = SongHealthGroups.Check(Pair(dir, mp3, verified: false));
        Assert.Equal(HealthGroup.ErrorMusicDamaged, summary.Group);
        Assert.StartsWith("MP3 damaged", summary.Reason);
    }

    private static List<int> Mp3InspectorTests_FramePositions(byte[] d)
    {
        var list = new List<int>();
        for (int p = 0; p + 4 < d.Length; p++)
        {
            if (d[p] != 0xFF || (d[p + 1] & 0xE6) != 0xE2) continue;
            var bitrate = new[] { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0 }[d[p + 2] >> 4];
            if (bitrate == 0) continue;
            var length = 144 * bitrate * 1000 / 44100 + ((d[p + 2] >> 1) & 1);
            if (p + length + 1 < d.Length && d[p + length] == 0xFF) { list.Add(p); p += length - 1; }
        }
        return list;
    }

    private static void SetBits(byte[] d, int start, int bit, int count, int value)
    {
        for (var i = count - 1; i >= 0; i--, bit++)
        {
            var mask = 1 << (7 - (bit & 7));
            d[start + (bit >> 3)] = (byte)(((value >> i) & 1) != 0 ? d[start + (bit >> 3)] | mask : d[start + (bit >> 3)] & ~mask);
        }
    }
}

public class BackgroundPriorityTests
{
    [Fact]
    public void LoweringAThread_IsUndoneAfterwards_AndOffDoesNothing()
    {
        var before = Thread.CurrentThread.Priority;
        using (BackgroundPriority.Thread(lower: false))
            Assert.Equal(before, Thread.CurrentThread.Priority);
        using (BackgroundPriority.Thread(lower: true))
        {
            // Lowered where the platform allows it (Linux may not): never raised.
            Assert.True(Thread.CurrentThread.Priority <= ThreadPriority.BelowNormal || Thread.CurrentThread.Priority == before);
        }
        Assert.Equal(before, Thread.CurrentThread.Priority);
    }

    [Fact]
    public void LoweringAProcess_NeverThrows_EvenOnceItExited()
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("dotnet", "--version")
            { RedirectStandardOutput = true, UseShellExecute = false })!;
        BackgroundPriority.Lower(p);
        p.WaitForExit();
        BackgroundPriority.Lower(p); // exited: quietly ignored
    }
}
