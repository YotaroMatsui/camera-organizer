using CameraOrganizer.Core;
using MediaDevices;

namespace CameraOrganizer.Windows;

internal static class UsbDevices
{
    internal sealed record DeviceChoice(MediaDevice Device, string Label)
    {
        public override string ToString() => Label;
    }
    internal sealed record FolderChoice(MediaDirectoryInfo Folder, string Label)
    {
        public override string ToString() => Label;
    }

    public static DeviceChoice[] ListDevices() =>
        (MediaDeviceManager.Instance.GetDevices() ?? []).Select((d, index) =>
            new DeviceChoice(d, $"{d.FriendlyName ?? d.Description ?? "USB端末"} ({index+1})")).ToArray();

    // Expose the root plus storage folders and their immediate children. On Android the
    // DCIM/Pictures folders are usually under internal storage; iPhone storage names vary.
    public static FolderChoice[] ListFolders(MediaDevice device)
    {
        device.Connect(MediaDeviceAccess.GenericRead, enableCache:false);
        var root = device.GetRootDirectory();
        var choices = new List<FolderChoice> { new(root,"端末全体（写真・動画）") };
        foreach (var storage in root.EnumerateDirectories())
        {
            choices.Add(new(storage,storage.FullName));
            try
            {
                foreach (var folder in storage.EnumerateDirectories())
                    choices.Add(new(folder,folder.FullName));
            }
            catch (Exception) { /* parent remains selectable; scanner reports failed subtrees */ }
        }
        return choices.ToArray();
    }

    public static IEnumerable<RemotePhoto> Enumerate(MediaDirectoryInfo folder,
        CancellationToken cancellation, Action<string> scanError)
    {
        var pending = new Stack<MediaDirectoryInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        pending.Push(folder);
        while(pending.TryPop(out var current))
        {
            cancellation.ThrowIfCancellationRequested();
            if (!seen.Add(current.Id)) continue;
            MediaFileInfo[] files;
            try
            {
                files = current.EnumerateFiles().ToArray();
                foreach(var child in current.EnumerateDirectories()) pending.Push(child);
            }
            catch (Exception ex)
            {
                scanError(current.FullName + ": " + ex.Message);
                continue;
            }
            foreach (var file in files)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!UsbImporter.Supported(file.Name)) continue;
                RemotePhoto item;
                try
                {
                    item = new RemotePhoto(file.Name,file.FullName,file.PersistentUniqueId,
                        checked((long)file.Length),file.LastWriteTime,
                        destination =>
                        {
                            using var input = file.OpenRead();
                            byte[] buffer = new byte[256 * 1024];
                            int read;
                            while ((read = input.Read(buffer,0,buffer.Length)) > 0)
                            {
                                cancellation.ThrowIfCancellationRequested();
                                destination.Write(buffer,0,read);
                            }
                        });
                }
                catch (Exception ex) { scanError(file.FullName + ": " + ex.Message); continue; }
                yield return item;
            }
        }
    }
}
