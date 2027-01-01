using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CameraOrganizer.Core;

// The device adapter exposes read operations only. A fake device can be used for tests.
public sealed record RemotePhoto(string Name, string DisplayPath, string? PersistentId,
    long Length, DateTime? Modified, Action<Stream> CopyTo);
public sealed class ImportSummary
{
    public int Imported { get; internal set; }
    public int FastSkipped { get; internal set; }
    public int Duplicate { get; internal set; }
    public int UnknownDate { get; internal set; }
    public int Errors { get; internal set; }
    public int Unsupported { get; internal set; }
    public bool Cancelled { get; internal set; }
}
public static class UsbImporter
{
    static UsbImporter() => SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
    public static bool Supported(string name) => ExifDate.Supported(name) ||
        Path.GetExtension(name).ToLowerInvariant() is ".mov" or ".mp4" or ".m4v" or ".3gp"
            or ".gif" or ".webp" or ".bmp" or ".avif" or ".cr2" or ".cr3" or ".nef" or ".arw" or ".raf";

    private static bool Link(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string Hash(Stream stream) => Convert.ToHexString(SHA256.HashData(stream));

    private static void Log(TextWriter log, string action, string source, string? destination = null, string? detail = null)
    {
        log.WriteLine(JsonSerializer.Serialize(new { time = DateTimeOffset.Now, action, source, destination, detail },
            new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        log.Flush();
    }

    // A history hit must still be backed by bytes currently present in Camera.
    // Camera filenames can change after an organization run, so index by length and content.
    private sealed class LocalIndex
    {
        private readonly Dictionary<long,List<string>> paths = new();
        private readonly Dictionary<long, Dictionary<string,string>> hashes = new();
        private readonly TextWriter log;

        public LocalIndex(string root, TextWriter log)
        {
            this.log = log;
            var todo = new Stack<string>(); todo.Push(root);
            while (todo.TryPop(out string? directory))
            {
                Organizer.CheckDirectoryChain(directory);
                foreach (var path in Directory.GetFileSystemEntries(directory))
                {
                    var attr = File.GetAttributes(path);
                    if ((attr & FileAttributes.ReparsePoint) != 0) continue;
                    if ((attr & FileAttributes.Directory) != 0) { todo.Push(path); continue; }
                    if (Supported(path))
                    {
                        long size = new FileInfo(path).Length;
                        if (!paths.TryGetValue(size, out var list)) paths[size] = list = new();
                        list.Add(path);
                    }
                }
            }
        }
        public string? Find(long size, string hash)
        {
            if (!hashes.TryGetValue(size, out var found))
            {
                hashes[size] = found = new();
                foreach (string path in paths.GetValueOrDefault(size) ?? new())
                {
                    try
                    {
                        Organizer.CheckDirectoryChain(Path.GetDirectoryName(path)!);
                        if (Link(path)) continue;
                        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                        if (stream.Length != size) continue;
                        found.TryAdd(Hash(stream), path);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { Log(log, "local-read-error", path, detail: ex.Message); }
                }
            }
            if (found.TryGetValue(hash, out var match))
            {
                // Recheck actual file before skipping, including changes/deletions during import.
                try
                {
                    if (Link(match)) return null;
                    Organizer.CheckDirectoryChain(Path.GetDirectoryName(match)!);
                    using var stream = new FileStream(match, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (stream.Length == size && Hash(stream) == hash) return match;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { Log(log, "local-read-error", match, detail: ex.Message); }
                found.Remove(hash);
            }
            return null;
        }
        public void Add(long size, string hash, string path)
        {
            if (!hashes.TryGetValue(size, out var found)) hashes[size] = found = new();
            found[hash] = path;
        }
    }

    private static string? Lookup(SqliteConnection db, string key, long length, long modified)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT hash FROM imported WHERE source_key=$key AND length=$length AND modified=$modified";
        cmd.Parameters.AddWithValue("$key", key); cmd.Parameters.AddWithValue("$length", length);
        cmd.Parameters.AddWithValue("$modified", modified);
        return cmd.ExecuteScalar() as string;
    }
    private static void Remember(SqliteConnection db, string? key, long length, long modified, string hash)
    {
        if (key == null) return;
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO imported(source_key,length,modified,hash) VALUES($key,$length,$modified,$hash) ON CONFLICT(source_key) DO UPDATE SET length=excluded.length,modified=excluded.modified,hash=excluded.hash";
        cmd.Parameters.AddWithValue("$key",key); cmd.Parameters.AddWithValue("$length",length);
        cmd.Parameters.AddWithValue("$modified",modified); cmd.Parameters.AddWithValue("$hash",hash);
        cmd.ExecuteNonQuery();
    }

    public static ImportSummary Run(string cameraPath, string historyPath, string deviceId,
        IEnumerable<RemotePhoto> source, TextWriter log, bool verifyAll = false,
        CancellationToken cancellation = default, Action<int,string>? progress = null)
    {
        string root = Organizer.ValidateRoot(cameraPath);
        var result = new ImportSummary();
        Log(log, "import-start", root);
        var index = new LocalIndex(root, log);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = historyPath, Pooling = false }.ToString());
        db.Open();
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE IF NOT EXISTS imported(source_key TEXT PRIMARY KEY,length INTEGER NOT NULL,modified INTEGER NOT NULL,hash TEXT NOT NULL)";
            cmd.ExecuteNonQuery();
        }
        int count = 0;
        try
        {
            foreach (var file in source)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!Supported(file.Name)) { result.Unsupported++; continue; }
                progress?.Invoke(++count, file.Name);
                string? temp = null;
                bool ownsTemp = false;
                try
                {
                    if (file.Length <= 0) throw new IOException("端末から有効なファイルサイズを取得できません。");
                    // PUID, size and last modified are required for fast skipping. Unstable or absent
                    // metadata deliberately falls back to downloading and comparing the bytes.
                    long modified = file.Modified?.Ticks ?? 0;
                    string? key = string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(file.PersistentId) || modified == 0
                        ? null : Digest(deviceId + "\u0000" + file.PersistentId + "\u0000" + file.DisplayPath);
                    if (!verifyAll && key != null && Lookup(db,key,file.Length,modified) is string cached &&
                        index.Find(file.Length,cached) is string previous)
                    {
                        result.FastSkipped++;
                        Log(log,"import-skip-history",file.DisplayPath,previous);
                        continue;
                    }
                    Organizer.CheckDirectoryChain(root);
                    temp = Path.Combine(root, "." + Guid.NewGuid().ToString("N") + ".camera-part");
                    string hash; DateTime? date;
                    using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                    {
                        ownsTemp = true;
                        file.CopyTo(stream);
                        cancellation.ThrowIfCancellationRequested();
                        if (stream.Length != file.Length) throw new IOException("転送サイズが一致しません。端末の接続・転送設定を確認してください。");
                        stream.Flush(flushToDisk: true);
                        stream.Position = 0;
                        hash = Hash(stream);
                        stream.Position = 0;
                        date = ExifDate.Supported(file.Name) ? ExifDate.ReadForFile(stream,file.Name) : null;
                    }
                    if (index.Find(file.Length,hash) is string duplicate)
                    {
                        Remember(db,key,file.Length,modified,hash);
                        result.Duplicate++;
                        Log(log,"import-skip-duplicate",file.DisplayPath,duplicate);
                        continue;
                    }
                    string folder;
                    if (date.HasValue)
                    {
                        string year = Path.Combine(root,date.Value.ToString("yyyy'年'",CultureInfo.InvariantCulture));
                        folder = Path.Combine(year,date.Value.ToString("MM'月'",CultureInfo.InvariantCulture));
                        Organizer.CheckTarget(root,year,folder);
                    }
                    else
                    {
                        folder = Path.Combine(root,"撮影日時不明");
                        Organizer.CheckTarget(root,folder,folder);
                    }
                    Directory.CreateDirectory(folder);
                    Organizer.CheckDirectoryChain(folder);
                    string name = SafeName(file.Name);
                    string target = Path.Combine(folder,name);
                    for (int suffix=1; File.Exists(target) || Directory.Exists(target); suffix++)
                        target = Path.Combine(folder,Path.GetFileNameWithoutExtension(name)+"_"+suffix.ToString(CultureInfo.InvariantCulture)+Path.GetExtension(name));
                    cancellation.ThrowIfCancellationRequested();
                    Log(log,"import-intent",file.DisplayPath,target,hash);
                    File.Move(temp,target,overwrite:false);
                    temp = null;
                    result.Imported++;
                    if (!date.HasValue) result.UnknownDate++;
                    index.Add(file.Length,hash,target);
                    Log(log,"imported",file.DisplayPath,target,hash);
                    Remember(db,key,file.Length,modified,hash);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    result.Errors++;
                    Log(log,"import-error",file.DisplayPath,detail:ex.Message);
                    // A disconnected device often fails on every subsequent call. Stop the
                    // current run if the transfer itself threw; next run resumes via history.
                    if (ex is not (IOException or UnauthorizedAccessException or ArgumentException or SqliteException))
                        throw;
                }
                finally
                {
                    if (temp != null && ownsTemp)
                    {
                        try { File.Delete(temp); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        { Log(log,"import-temp-remains",temp,detail:ex.Message); }
                    }
                }
            }
        }
        catch (OperationCanceledException) { result.Cancelled = true; }
        Log(log,"import-finish",root,detail:JsonSerializer.Serialize(result));
        return result;
    }

    private static string SafeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || name.Contains('/') || name.Contains('\\') || name.EndsWith('.') || name.EndsWith(' '))
            throw new IOException("端末のファイル名がWindowsで使用できません。");
        string first = name.Split('.')[0].ToUpperInvariant();
        if (first is "CON" or "PRN" or "AUX" or "NUL" || 
            (first.Length == 4 && (first.StartsWith("COM") || first.StartsWith("LPT")) && char.IsDigit(first[3])))
            return "_" + name;
        return name;
    }
}
