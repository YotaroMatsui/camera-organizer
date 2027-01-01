using CameraOrganizer.Core;
using System.Buffers.Binary;
using System.Text;

int passed = 0, failed = 0;
void Test(string name, Action body)
{
    try { body(); Console.WriteLine("PASS " + name); passed++; }
    catch (Exception e) { Console.Error.WriteLine("FAIL " + name + ": " + e); failed++; }
}
void Require(bool condition, string message = "assertion failed")
{
    if (!condition) throw new Exception(message);
}
byte[] Tiff(string date, bool bigEndian = false, ushort tag = 0x9003)
{
    // IFD0 points to the Exif IFD; capture time is stored at TIFF offset 44.
    byte[] data = new byte[44 + Encoding.ASCII.GetByteCount(date) + 1];
    void U16(int pos, ushort n)
    {
        if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(pos), n);
        else BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(pos), n);
    }
    void U32(int pos, uint n)
    {
        if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(pos), n);
        else BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos), n);
    }
    data[0] = data[1] = bigEndian ? (byte)'M' : (byte)'I';
    U16(2, 42); U32(4, 8);
    U16(8, 1); U16(10, 0x8769); U16(12, 4); U32(14, 1); U32(18, 26);
    U16(26, 1); U16(28, tag); U16(30, 2);
    U32(32, (uint)(date.Length + 1)); U32(36, 44);
    Encoding.ASCII.GetBytes(date).CopyTo(data, 44);
    return data;
}
byte[] Jpeg(string date, bool bigEndian = false, ushort tag = 0x9003)
{
    byte[] tiff = Tiff(date, bigEndian, tag);
    using var s = new MemoryStream();
    s.Write(new byte[]{255,216,255,225});
    Span<byte> length = stackalloc byte[2];
    BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)(2 + 6 + tiff.Length));
    s.Write(length); s.Write("Exif\0\0"u8); s.Write(tiff); s.Write(new byte[]{255,217});
    return s.ToArray();
}
DateTime? Read(byte[] bytes) { using var s = new MemoryStream(bytes); return ExifDate.Read(s); }
void WithRoot(Action<string> test)
{
    string root = Path.Combine(Path.GetTempPath(), "CameraOrganizerTest-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try { test(root); }
    finally { Directory.Delete(root, recursive: true); }
}
void Put(string path, string date = "2025:03:15 12:34:56")
{
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllBytes(path, Jpeg(date));
}
Summary Run(string root, bool preview = false, StringWriter? log = null) =>
    Organizer.Run(root, preview, log ?? new StringWriter(), TimeSpan.Zero);

Test("JPEG little-endian", () => Require(Read(Jpeg("2025:03:15 12:34:56")) == new DateTime(2025,3,15,12,34,56)));
Test("JPEG big-endian", () => Require(Read(Jpeg("2024:02:29 00:00:00", true)) == new DateTime(2024,2,29)));
Test("TIFF", () => Require(Read(Tiff("2027:01:01 00:00:00")) == new DateTime(2027,1,1)));
Test("PNG eXIf", () => {
    byte[] tiff = Tiff("2025:03:15 12:34:56");
    using var s = new MemoryStream();
    s.Write(new byte[]{137,80,78,71,13,10,26,10});
    Span<byte> n = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(n, (uint)tiff.Length);
    s.Write(n); s.Write("eXIf"u8); s.Write(tiff); s.Write(new byte[4]);
    Require(Read(s.ToArray()) == new DateTime(2025,3,15,12,34,56));
});
Test("Missing / invalid / truncated EXIF", () => {
    Require(Read(new byte[]{255,216,255,217}) == null);
    Require(Read(Jpeg("2025:02:30 12:34:56")) == null);
    Require(Read(Jpeg("2025:03:15 12:34:56", tag: 0x0132)) == null);
    Require(Read(Jpeg("2025:03:15 12:34:56")[..25]) == null);
    byte[] bad = Tiff("2025:03:15 12:34:56");
    BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(36), uint.MaxValue);
    Require(Read(bad) == null);
});
Test("Preview no modifications; move and repeat", () => WithRoot(root => {
    string a = Path.Combine(root, "old", "a.JPG");
    string dest = Path.Combine(root, "2025年", "03月", "a.JPG");
    Put(a); byte[] original = File.ReadAllBytes(a);
    using var log = new StringWriter();
    Require(Run(root, true, log).Planned == 1 && File.Exists(a) && !Directory.Exists(Path.Combine(root,"2025年")));
    Require(log.ToString().Contains("plan") && log.ToString().Contains("a.JPG"));
    Require(Run(root, false, log).Moved == 1 && !File.Exists(a) && File.ReadAllBytes(dest).SequenceEqual(original));
    Require(log.ToString().Contains("move-intent") && log.ToString().Contains("moved"));
    Require(Run(root).Already == 1 && Run(root).Moved == 0);
}));
Test("Collision preserves all originals and reserves distinct preview destinations", () => WithRoot(root => {
    string existing = Path.Combine(root,"2025年","03月","a.jpg");
    Put(existing); var before = File.ReadAllBytes(existing);
    Put(Path.Combine(root,"one","a.jpg"), "2025:03:15 01:00:00");
    Put(Path.Combine(root,"two","a.jpg"), "2025:03:16 02:00:00");
    using var log = new StringWriter();
    var plan = Run(root, true, log);
    Require(plan.Planned == 2 && plan.Renamed == 2 && log.ToString().Contains("a_1.jpg") && log.ToString().Contains("a_2.jpg"));
    var result = Run(root);
    Require(result.Moved == 2 && result.Renamed == 2);
    Require(File.ReadAllBytes(existing).SequenceEqual(before));
    Require(File.Exists(Path.Combine(root,"2025年","03月","a_1.jpg")) && File.Exists(Path.Combine(root,"2025年","03月","a_2.jpg")));
    Require(Directory.GetFiles(root,"*.jpg",SearchOption.AllDirectories).Length == 3);
}));
Test("Unknown date and unsupported files remain", () => WithRoot(root => {
    string unknown = Path.Combine(root,"unknown.jpg");
    string movie = Path.Combine(root,"movie.mp4");
    File.WriteAllBytes(unknown, new byte[]{255,216,255,217}); File.WriteAllText(movie,"example");
    var result = Run(root);
    Require(result.Unknown == 1 && result.Unsupported == 1 && result.Moved == 0 && File.Exists(unknown) && File.Exists(movie));
}));
Test("Recent files deferred", () => WithRoot(root => {
    string photo = Path.Combine(root,"recent.jpg"); Put(photo);
    var result = Organizer.Run(root,false,new StringWriter(),TimeSpan.FromMinutes(1));
    Require(result.Busy == 1 && File.Exists(photo));
}));
Test("Wrong-month directory is corrected", () => WithRoot(root => {
    Put(Path.Combine(root,"2024年","01月","a.jpg"));
    Require(Run(root).Moved == 1 && File.Exists(Path.Combine(root,"2025年","03月","a.jpg")));
}));
Test("Target path blocked by file", () => WithRoot(root => {
    Put(Path.Combine(root,"a.jpg")); File.WriteAllText(Path.Combine(root,"2025年"),"deny");
    Require(Run(root).Errors == 1 && File.Exists(Path.Combine(root,"a.jpg")));
}));
if (OperatingSystem.IsWindows())
{
    Test("Open writer prevents moving", () => WithRoot(root => {
        string photo = Path.Combine(root,"locked.jpg"); Put(photo);
        using var handle = new FileStream(photo, FileMode.Open, FileAccess.Write, FileShare.Read);
        var result = Run(root); Require(result.Busy == 1 && File.Exists(photo));
    }));
}
else Console.WriteLine("SKIP Windows file-sharing test (requires Windows).");
if (!OperatingSystem.IsWindows())
{
    Test("Symlink destination is rejected", () => WithRoot(root => {
        string other = Path.Combine(root,"other"); Directory.CreateDirectory(other);
        Directory.CreateSymbolicLink(Path.Combine(root,"2025年"),other);
        string photo = Path.Combine(root,"a.jpg"); Put(photo);
        Require(Run(root).Errors == 1 && File.Exists(photo) && Directory.GetFiles(other).Length == 0);
    }));
}
Console.WriteLine($"Passed: {passed}, failed: {failed}");
return failed == 0 ? 0 : 1;
