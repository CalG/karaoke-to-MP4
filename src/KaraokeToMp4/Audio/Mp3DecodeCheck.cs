using System.Diagnostics;

namespace KaraokeToMp4.Audio;

/// <summary>What decoding an MP3 all the way through found.</summary>
/// <param name="Decoded">How much audio came out.</param>
/// <param name="DecoderErrors">Frames the decoder reported as damaged (it drops or garbles them).</param>
/// <param name="Peak">The loudest sample (1.0 = full scale; normal music stays below about 1.3).</param>
/// <param name="Bursts">Where loud noise bursts are: samples far over full scale, or a sudden loud burst out of near-silence.</param>
public sealed record Mp3DecodeReport(TimeSpan Decoded, int DecoderErrors, double Peak, IReadOnlyList<TimeSpan> Bursts)
{
    /// <summary>A description of what's wrong, or null when the decoded audio is safe to play.</summary>
    public string? Problem =>
        Bursts.Count > 0
            ? $"loud noise burst{(Bursts.Count == 1 ? "" : "s")} at {Times(Bursts)} (could damage speakers)" :
        DecoderErrors > 0
            ? $"{DecoderErrors} damaged frame{(DecoderErrors == 1 ? "" : "s")} the decoder can't play: the music skips or crackles there"
            : null;

    private static string Times(IReadOnlyList<TimeSpan> times) =>
        string.Join(", ", times.Take(5).Select(t => t.ToString(@"m\:ss"))) + (times.Count > 5 ? $" and {times.Count - 5} more" : "");
}

/// <summary>
/// Decodes an MP3 with ffmpeg to find damage the frame structure can't show: bit errors inside the sound
/// data make the decoder drop frames (the music skips) or play garbage, sometimes far louder than the
/// music, and a silent frame (encoded at full gain, as there's nothing to scale) can turn into a
/// full-volume burst from a single flipped bit.
/// </summary>
public static class Mp3DecodeCheck
{
    /// <summary>Over this (2x full scale, +6 dB) is never music: normal MP3s peak below about 1.3.</summary>
    public const double MaxPeak = 2.0;

    /// <summary>A burst at least this loud (-20 dBFS)...</summary>
    private const float BurstLevel = 0.1f;

    /// <summary>...and this many times (26 dB) louder than the 100 ms before it and the quiet that follows it.</summary>
    private const float BurstRatio = 20f;

    private const int Block = 576;       // samples per channel (13 ms at 44.1 kHz)
    private const int Window = 8;        // blocks (about 100 ms)
    private const int Fine = 64;         // samples per fine block (1.5 ms), for a burst's shape
    private const int PerBlock = Block / Fine;

    /// <summary>
    /// A real hit (drum, count-in sticks) jumps up in a single 1.5 ms step; a damaged frame fades in and out
    /// through the decoder's overlap window, never rising more than about 17 dB per step.
    /// </summary>
    private const double SharpAttackDb = 20;

    /// <summary>A damaged frame is short: under about 45 ms above -20 dB from its peak (a hit rings longer).</summary>
    private const int MaxBurstFine = 30;

