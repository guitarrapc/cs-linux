namespace CsLinux;

// Volumes (MachineConfig.Volumes): disks of their own, after the configured ones, mounted at
// paths of the machine's root after boot.
public sealed partial class Machine
{
    private (Volume Volume, Disk Disk, bool Created)[] _volumes = [];

    /// <summary>Checks the volumes and opens their files (made on first use), as the last disks.</summary>
    private void ResolveVolumes()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in _config.Mounts) seen.Add(m.GuestPath);
        var opened = new List<(Volume, Disk, bool)>();
        try
        {
            foreach (var v in _config.Volumes)
            {
                ArgumentNullException.ThrowIfNull(v);
                if (!seen.Add(v.GuestPath)) throw new ArgumentException($"volume path {v.GuestPath}: mounted twice");
                var disk = v.Open(out bool created);
                opened.Add((v, disk, created));
                _disks.Add(disk);
            }
        }
        catch
        {
            foreach (var (_, disk, _) in opened) disk.Stream.Dispose();
            throw;
        }
        _volumes = [.. opened];
    }

    /// <summary>
    /// Mounts each volume at its path of the root ($1: the root's prefix, $2: the device, $3: the
    /// path, $4: the options (a read-only device needs noload: its journal is not replayed), $5: 1 for a new volume, whose lost+found goes, so that it is empty as a
    /// docker volume is: initdb, for one, wants an empty directory).
    /// </summary>
    private const string MountVolume = """
        set -e
        at=$1$3
        mkdir -p "$at"
        mount -t ext4 -o "$4" "$2" "$at"
        [ "$5" != 1 ] || rmdir "$at/lost+found" 2>/dev/null || :
        """;

    private async Task MountVolumesAsync()
    {
        int first = _disks.Count - _volumes.Length;
        for (int i = 0; i < _volumes.Length; i++)
        {
            var (v, _, created) = _volumes[i];
            string device = "/dev/wd" + (char)('a' + first + i);
            await RunFileCommandAsync($"mount the volume {v.Path} at {v.GuestPath}",
                new GuestCommand("sh", "-c", MountVolume, "sh", ImageRootPrefix, device, v.GuestPath, v.ReadOnly ? "ro,noload" : "rw", created && !v.ReadOnly ? "1" : "0")
                { User = "root", Dir = "/", Scope = GuestScope.System }, null, null, _done.Token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Writes what the guest has in its caches to its disks (sync(2)), so that the files of the
    /// writable disks and volumes have it, as before the machine stops. It runs the base
    /// system's sync, so it works in an image that has none.
    /// </summary>
    public Task SyncAsync(CancellationToken cancellationToken = default)
        => RunFileCommandAsync("sync", new GuestCommand("sync") { User = "root", Dir = "/", Scope = GuestScope.System }, null, null, cancellationToken);
}
