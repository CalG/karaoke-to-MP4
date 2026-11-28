
namespace KaraokeToMp4.Health;

/// <summary>
/// A song's health in a few words, for a song list or player: which group it falls into (playable
/// and verified, playable with a caution, an error that still plays, or one that can't be played).
/// </summary>
public enum HealthGroup
{
    /// <summary>Checked and fine.</summary>
    PlayableVerified,

    /// <summary>Plays; can't be fully verified (no error-correction data, CDG and MP3 lengths differ...).</summary>
    PlayableNotVerified,

    /// <summary>Plays, but there are no lyrics (music only).</summary>
    PlayableNoLyrics,

    /// <summary>Damaged graphics that are repaired as the song plays or converts.</summary>
    ErrorRepaired,

    /// <summary>No error-correction data, and the graphics show problems: plays, may show glitches.</summary>
    ErrorCannotVerify,

    /// <summary>Graphics damaged beyond repair: plays, the picture has gaps or glitches.</summary>
    ErrorCannotRepair,

    /// <summary>No music (lyrics only). Can't be played.</summary>
    ErrorNoMusic,

    /// <summary>The music is damaged or unreadable (MP3, KAR, MIDI, archive). Can't be played.</summary>
    ErrorMusicDamaged
}

/// <summary>A song's health in a few words: its group and one short reason.</summary>
public sealed record HealthSummary(HealthGroup Group, string Reason)
{
    /// <summary>The graphics' length ("3:01"), when the check measured it.</summary>
    public string? CdgLength { get; init; }

    /// <summary>The MP3's length ("3:13"), when the check measured it (only for songs it had to look into).</summary>
    public string? Mp3Length { get; init; }

    /// <summary>"CDG 3:01, MP3 3:13" (what was measured), or "".</summary>
    public string Lengths => string.Join(", ", new[] { CdgLength is { } c ? $"CDG {c}" : null, Mp3Length is { } m ? $"MP3 {m}" : null }.OfType<string>());

    /// <summary>A player's caution line: "Caution: Playable · not verified: ... (CDG 3:01, MP3 3:13)".</summary>
    public string Caution => $"Caution: {Text}" + (Lengths.Length > 0 ? $" ({Lengths})" : "");

    /// <summary>
    /// What a conversion writes into the MP4's comment tag (see <see cref="ConversionOptions.WriteHealthTag"/>),
    /// so the result travels with the file.
    /// </summary>
    public const string TagPrefix = "KaraokeToMp4: ";

    /// <summary>The prefix Karaoke Recorder used before the tag moved into this library (still read).</summary>
    public const string LegacyTagPrefix = "KaraokeRecorder: ";

    /// <summary>"KaraokeToMp4: Playable · not verified: CDG shorter than the MP3 (CDG 3:01, MP3 3:13)".</summary>
    public string ToTag() => TagPrefix + Text + (Lengths.Length > 0 ? $" ({Lengths})" : "");

    /// <summary>Reads <see cref="ToTag"/>'s text back (also the legacy prefix); null if it isn't one.</summary>
    public static HealthSummary? FromTag(string? tag)
    {
        var prefix = tag is null ? null
            : tag.StartsWith(TagPrefix, StringComparison.Ordinal) ? TagPrefix
            : tag.StartsWith(LegacyTagPrefix, StringComparison.Ordinal) ? LegacyTagPrefix
            : null;
        if (prefix is null)
        {
            return null;
        }
        var rest = tag![prefix.Length..].Trim();
        string? cdg = null, mp3 = null;
        if (System.Text.RegularExpressions.Regex.Match(rest, @"\s\((CDG (?<cdg>[\d:]+))?(, )?(MP3 (?<mp3>[\d:]+))?\)$") is { Success: true } m
            && (m.Groups["cdg"].Success || m.Groups["mp3"].Success))
        {
            cdg = m.Groups["cdg"].Success ? m.Groups["cdg"].Value : null;
            mp3 = m.Groups["mp3"].Success ? m.Groups["mp3"].Value : null;
            rest = rest[..m.Index];
        }
        foreach (var group in Enum.GetValues<HealthGroup>())
        {
            var title = new HealthSummary(group, "").Title;
            if (rest == title)
            {
                return new HealthSummary(group, "") { CdgLength = cdg, Mp3Length = mp3 };
            }
            if (rest.StartsWith(title + ": ", StringComparison.Ordinal))
            {
                return new HealthSummary(group, rest[(title.Length + 2)..]) { CdgLength = cdg, Mp3Length = mp3 };
            }
        }
        return null;
    }

    /// <summary>Only missing or damaged music stops a song from playing; graphics problems don't.</summary>
    public bool BlocksPlaying => Group is HealthGroup.ErrorNoMusic or HealthGroup.ErrorMusicDamaged;

    public bool IsWarning => Group is not HealthGroup.PlayableVerified;