    /// <summary>
    /// Decodes <paramref name="frames"/> (the audio only: no tags or other data, see
    /// <see cref="Mp3Report.AudioStart"/>) with ffmpeg. Null when ffmpeg can't be run.
    /// </summary>
    public static Mp3DecodeReport? Run(byte[] frames, int sampleRate, string ffmpegPath, CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo(ffmpegPath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in new[] { "-nostdin", "-hide_banner", "-v", "error", "-f", "mp3", "-i", "pipe:0", "-f", "f32le", "-ac", "2", "pipe:1" })
            psi.ArgumentList.Add(a);

        Process process;
        try
        {
            process = Process.Start(psi)!;
            BackgroundPriority.Lower(process); // a background check: playback and recording go first
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return null;
        }

        using (process)
        using (cancellationToken.Register(() => { try { process.Kill(); } catch (InvalidOperationException) { } }))
        {
            var errors = process.StandardError.ReadToEndAsync();
            var writer = Task.Run(() =>
            {
                try
                {
                    process.StandardInput.BaseStream.Write(frames);
                    process.StandardInput.Close();
                }
                catch (IOException)
                {
                    // ffmpeg gave up early: what it did decode is still measured.
                }
            });

            var peaks = new List<float>();
            var fine = new List<float>();
            var buffer = new byte[Block * 2 * sizeof(float)];
            var output = process.StandardOutput.BaseStream;
            long samples = 0;
            while (true)
            {
                var read = ReadBlock(output, buffer);
                if (read == 0) break;
                var floats = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(buffer.AsSpan(0, read - read % 4));
                float peak = 0, finePeak = 0;
                for (var i = 0; i < floats.Length; i++)
                {
                    var a = float.IsNaN(floats[i]) ? float.MaxValue : Math.Abs(floats[i]);
                    peak = Math.Max(peak, a);
                    finePeak = Math.Max(finePeak, a);
                    if ((i + 1) % (Fine * 2) == 0 || i == floats.Length - 1)
                    {
                        fine.Add(finePeak);
                        finePeak = 0;
                    }
                }
                peaks.Add(peak);
                samples += floats.Length / 2;
            }
            process.WaitForExit();
            writer.Wait(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            var errorCount = errors.Result.Split('\n').Count(l => !string.IsNullOrWhiteSpace(l));
            var rate = sampleRate > 0 ? sampleRate : 44100;
            return new Mp3DecodeReport(TimeSpan.FromSeconds((double)samples / rate), errorCount,
                peaks.Count == 0 ? 0 : peaks.Max(), FindBursts(peaks, fine, rate));
        }
    }

    /// <summary>
    /// Blocks (of <see cref="Block"/> samples) that are over <see cref="MaxPeak"/>, or a burst that jumps out of
    /// near-silence and falls back within about 100 ms: music that starts after silence keeps playing.
    /// </summary>
    public static IReadOnlyList<TimeSpan> FindBursts(IReadOnlyList<float> peaks, IReadOnlyList<float> fine, int sampleRate)
    {
        var found = new List<TimeSpan>();
        var lastAt = -1000;
        for (var i = 0; i < peaks.Count; i++)
        {
            var p = peaks[i];
            var burst = p > MaxPeak;
            if (!burst && p >= BurstLevel && i >= Window)
            {
                var quiet = p / BurstRatio;
                var before = Max(peaks, i - Window, i);
                if (before < quiet)
                {
                    // Quiet again within about 100 ms (a burst up to that long), for a whole window.
                    for (var k = 1; k <= Window && !burst; k++)
                        burst = i + k + Window <= peaks.Count && Max(peaks, i + k, i + k + Window) < quiet;
                    burst = burst && ShapedLikeDamage(fine, i);
                }
            }
            if (burst && i - lastAt > Window * 4)
            {
                found.Add(TimeSpan.FromSeconds((double)i * Block / sampleRate));
                lastAt = i;
            }
        }
        return found;
    }

    /// <summary>
    /// Whether the sound starting in block <paramref name="block"/> has a damaged frame's shape (a smooth,
    /// short rise and fall) rather than a real hit's (an instant attack, then ringing).
    /// </summary>
    private static bool ShapedLikeDamage(IReadOnlyList<float> fine, int block)
    {
        var from = Math.Max(1, (block - 1) * PerBlock);
        var to = Math.Min(fine.Count, (block + Window + 1) * PerBlock);
        if (to <= from) return true;
        var top = from;
        for (var j = from; j < to; j++) if (fine[j] > fine[top]) top = j;

        static double Db(float v) => 20 * Math.Log10(Math.Max(v, 1e-5f));
        // Steps within 40 dB of the peak only: anything rising out of digital silence starts with a big step.
        var near = fine[top] / 100;
        for (var j = Math.Max(1, top - 2 * PerBlock); j <= top; j++)
            if (fine[j - 1] >= near && Db(fine[j]) - Db(fine[j - 1]) > SharpAttackDb) return false; // an instant attack: a real hit

        var floor = fine[top] / 10; // -20 dB from the peak
        int start = top, end = top;
        while (start > 0 && fine[start - 1] >= floor) start--;
        while (end + 1 < fine.Count && fine[end + 1] >= floor) end++;
        return end - start + 1 <= MaxBurstFine;
    }

    private static float Max(IReadOnlyList<float> values, int from, int to)
    {
        float max = 0;
        for (var i = Math.Max(0, from); i < Math.Min(to, values.Count); i++) max = Math.Max(max, values[i]);
        return max;
    }

    private static int ReadBlock(Stream stream, byte[] buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = stream.Read(buffer, total, buffer.Length - total);
            if (n == 0) break;
            total += n;
        }
        return total;
    }
}
