using System.ComponentModel;
using System.Diagnostics;
using System.Xml.Linq;

internal static class StorageDrives
{
    internal record Volume(string Id, string Name, string Type, long? TotalBytes,
        long? AvailableBytes, bool IsReady, bool IsActiveStorage, bool? IsUsb);

    internal static async Task<Volume[]> ListAsync(string storagePath, CancellationToken token)
    {
        var drives = DriveInfo.GetDrives();
        // macOS presents the writable Data volume through the startup disk.
        const string data = "/System/Volumes/Data";
        var hasData = OperatingSystem.IsMacOS() && drives.Any(d => d.Name == data);
        var volumes = new List<Volume>();
        foreach (var drive in drives)
        {
            token.ThrowIfCancellationRequested();
            var root = drive.Name;
            if (OperatingSystem.IsMacOS() && root != (hasData ? data : "/") &&
                !root.StartsWith("/Volumes/", StringComparison.Ordinal))
                continue;

            var id = root == data ? "/" : root;
            var type = DriveType.Unknown;
            try
            {
                type = drive.DriveType;
                if (type is DriveType.Network or DriveType.CDRom or DriveType.Ram or DriveType.NoRootDirectory)
                    continue;
                if (drive.IsReady)
                {
                    var label = drive.VolumeLabel;
                    if (label == root && OperatingSystem.IsMacOS())
                        label = id == "/" ? "Startup disk" : Path.GetFileName(root);
                    volumes.Add(new Volume(id, string.IsNullOrWhiteSpace(label) ? id : label,
                        type.ToString(), drive.TotalSize, drive.AvailableFreeSpace, true, false, null));
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A disconnected or inaccessible volume must not hide the other drives.
            }
            volumes.Add(new Volume(id, id, type.ToString(), null, null, false, false, null));
        }

        var active = Directory.Exists(storagePath)
            ? volumes.Where(v => v.IsReady && ContainsPath(v.Id, storagePath))
                .MaxBy(v => v.Id.Length)?.Id
            : null;

        // DriveType describes removability. USB SSDs can also report Fixed.
        return await Task.WhenAll(volumes.Select(async v => v with
        {
            IsActiveStorage = v.Id == active,
            IsUsb = v.IsReady ? await DetectUsbAsync(v.Id, token) : null
        }));
    }

    private static bool ContainsPath(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static async Task<bool?> DetectUsbAsync(string root, CancellationToken token)
    {
        var start = new ProcessStartInfo
        {
            UseShellExecute = false, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true
        };
        if (OperatingSystem.IsMacOS())
        {
            start.FileName = "/usr/sbin/diskutil";
            start.ArgumentList.Add("info");
            start.ArgumentList.Add("-plist");
            start.ArgumentList.Add(root == "/" && Directory.Exists("/System/Volumes/Data")
                ? "/System/Volumes/Data" : root);
        }
        else if (OperatingSystem.IsWindows() && char.IsAsciiLetter(root[0]))
        {
            start.FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-NonInteractive");
            start.ArgumentList.Add("-Command");
            start.ArgumentList.Add($"(Get-Partition -DriveLetter {root[0]} | Get-Disk).BusType.ToString()");
        }
        else return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            using var process = Process.Start(start);
            if (process == null) return null;
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var errors = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
                await errors;
                var bus = (await output).Trim();
                if (process.ExitCode != 0) return null;
                if (OperatingSystem.IsMacOS())
                {
                    var dict = XDocument.Parse(bus).Root?.Element("dict");
                    bus = dict?.Elements("key").FirstOrDefault(k => k.Value == "BusProtocol")
                        ?.ElementsAfterSelf().FirstOrDefault()?.Value;
                }
                return bus?.ToUpperInvariant() switch
                {
                    "USB" => true,
                    "ATA" or "SATA" or "SAS" or "NVME" or "PCI" or "PCI-EXPRESS" or "SD" => false,
                    _ => null
                };
            }
            finally
            {
                if (!process.HasExited) process.Kill();
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException
            or UnauthorizedAccessException or System.Xml.XmlException) { return null; }
    }
}