    public string Title => Group switch
    {
        HealthGroup.PlayableVerified => "Playable · verified",
        HealthGroup.PlayableNotVerified => "Playable · not verified",
        HealthGroup.PlayableNoLyrics => "Playable · missing lyrics",
        HealthGroup.ErrorRepaired => "Error · repaired",
        HealthGroup.ErrorCannotVerify => "Error · can't verify",
        HealthGroup.ErrorCannotRepair => "Error · can't repair",
        HealthGroup.ErrorNoMusic => "Error · missing music",
        _ => "Error · music damaged"
    };

    /// <summary>"Playable · not verified: no error-correction data".</summary>
    public string Text => Reason.Length > 0 ? $"{Title}: {Reason}" : Title;
}

/// <summary>
/// Sorts <see cref="SongHealthChecker"/>'s results into <see cref="HealthGroup"/>s with one short reason
/// (the full detail - every damaged frame - stays in the <see cref="SongHealth"/>).
/// </summary>
public static class SongHealthGroups
{
    /// <summary>The reason given when only the lengths disagree and the .cdg ends first.</summary>
    public const string CdgShorterReason = "CDG shorter than the MP3";

    /// <summary>Checks <paramref name="path"/> (<see cref="SongHealthChecker.Check"/>) and sorts the result.</summary>
    public static HealthSummary Check(string path) => Classify(SongHealthChecker.Check(path));

    public static HealthSummary Classify(SongHealth health)
    {
        var summary = ClassifyGroup(health);
        // Lengths from the check's details: "12,345 packets (3:01); ..." and "MP3: 7,000 frames, 3:13.4".
        string? cdg = null, mp3 = null;
        foreach (var line in health.Details)
        {
            if (cdg is null && System.Text.RegularExpressions.Regex.Match(line, @"packets \((\d+:\d\d)\)") is { Success: true } c)
            {
                cdg = c.Groups[1].Value;
            }
            if (mp3 is null && System.Text.RegularExpressions.Regex.Match(line, @"^MP3: [\d,]+ frames, (\d+:\d\d)") is { Success: true } m)
            {
                mp3 = m.Groups[1].Value;
            }
        }
        return summary with { CdgLength = cdg, Mp3Length = mp3 };
    }

    private static HealthSummary ClassifyGroup(SongHealth health)
    {
        var s = health.Summary;
        switch (health.Status)
        {
            case SongHealthStatus.NoIssues:
                return new(HealthGroup.PlayableVerified, "");
            case SongHealthStatus.OnlyMusic:
                return new(HealthGroup.PlayableNoLyrics, "");
            case SongHealthStatus.OnlyLyrics:
                return new(HealthGroup.ErrorNoMusic, "");
            case SongHealthStatus.CannotVerify:
                return new(HealthGroup.PlayableNotVerified,
                    s.Contains("partial error-correction", StringComparison.OrdinalIgnoreCase) ? "only partial error-correction data"
                    : "no error-correction data" + (s.Contains("bit errors", StringComparison.OrdinalIgnoreCase) ? ", signs of bit errors" : ""));
            case SongHealthStatus.Repairable:
                return new(HealthGroup.ErrorRepaired, RepairedReason(s));
        }

        // Can't repair: the music's fault (blocks playing) or only the graphics' (plays).
        if (MusicDamaged(health))
        {
            return new(HealthGroup.ErrorMusicDamaged, MusicReason(health));
        }
        var noParity = s.StartsWith("No error-correction", StringComparison.OrdinalIgnoreCase)
                       || s.StartsWith("Only partial error-correction", StringComparison.OrdinalIgnoreCase);
        if ((s.Contains("longer than the graphics", StringComparison.OrdinalIgnoreCase)
             || s.Contains("graphics are", StringComparison.OrdinalIgnoreCase) && s.Contains("shorter than the MP3", StringComparison.OrdinalIgnoreCase)) // older wording
            && !s.Contains("invalid graphics", StringComparison.OrdinalIgnoreCase) && !s.Contains("off-screen", StringComparison.OrdinalIgnoreCase))
        {
            // Only the lengths disagree (the .cdg ends early): the song plays, the lyrics may stop early.
            return new(HealthGroup.PlayableNotVerified, CdgShorterReason);
        }
        if (noParity)
        {
            return new(HealthGroup.ErrorCannotVerify, GraphicsProblems(s));
        }
        return new(HealthGroup.ErrorCannotRepair,
            Number(s, "graphics packets") is { } n ? $"{n} graphics packets too damaged" : FirstClause(s));
    }

