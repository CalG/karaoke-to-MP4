using System.Text;

namespace KaraokeToMp4.Metadata;

/// <summary>
/// Reads an MP4's comment tag (moov / udta / meta / ilst / ©cmt, where ffmpeg writes
/// <c>-metadata comment=...</c>). Only the small "moov" box is read, wherever it is in the file.
/// </summary>
public static class Mp4Tags
{
    /// <summary>The MP4's comment, or null if it has none (or isn't a readable MP4).</summary>
    public static string? ReadComment(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            if (FindTopLevel(file, "moov") is not { } moov || moov.Length > 64 * 1024 * 1024)
            {
                return null;
            }
            var data = new byte[moov.Length];
            file.Position = moov.Start;
            file.ReadExactly(data);
            return CommentIn(data);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException)
        {
            return null;
        }
    }

    /// <summary>The comment in a "moov" box's contents (after its header).</summary>
    public static string? CommentIn(ReadOnlySpan<byte> moov)
    {
        if (Child(moov, "udta") is not { } udta || Child(moov[udta], "meta") is not { } meta)
        {
            return null;
        }
        var metaBody = moov[udta][meta];
        if (metaBody.Length < 4)
        {
            return null;
        }
        // "meta" is a full box (4 bytes of version and flags) - in MP4; QuickTime writes it without.
        var ilstParent = Child(metaBody[4..], "ilst") is not null ? metaBody[4..] : metaBody;
        if (Child(ilstParent, "ilst") is not { } ilst || Child(ilstParent[ilst], "©cmt") is not { } cmt)
        {
            return null;
        }
        var item = ilstParent[ilst][cmt];
        if (Child(item, "data") is not { } dataBox)
        {
            return null;
        }
        var value = item[dataBox];
        return value.Length < 8 ? null : Encoding.UTF8.GetString(value[8..]); // type (4) + locale (4)
    }

    /// <summary>Finds a top-level box; returns where its contents start and how long they are.</summary>
    private static (long Start, long Length)? FindTopLevel(Stream file, string type)
    {
        var header = new byte[16];
        long pos = 0;
        while (pos + 8 <= file.Length)
        {
            file.Position = pos;
            file.ReadExactly(header, 0, 8);
            long size = (uint)(header[0] << 24 | header[1] << 16 | header[2] << 8 | header[3]);
            var name = Encoding.Latin1.GetString(header, 4, 4);
            var headerSize = 8;
            if (size == 1)
            {
                file.ReadExactly(header, 8, 8);
                size = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8, 8));
                headerSize = 16;
            }
            else if (size == 0)
            {
                size = file.Length - pos;
            }
            if (size < headerSize)
            {
                return null;
            }
            if (name == type)
            {
                return (pos + headerSize, size - headerSize);
            }
            pos += size;
        }
        return null;
    }

    /// <summary>The contents of the first child box of <paramref name="type"/> in <paramref name="parent"/>.</summary>
    private static Range? Child(ReadOnlySpan<byte> parent, string type)
    {
        var pos = 0;
        while (pos + 8 <= parent.Length)
        {
            var size = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(parent[pos..]);
            var name = Encoding.Latin1.GetString(parent.Slice(pos + 4, 4));
            if (size < 8 || pos + size > parent.Length)
            {
                return null;
            }
            if (name == type)
            {
                return new Range(pos + 8, pos + size);
            }
            pos += size;
        }
        return null;
    }
}
