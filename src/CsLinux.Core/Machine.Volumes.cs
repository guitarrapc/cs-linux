namespace CsLinux;

// Volumes (MachineConfig.Volumes): disks of their own, after the configured ones, mounted at
// paths of the machine's root after boot.
public sealed partial class Machine
{
    private (Volume Volume, Disk Disk)[] _volumes = [];

    /// <summary>Checks the volumes and opens their files (made on first use), as the last disks.</summary>
    private void ResolveVolumes()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in _config.Mounts) seen.Add(m.GuestPath);
        var opened = new List<(Volume, Disk)>();
        try
        {
            foreach (var v in _config.Volumes)
            {
                ArgumentNullException.ThrowIfNull(v);
                if (!seen.Add(v.GuestPath)) throw new ArgumentException($"volume path {v.GuestPath}: mounted twice");
                var disk = v.Open();
                opened.Add((v, disk));
                _disks.Add(disk);
            }
        }
        catch
        {
            foreach (var (_, disk) in opened) disk.Stream.Dispose();
            throw;
        }
        _volumes = [.. opened];
    }

    /// <summary>
    /// Mounts a volume at its path of the root ($1: the root's prefix, $2: the device, $3: the
    /// path, $4: rw, or ro for one read-only, $5: 1 to leave an empty volume empty). A writable
    /// volume that is empty (a new one has only lost+found, which goes: initdb, for one, wants an
    /// empty directory) takes, as docker's, the files, owner and mode the root has at the path.
    /// One inside of another mount does so before that is mounted ($6: stage), and goes to its
    /// path after it (place); for the others it is one step (mount).
    /// </summary>
    private const string MountVolume = """
        set -e
        at=$1$3
        new=/run/cs-linux/volume-${2##*/}
        if [ "$6" != place ]; then
            mkdir -p "$at" "$new"
            if [ "$4" = ro ]; then
                # A read-only device's journal cannot be replayed.
                mount -t ext4 -o ro,noload "$2" "$new"
            else
                mount -t ext4 "$2" "$new"
                if [ -z "$(ls -A "$new" | grep -vx lost+found)" ]; then
                    rmdir "$new/lost+found" 2>/dev/null || :
                    if [ "$5" != 1 ]; then
                        cp -a "$at/." "$new/"
                        chown "$(stat -c %u:%g "$at")" "$new"
                        chmod "$(stat -c %a "$at")" "$new"
                    fi
                fi
            fi
        fi
        if [ "$6" != stage ]; then
            mkdir -p "$at"
            mount --move "$new" "$at"
        fi
        """;

    /// <summary>Runs a step of <see cref="MountVolume"/> for the volume of that index.</summary>
    private Task RunVolumeScriptAsync(int index, string step)
    {
        var (v, _) = _volumes[index];
        string device = "/dev/wd" + (char)('a' + _disks.Count - _volumes.Length + index);
        return RunFileCommandAsync($"mount the volume {v.Path} at {v.GuestPath}",
            new GuestCommand("sh", "-c", MountVolume, "sh", ImageRootPrefix, device, v.GuestPath, v.ReadOnly ? "ro" : "rw", v.NoCopy ? "1" : "0", step)
            { User = "root", Dir = "/", Scope = GuestScope.System }, null, null, _done.Token);
    }

    /// <summary>Whether the machine has volumes (to sync before it stops).</summary>
    internal bool HasVolumes => _volumes.Length > 0;

    /// <summary>
    /// Writes what the guest has in its caches to its disks (sync(2)), so that the files of the
    /// writable disks and volumes have it, as before the machine stops. It runs the base
    /// system's sync, so it works in an image that has none.
    /// </summary>
    public Task SyncAsync(CancellationToken cancellationToken = default)
        => RunFileCommandAsync("sync", new GuestCommand("sync") { User = "root", Dir = "/", Scope = GuestScope.System }, null, null, cancellationToken);
}
