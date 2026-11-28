using System.Text.RegularExpressions;

namespace KaraokeToMp4.Metadata;

/// <summary>
/// A song's key ("Am", "F#", "Bb minor"...) and how it reads after a key change: the new key is
/// spelled the way musicians expect - flats for flat keys (Bb, Eb, Ab...), sharps for sharp keys
/// (F#, C#...), and minor keys named by their usual spelling (F#m rather than Gbm, Bbm rather than A#m).
/// </summary>
public sealed partial record MusicalKey(int Tonic, bool Minor)
{
    // The usual name of each key (index = semitones above C).
    private static readonly string[] MajorNames = ["C", "Db", "D", "Eb", "E", "F", "F#", "G", "Ab", "A", "Bb", "B"];
    private static readonly string[] MinorNames = ["Cm", "C#m", "Dm", "Ebm", "Em", "Fm", "F#m", "Gm", "G#m", "Am", "Bbm", "Bm"];

    private static readonly Dictionary<string, int> Letters = new(StringComparer.OrdinalIgnoreCase)
    {
        ["C"] = 0, ["D"] = 2, ["E"] = 4, ["F"] = 5, ["G"] = 7, ["A"] = 9, ["B"] = 11
    };

    /// <summary>
    /// Reads a key: a letter, an optional sharp or flat (#, b, ♯, ♭), and "m" / "min" / "minor" for
    /// minor (or "maj" / "major"). Null if it isn't one.
    /// </summary>
    public static MusicalKey? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        var m = KeyPattern().Match(text.Trim());
        if (!m.Success)
        {
            return null;
        }
        var tonic = Letters[m.Groups["letter"].Value];
        tonic += m.Groups["accidental"].Value switch
        {
            "#" or "♯" => 1,
            "b" or "♭" => -1,
            _ => 0
        };
        var mode = m.Groups["mode"].Value;
        var minor = mode.Equals("m", StringComparison.Ordinal) || mode.StartsWith("min", StringComparison.OrdinalIgnoreCase);
        return new MusicalKey(((tonic % 12) + 12) % 12, minor);
    }

    /// <summary>The key <paramref name="semitones"/> up (or down, if negative).</summary>
    public MusicalKey Transpose(int semitones) => this with { Tonic = (((Tonic + semitones) % 12) + 12) % 12 };

    public string Name => Minor ? MinorNames[Tonic] : MajorNames[Tonic];

    public override string ToString() => Name;

    /// <summary>
    /// The status line's key: "Gm (orig. Am)" after a key change, "Am" without one, "—" when the key
    /// isn't known.
    /// </summary>
    public static string Describe(string? originalKey, int semitones)
    {
        if (Parse(originalKey) is not { } key)
        {
            return "—";
        }
        // (Whole octaves land on the same key: no key change to show.)
        return semitones % 12 == 0 ? key.Name : $"{key.Transpose(semitones).Name} (orig. {key.Name})";
    }

    [GeneratedRegex(@"^(?<letter>[A-Ga-g])(?<accidental>[#b♯♭]?)\s*(?<mode>m(?:in(?:or)?)?|maj(?:or)?|M)?$")]
    private static partial Regex KeyPattern();
}
