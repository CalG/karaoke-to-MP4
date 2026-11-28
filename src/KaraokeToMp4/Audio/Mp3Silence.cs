namespace KaraokeToMp4.Audio;

/// <summary>
/// Measures how much of the end of an MP3 is silence, without decoding it: each Layer III frame's side
/// information says how much sound data each granule carries, and an encoder writes silence as
/// granules with no "big values" (some, at a constant bitrate, still pad them with filler bits). Quiet
/// music still carries big values, so it isn't mistaken for silence.
/// </summary>
public static class Mp3Silence
{
    // Bitrates (kbit/s) by index: MPEG-1 Layer III, and MPEG-2 / 2.5 Layer III.
    private static readonly int[] BitratesV1 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0];
    private static readonly int[] BitratesV2 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, 0];
    private static readonly int[] RatesV1 = [44100, 48000, 32000, 0];

    /// <summary>A granule with no more sound data than this is silent.</summary>
    private const int EmptyBits = 40;

    /// <summary>The MP3's length and how much of its end is silent.</summary>
    public static (TimeSpan Duration, TimeSpan TrailingSilence) Measure(ReadOnlySpan<byte> mp3)
    {
        double seconds = 0, quietRun = 0;
        foreach (var (_, frameSeconds, silent) in Frames(mp3))
        {
            seconds += frameSeconds;
            quietRun = silent ? quietRun + frameSeconds : 0;
        }
        return (TimeSpan.FromSeconds(seconds), TimeSpan.FromSeconds(quietRun));
    }

    /// <summary>
    /// Where to end an MP3 whose end is silence, so that at most <paramref name="kept"/> of silence plays
    /// after both the graphics (<paramref name="graphics"/> long) and the music have ended. Music is never
    /// cut. Null when there's nothing worth trimming (less than half a second to gain).
    /// </summary>
    public static TimeSpan? TrimPoint(ReadOnlySpan<byte> mp3, TimeSpan graphics, TimeSpan kept)
    {
        var (duration, silence) = Measure(mp3);
        if (duration <= graphics || silence <= TimeSpan.Zero)
        {
            return null;
        }
        var silenceStart = duration - silence;
        var end = (silenceStart > graphics ? silenceStart : graphics) + kept;
        return end < duration - TimeSpan.FromSeconds(0.5) ? end : null;
    }

    /// <summary>How much sound (not silence) the MP3 plays after the graphics end (zero when none).</summary>
    public static TimeSpan SoundAfter(ReadOnlySpan<byte> mp3, TimeSpan graphics)
    {
        var (duration, silence) = Measure(mp3);
        var after = duration - silence - graphics;
        return after > TimeSpan.Zero ? after : TimeSpan.Zero;
    }

    /// <summary>
    /// The MP3 cut at <paramref name="end"/>, on a frame boundary and without re-encoding (the audio is
    /// untouched): its leading ID3v2 tag and the frames that start before <paramref name="end"/>, then
    /// any ID3v1 tag from the original end.
    /// </summary>
    public static byte[] TrimAfter(ReadOnlySpan<byte> mp3, TimeSpan end)
    {
        double seconds = 0;
        var cut = mp3.Length;
        foreach (var (pos, frameSeconds, _) in Frames(mp3))
        {
            if (seconds >= end.TotalSeconds)
            {
                cut = pos;
                break;
            }
            seconds += frameSeconds;
        }
        var id3v1 = mp3.Length >= 128 && mp3[^128] == 'T' && mp3[^127] == 'A' && mp3[^126] == 'G' ? mp3[^128..] : default;
        if (cut >= mp3.Length - id3v1.Length)
        {
            return mp3.ToArray();
        }
        var result = new byte[cut + id3v1.Length];
        mp3[..cut].CopyTo(result);
        id3v1.CopyTo(result.AsSpan(cut));
        return result;
    }

    /// <summary>Every Layer III frame: where it starts, how long it plays, and whether it's silent.</summary>
    private static List<(int Position, double Seconds, bool Silent)> Frames(ReadOnlySpan<byte> mp3)
    {
        var frames = new List<(int, double, bool)>();
        var pos = SkipId3v2(mp3);
        while (pos + 4 <= mp3.Length)
        {
            if (Frame(mp3, pos) is not { } frame)
            {
                pos++; // not a frame here (junk, tags): look further
                continue;
            }
            frames.Add((pos, (double)frame.Samples / frame.Rate, IsSilent(mp3, pos, frame)));
            pos += frame.Length;
        }
        return frames;
    }

    private readonly record struct FrameInfo(int Length, int Samples, int Rate, bool Mpeg1, bool Mono, bool Crc);

    private static FrameInfo? Frame(ReadOnlySpan<byte> d, int pos)
    {
        if (d[pos] != 0xFF || (d[pos + 1] & 0xE0) != 0xE0)
        {
            return null;
        }
        var version = (d[pos + 1] >> 3) & 3; // 3 = MPEG-1, 2 = MPEG-2, 0 = MPEG-2.5
        var layer = (d[pos + 1] >> 1) & 3;   // 1 = Layer III
        if (version == 1 || layer != 1)
        {
            return null;
        }
        var bitrateIndex = d[pos + 2] >> 4;
        var rateIndex = (d[pos + 2] >> 2) & 3;
        if (bitrateIndex is 0 or 15 || rateIndex == 3)
        {
            return null;
        }
        var mpeg1 = version == 3;
        var rate = RatesV1[rateIndex] / (mpeg1 ? 1 : version == 2 ? 2 : 4);
        var bitrate = (mpeg1 ? BitratesV1 : BitratesV2)[bitrateIndex] * 1000;
        var padding = (d[pos + 2] >> 1) & 1;
        var samples = mpeg1 ? 1152 : 576;
        var length = samples / 8 * bitrate / rate + padding;
        if (length < 21 || pos + length > d.Length)
        {
            return null;
        }
        // The next frame should start right after this one (or the file end): guards against false syncs.
        if (pos + length + 1 < d.Length && (d[pos + length] != 0xFF || (d[pos + length + 1] & 0xE0) != 0xE0)
            && pos + length + 128 < d.Length && !(d[pos + length] == 'T' && d[pos + length + 1] == 'A'))
        {
            return null;
        }
        var mono = (d[pos + 3] >> 6) == 3;
        var crc = (d[pos + 1] & 1) == 0;
        return new FrameInfo(length, samples, rate, mpeg1, mono, crc);
    }

    /// <summary>Silent when no granule / channel carries sound data (big values) in the side information.</summary>
    private static bool IsSilent(ReadOnlySpan<byte> d, int pos, FrameInfo f)
    {
        var bits = new BitReader(d[(pos + 4 + (f.Crc ? 2 : 0))..]);
        var channels = f.Mono ? 1 : 2;
        if (f.Mpeg1)
        {
            bits.Skip(9 + (f.Mono ? 5 : 3) + 4 * channels); // main_data_begin, private bits, scfsi
        }
        else
        {
            bits.Skip(8 + (f.Mono ? 1 : 2));
        }
        var granules = f.Mpeg1 ? 2 : 1;
        for (var g = 0; g < granules; g++)
        {
            for (var c = 0; c < channels; c++)
            {
                var part23 = bits.Read(12);
                var bigValues = bits.Read(9);
                bits.Skip(8); // global_gain
                if (part23 > EmptyBits && bigValues > 0)
                {
                    return false; // this granule carries sound
                }
                bits.Skip((f.Mpeg1 ? 4 : 9) + 1 + 22 + (f.Mpeg1 ? 3 : 2)); // the rest of this granule / channel
            }
        }
        return true;
    }

    private static int SkipId3v2(ReadOnlySpan<byte> d)
    {
        if (d.Length >= 10 && d[0] == 'I' && d[1] == 'D' && d[2] == '3')
        {
            var size = (d[6] & 0x7F) << 21 | (d[7] & 0x7F) << 14 | (d[8] & 0x7F) << 7 | (d[9] & 0x7F);
            return Math.Min(d.Length, 10 + size + ((d[5] & 0x10) != 0 ? 10 : 0));
        }
        return 0;
    }

    private ref struct BitReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _bit;

        public int Read(int count)
        {
            var value = 0;
            for (var i = 0; i < count; i++, _bit++)
            {
                var b = _bit >> 3;
                value = (value << 1) | (b < _data.Length ? (_data[b] >> (7 - (_bit & 7))) & 1 : 0);
            }
            return value;
        }

        public void Skip(int count) => _bit += count;
    }
}
