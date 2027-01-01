using MetadataExtractor;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace CameraOrganizer.Core;

// Only the original capture time is accepted. Never fall back to file timestamps.
public static class ExifDate
{
    public static bool Supported(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".tif" or ".tiff" or ".png" or ".heic" or ".heif" or ".dng";

    public static DateTime? ReadForFile(Stream s, string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is not (".heic" or ".heif" or ".dng")) return Read(s);
        try
        {
            s.Position = 0;
            var directories = MetadataExtractor.ImageMetadataReader.ReadMetadata(s);
            foreach (var directory in directories.OfType<MetadataExtractor.Formats.Exif.ExifSubIfdDirectory>())
            {
                var value = directory.GetString(MetadataExtractor.Formats.Exif.ExifDirectoryBase.TagDateTimeOriginal);
                if (DateTime.TryParseExact(value, "yyyy:MM:dd HH:mm:ss",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                    return parsed;
            }
        }
        catch (Exception ex) when (ex is IOException or MetadataExtractor.ImageProcessingException
            or ArgumentException or OverflowException or MetadataExtractor.MetadataException) { }
        return null;
    }

    public static DateTime? Read(Stream s)
    {
        try
        {
            s.Position = 0;
            Span<byte> signature = stackalloc byte[8];
            int count = s.ReadAtLeast(signature, 8, false);
            if (count < 2) return null;
            if (signature[0] == 0xff && signature[1] == 0xd8) return Jpeg(s);
            if (signature[0] == 0x49 && signature[1] == 0x49 ||
                signature[0] == 0x4d && signature[1] == 0x4d)
                return Tiff(s, 0, s.Length);
            if (count >= 8 && signature.SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}))
                return Png(s);
            return null;
        }
        catch (EndOfStreamException) { return null; }
        catch (InvalidDataException) { return null; }
        catch (OverflowException) { return null; }
    }

    private static DateTime? Jpeg(Stream s)
    {
        s.Position = 2;
        Span<byte> length = stackalloc byte[2];
        Span<byte> id = stackalloc byte[6];
        while (s.Position < s.Length)
        {
            if (s.ReadByte() != 0xff) return null;
            int marker;
            do { marker = s.ReadByte(); } while (marker == 0xff);
            if (marker is -1 or 0 or 0xda or 0xd9) return null;
            if (marker == 1 || marker is >= 0xd0 and <= 0xd7) continue;
            s.ReadExactly(length);
            int size = BinaryPrimitives.ReadUInt16BigEndian(length);
            if (size < 2 || size - 2 > s.Length - s.Position) return null;
            long next = s.Position + size - 2;
            if (marker == 0xe1 && size >= 8)
            {
                s.ReadExactly(id);
                if (id.SequenceEqual("Exif\0\0"u8))
                {
                    var result = Tiff(s, s.Position, next - s.Position);
                    if (result.HasValue) return result;
                }
            }
            s.Position = next;
        }
        return null;
    }

    private static DateTime? Png(Stream s)
    {
        s.Position = 8;
        Span<byte> header = stackalloc byte[8];
        while (s.Position + 12 <= s.Length)
        {
            s.ReadExactly(header);
            uint size = BinaryPrimitives.ReadUInt32BigEndian(header);
            if ((long)size + 4 > s.Length - s.Position) return null;
            if (header[4..].SequenceEqual("eXIf"u8))
                return Tiff(s, s.Position, size);
            if (header[4..].SequenceEqual("IEND"u8)) return null;
            s.Position += (long)size + 4;
        }
        return null;
    }

    private static DateTime? Tiff(Stream s, long start, long size)
    {
        // All offsets are relative to the TIFF header and bounded by its container.
        byte[] Get(long offset, int length)
        {
            if (offset < 0 || length < 0 || offset > size || length > size - offset)
                throw new InvalidDataException();
            s.Position = checked(start + offset);
            var bytes = new byte[length];
            s.ReadExactly(bytes);
            return bytes;
        }
        var header = Get(0, 8);
        bool little = header[0] == 'I' && header[1] == 'I';
        if (!little && !(header[0] == 'M' && header[1] == 'M')) return null;
        ushort U16(ReadOnlySpan<byte> a) => little ?
            BinaryPrimitives.ReadUInt16LittleEndian(a) : BinaryPrimitives.ReadUInt16BigEndian(a);
        uint U32(ReadOnlySpan<byte> a) => little ?
            BinaryPrimitives.ReadUInt32LittleEndian(a) : BinaryPrimitives.ReadUInt32BigEndian(a);
        if (U16(header.AsSpan(2)) != 42) return null; // classic TIFF only
        (uint pointer, DateTime? date) ReadIfd(uint offset)
        {
            if (offset == 0) return (0, null);
            int count = U16(Get(offset, 2));
            if (count > 4096) throw new InvalidDataException();
            var entries = Get((long)offset + 2, count * 12);
            uint pointer = 0;
            DateTime? date = null;
            for (int i = 0; i < count; i++)
            {
                var entry = entries.AsSpan(i * 12, 12);
                ushort tag = U16(entry);
                ushort type = U16(entry[2..]);
                uint n = U32(entry[4..]);
                uint value = U32(entry[8..]);
                if (tag == 0x8769 && type == 4 && n == 1) pointer = value;
                if (tag == 0x9003 && type == 2 && n >= 19 && n <= 128)
                {
                    string raw = Encoding.ASCII.GetString(Get(value, (int)n)).TrimEnd('\0', ' ');
                    if (DateTime.TryParseExact(raw, "yyyy:MM:dd HH:mm:ss",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                        date = parsed;
                }
            }
            return (pointer, date);
        }
        var root = ReadIfd(U32(header.AsSpan(4)));
        return root.pointer == 0 ? root.date : ReadIfd(root.pointer).date ?? root.date;
    }
}