    /// <summary>The music itself is missing, damaged or unreadable.</summary>
    private static bool MusicDamaged(SongHealth health)
    {
        var s = health.Summary;
        if (health.Kind is "KAR" or "MIDI" || health.Kind.StartsWith("MID", StringComparison.OrdinalIgnoreCase))
        {
            return true; // KAR / MIDI "can't repair" is the music file itself
        }
        return s.Contains("MP3:", StringComparison.Ordinal)
               || s.Contains("shorter than the graphics", StringComparison.OrdinalIgnoreCase)
               || s.Contains("audio is damaged", StringComparison.OrdinalIgnoreCase)
               || s.StartsWith("Can't open the archive", StringComparison.OrdinalIgnoreCase)
               || s.Contains("password-protected", StringComparison.OrdinalIgnoreCase)
               || s.Contains("contains no karaoke files", StringComparison.OrdinalIgnoreCase)
               || s.StartsWith("Could not read the file", StringComparison.OrdinalIgnoreCase)
               || s.StartsWith("Not a karaoke file", StringComparison.OrdinalIgnoreCase)
               || s.Contains("(0 bytes)", StringComparison.OrdinalIgnoreCase)
               || s.StartsWith("Not a valid MIDI", StringComparison.OrdinalIgnoreCase);
    }

    private static string MusicReason(SongHealth health)
    {
        var s = health.Summary;
        if (s.Contains("shorter than the graphics", StringComparison.OrdinalIgnoreCase))
        {
            return "MP3 cut off (shorter than the lyrics)";
        }
        if (s.Contains("noise burst", StringComparison.OrdinalIgnoreCase))
        {
            return "MP3 damaged: loud noise bursts";
        }
        if (s.Contains("music missing", StringComparison.OrdinalIgnoreCase))
        {
            return "MP3 damaged: music missing";
        }
        if (s.Contains("decoder can't play", StringComparison.OrdinalIgnoreCase))
        {
            return "MP3 damaged: music skips";
        }
        if (s.Contains("MP3:", StringComparison.Ordinal) || s.Contains("audio is damaged", StringComparison.OrdinalIgnoreCase))
        {
            return "MP3 damaged";
        }
        if (s.StartsWith("The file is cut off", StringComparison.OrdinalIgnoreCase))
        {
            return "file cut off (the song stops early)";
        }
        if (s.Contains("(0 bytes)", StringComparison.OrdinalIgnoreCase))
        {
            return "empty file";
        }
        if (s.Contains("password", StringComparison.OrdinalIgnoreCase))
        {
            return "archive is password-protected";
        }
        if (s.StartsWith("Can't open the archive", StringComparison.OrdinalIgnoreCase))
        {
            return "archive can't be opened";
        }
        return FirstClause(s);
    }

    private static string RepairedReason(string s)
    {
        if (s.Contains(SongHealthChecker.SilenceTrimmed, StringComparison.OrdinalIgnoreCase))
        {
            var frames = Number(s, "damaged packet") is { } p ? $"{p} bad CDG frames; " : "";
            return frames + SongHealthChecker.SilenceTrimmed;
        }
        if (s.StartsWith("Malformed data", StringComparison.OrdinalIgnoreCase))
        {
            return "malformed MIDI data, cleaned up";
        }
        if (Number(s, "damaged packet") is { } n)
        {
            return $"{n} bad CDG frames";
        }
        if (Number(s, "damaged instruction") is { } i)
        {
            return $"{i} bad CDG instructions";
        }
        return s.Contains("mid-packet", StringComparison.OrdinalIgnoreCase) ? "CDG ends mid-frame" : FirstClause(s);
    }

    private static string GraphicsProblems(string s)
    {
        var problems = new List<string>();
        if (Number(s, "invalid graphics instruction") is { } a)
        {
            problems.Add($"{a} invalid CDG instructions");
        }
        if (Number(s, "graphics tile") is { } b)
        {
            problems.Add($"{b} CDG tiles off-screen");
        }
        if (s.Contains("can't be repaired", StringComparison.OrdinalIgnoreCase))
        {
            problems.Add("damaged CDG instructions");
        }
        return problems.Count > 0 ? string.Join(", ", problems) : FirstClause(s);
    }

    /// <summary>The number written just before <paramref name="words"/> ("1,234 damaged packets" -> "1,234").</summary>
    private static string? Number(string s, string words)
    {
        var at = s.IndexOf(words, StringComparison.OrdinalIgnoreCase);
        if (at <= 0)
        {
            return null;
        }
        var end = at - 1;
        while (end >= 0 && s[end] == ' ')
        {
            end--;
        }
        var start = end;
        while (start >= 0 && (char.IsDigit(s[start]) || s[start] is ',' or '.'))
        {
            start--;
        }
        return start < end ? s[(start + 1)..(end + 1)] : null;
    }

    private static string FirstClause(string s)
    {
        var cut = s.IndexOfAny(['.', ';', ':']);
        var first = (cut > 0 ? s[..cut] : s).Trim();
        return first.Length > 70 ? first[..67] + "..." : first;
    }
}
