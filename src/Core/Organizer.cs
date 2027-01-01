using System.Globalization;
using System.Text.Json;

namespace CameraOrganizer.Core;

public sealed class Summary
{
    public int Moved { get; internal set; }
    public int Planned { get; internal set; }
    public int Already { get; internal set; }
    public int Unknown { get; internal set; }
    public int Busy { get; internal set; }
    public int Unsupported { get; internal set; }
    public int Errors { get; internal set; }
    public int Reparse { get; internal set; }
    public int Renamed { get; internal set; }
}

public static class Organizer
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    public static string ValidateRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException("Cameraの絶対パスが必要です。");
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        if (PathComparer.Equals(root, Path.GetPathRoot(root)))
            throw new ArgumentException("ドライブ全体を対象にできません。");
        if (OperatingSystem.IsWindows() && root.StartsWith(@"\\") )
            throw new ArgumentException("ネットワーク共有は対象外です。");
        CheckDirectoryChain(root);
        return root;
    }

    internal static void CheckDirectoryChain(string path)
    {
        for (DirectoryInfo? dir = new(path); dir != null; dir = dir.Parent)
        {
            var attr = File.GetAttributes(dir.FullName);
            if ((attr & FileAttributes.ReparsePoint) != 0)
                throw new IOException("リンク・ジャンクション等を含むため対象外: " + dir.FullName);
            if ((attr & FileAttributes.Directory) == 0)
                throw new IOException("フォルダーではありません: " + dir.FullName);
        }
    }

    private static bool IsReparse(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static void Write(TextWriter log, string action, string source, string? destination = null, string? detail = null)
    {
        log.WriteLine(JsonSerializer.Serialize(new {
            time = DateTimeOffset.Now, action, source, destination, detail
        }, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        log.Flush(); // a failed log prevents the next move
    }

    public static Summary Run(string path, bool dryRun, TextWriter log,
        TimeSpan? minimumAge = null, Func<DateTime>? utcNow = null)
    {
        string root = ValidateRoot(path);
        TimeSpan age = minimumAge ?? TimeSpan.FromSeconds(60);
        var now = utcNow ?? (() => DateTime.UtcNow);
        var summary = new Summary();
        var files = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        Write(log, dryRun ? "preview-start" : "start", root);
        // Snapshot before moving so that moved files are never re-enumerated.
        while (pending.TryPop(out var directory))
        {
            try
            {
                CheckDirectoryChain(directory);
                foreach (string entry in Directory.GetFileSystemEntries(directory).OrderBy(x => x, PathComparer))
                {
                    try
                    {
                        var attr = File.GetAttributes(entry);
                        if ((attr & FileAttributes.ReparsePoint) != 0)
                        {
                            summary.Reparse++;
                            Write(log, "skip-link", entry);
                        }
                        else if ((attr & FileAttributes.Directory) != 0) pending.Push(entry);
                        else if (ExifDate.Supported(entry)) files.Add(entry);
                        else summary.Unsupported++;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        summary.Errors++;
                        Write(log, "scan-error", entry, detail: e.Message);
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                summary.Errors++;
                Write(log, "scan-error", directory, detail: e.Message);
            }
        }
        var reserved = new HashSet<string>(PathComparer);
        foreach (string source in files.OrderBy(x => x, PathComparer))
        {
            try
            {
                CheckDirectoryChain(Path.GetDirectoryName(source)!);
                if (IsReparse(source))
                {
                    summary.Reparse++; Write(log, "skip-link", source); continue;
                }
                var info = new FileInfo(source);
                if (now() - info.LastWriteTimeUtc < age || now() - info.CreationTimeUtc < age)
                {
                    summary.Busy++; Write(log, "skip-recent", source); continue;
                }
                FileStream stream;
                try
                {
                    // Deny concurrent reads/writes; allow rename while holding the handle.
                    stream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Delete);
                }
                catch (IOException e)
                {
                    summary.Busy++; Write(log, "skip-locked", source, detail: e.Message); continue;
                }
                using (stream)
                {
                    if (IsReparse(source))
                    {
                        summary.Reparse++; Write(log, "skip-link", source); continue;
                    }
                    long length = stream.Length;
                    DateTime? date = ExifDate.ReadForFile(stream, source);
                    info.Refresh();
                    if (stream.Length != length || info.Length != length ||
                        now() - info.LastWriteTimeUtc < age || now() - info.CreationTimeUtc < age)
                    {
                        summary.Busy++; Write(log, "skip-changing", source); continue;
                    }
                    if (date is null)
                    {
                        summary.Unknown++; Write(log, "skip-no-original-date", source); continue;
                    }
                    string year = Path.Combine(root, date.Value.ToString("yyyy'年'", CultureInfo.InvariantCulture));
                    string month = Path.Combine(year, date.Value.ToString("MM'月'", CultureInfo.InvariantCulture));
                    if (PathComparer.Equals(Path.GetDirectoryName(source), month))
                    {
                        summary.Already++; continue;
                    }
                    // Existing directory components must be real directories, even for preview.
                    CheckTarget(root, year, month);
                    string target = Path.Combine(month, Path.GetFileName(source));
                    int suffix = 0;
                    while (Exists(target) || reserved.Contains(target))
                    {
                        suffix++;
                        target = Path.Combine(month, Path.GetFileNameWithoutExtension(source)
                            + "_" + suffix.ToString(CultureInfo.InvariantCulture) + Path.GetExtension(source));
                    }
                    reserved.Add(target);
                    if (dryRun)
                    {
                        Write(log, "plan", source, target);
                        summary.Planned++;
                    }
                    else
                    {
                        Write(log, "move-intent", source, target);
                        Directory.CreateDirectory(month);
                        CheckDirectoryChain(month);
                        // File.Move's no-overwrite overload must fail if a destination appeared.
                        File.Move(source, target, overwrite: false);
                        summary.Moved++;
                        Write(log, "moved", source, target);
                    }
                    if (suffix != 0) summary.Renamed++;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                summary.Errors++;
                // If the logger itself has failed, let this throw and halt the run.
                Write(log, "error", source, detail: e.Message);
            }
        }
        Write(log, "finish", root, detail: JsonSerializer.Serialize(summary));
        return summary;
    }

    internal static void CheckTarget(string root, string year, string month)
    {
        CheckDirectoryChain(root);
        foreach (string dir in new[] { year, month })
        {
            // GetAttributes also detects broken reparse points that Exists can miss.
            FileAttributes attr;
            try { attr = File.GetAttributes(dir); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            if ((attr & FileAttributes.ReparsePoint) != 0 || (attr & FileAttributes.Directory) == 0)
                throw new IOException("移動先が通常のフォルダーではありません: " + dir);
        }
    }
}
