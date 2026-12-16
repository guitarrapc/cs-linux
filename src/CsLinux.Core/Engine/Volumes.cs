using System.Text.Json.Nodes;

namespace CsLinux.Engine;

// Volumes: docker volume, -v NAME:PATH and --mount type=volume, as cs-linux volumes (Volume):
// a file of the host for each, NAME.img, with what docker says of it (its labels and when it was
// made) beside it in NAME.json. The engine keeps them in EngineOptions.VolumeDirectory, which by
// default is the directory of the cslinux command's named volumes, so both see the same volumes.
public sealed partial class DockerEngine
{
    private string VolumeDirectory => string.IsNullOrEmpty(_opts.VolumeDirectory) ? Volume.Directory : _opts.VolumeDirectory;

    private string VolumeFile(string name) => Path.Combine(VolumeDirectory, name + ".img");
    private string VolumeInfoFile(string name) => Path.Combine(VolumeDirectory, name + ".json");

    /// <summary>The label docker gives a volume made for a container's mount with no name.</summary>
    private const string AnonymousLabel = "com.docker.volume.anonymous";

    /// <summary>A volume as the container's machine takes it.</summary>
    private Volume VolumeFor(string name, string guestPath, bool readOnly, bool noCopy)
        => new(VolumeFile(name), guestPath, readOnly) { NoCopy = noCopy };

    /// <summary>
    /// Makes the volumes a container being made names that are not there yet, as docker's, and
    /// names its anonymous ones (a mount of type volume with no source).
    /// </summary>
    private void CreateVolumesOf(CreateRequest request)
    {
        foreach (var text in request.Binds)
        {
            var b = CreateRequest.ParseBind(text);
            if (b.IsVolume) EnsureVolume(b.Host, null);
        }
        for (int i = 0; i < request.Mounts.Count; i++)
        {
            var m = request.Mounts[i];
            if (m.Type != "volume") continue;
            if (m.Source == "")
            {
                m = m with { Source = NewId() };
                request.Mounts[i] = m;
                EnsureVolume(m.Source, new Dictionary<string, string> { [AnonymousLabel] = "" });
            }
            else
            {
                EnsureVolume(m.Source, null);
            }
        }
    }

    /// <summary>Makes the volume if it is not there; true when it was made.</summary>
    private bool EnsureVolume(string name, Dictionary<string, string>? labels)
    {
        lock (_volumeLock)
        {
            if (File.Exists(VolumeFile(name))) return false;
            Volume.EnsureFile(VolumeFile(name));
            var info = new JsonObject { ["CreatedAt"] = Stamp(DateTimeOffset.UtcNow), ["Labels"] = LabelsJson(labels ?? []) };
            File.WriteAllText(VolumeInfoFile(name), info.ToJsonString());
            return true;
        }
    }

    private readonly object _volumeLock = new();

    /// <summary>The names of the volumes there are.</summary>
    private List<string> VolumeNames()
    {
        if (!Directory.Exists(VolumeDirectory)) return [];
        return [.. Directory.EnumerateFiles(VolumeDirectory, "*.img")
            .Select(f => Path.GetFileNameWithoutExtension(f))
            .Where(Volume.IsName)
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>What the API says of a volume; null when there is none of that name.</summary>
    private JsonObject? DescribeVolume(string name)
    {
        if (!Volume.IsName(name)) return null;
        var file = new FileInfo(VolumeFile(name));
        if (!file.Exists) return null;
        JsonObject? info = null;
        try
        {
            if (File.Exists(VolumeInfoFile(name))) info = JsonNode.Parse(File.ReadAllText(VolumeInfoFile(name))) as JsonObject;
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException)
        {
        }
        return new JsonObject
        {
            ["Name"] = name,
            ["Driver"] = "local",
            // The volume's disk: a file of the host, not a directory, since the machine mounts it.
            ["Mountpoint"] = file.FullName,
            ["CreatedAt"] = info?["CreatedAt"]?.GetValue<string>() ?? Stamp(file.CreationTimeUtc),
            ["Labels"] = info?["Labels"]?.DeepClone() ?? new JsonObject(),
            ["Scope"] = "local",
            ["Options"] = new JsonObject(),
            ["UsageData"] = new JsonObject { ["Size"] = -1, ["RefCount"] = UsersOf(name).Count },
        };
    }

    private static Dictionary<string, string> LabelsOf(JsonObject volume)
        => volume["Labels"] is JsonObject o ? o.ToDictionary(kv => kv.Key, kv => kv.Value?.GetValue<string>() ?? "") : [];

    /// <summary>The containers that name the volume (running or not), as docker counts them.</summary>
    private List<string> UsersOf(string name)
    {
        lock (_lock)
            return [.. _containers.Values.Where(c => VolumeNamesOf(c.Request).Contains(name)).Select(c => c.Id)];
    }

    private static IEnumerable<string> VolumeNamesOf(CreateRequest request)
    {
        foreach (var text in request.Binds)
        {
            Bind b;
            try
            {
                b = CreateRequest.ParseBind(text);
            }
            catch (EngineException)
            {
                continue;
            }
            if (b.IsVolume) yield return b.Host;
        }
        foreach (var m in request.Mounts)
            if (m.Type == "volume" && m.Source != "") yield return m.Source;
    }

    /// <summary>The container's mounts, as inspect and list show them.</summary>
    private JsonArray MountsJson(CreateRequest request)
    {
        var mounts = new JsonArray();
        void Add(string type, string? name, string source, string destination, bool readOnly)
        {
            var o = new JsonObject { ["Type"] = type };
            if (name is not null) o["Name"] = name;
            o["Source"] = source;
            o["Destination"] = destination;
            if (name is not null) o["Driver"] = "local";
            o["Mode"] = readOnly ? "ro" : "";
            o["RW"] = !readOnly;
            o["Propagation"] = name is null ? "rprivate" : "";
            mounts.Add((JsonNode)o);
        }
        foreach (var text in request.Binds)
        {
            Bind b;
            try
            {
                b = CreateRequest.ParseBind(text);
            }
            catch (EngineException)
            {
                continue;
            }
            if (b.IsVolume) Add("volume", b.Host, VolumeFile(b.Host), b.Guest, b.ReadOnly);
            else Add("bind", null, b.Host, b.Guest, b.ReadOnly);
        }
        foreach (var m in request.Mounts)
        {
            if (m.Type == "volume") Add("volume", m.Source, VolumeFile(m.Source), m.Target, m.ReadOnly);
            else Add("bind", null, m.Source, m.Target, m.ReadOnly);
        }
        return mounts;
    }

    private void VolumeCreate(HttpRequest r, HttpResponse w)
    {
        var o = ReadJson(r, 1 << 20);
        string name = CreateRequest.Str(o, "Name"), driver = CreateRequest.Str(o, "Driver");
        if (driver is not ("" or "local")) throw EngineException.NotFound($"plugin \"{driver}\" not found");
        if (o["DriverOpts"] is JsonObject opts && opts.Count > 0)
            throw EngineException.BadRequest("driver options are not served: a volume is a disk of its own, ext4");
        if (name == "") name = NewId();
        if (!Volume.IsName(name)) throw EngineException.BadRequest($"create {name}: \"{name}\" includes invalid characters for a local volume name, only \"[a-zA-Z0-9][a-zA-Z0-9_.-]\" are allowed");
        var labels = new Dictionary<string, string>();
        if (o["Labels"] is JsonObject l)
            foreach (var (k, v) in l) labels[k] = v?.GetValue<string>() ?? "";
        // As docker's: a volume of that name that is there already is the answer.
        EnsureVolume(name, labels);
        w.Json(201, DescribeVolume(name)!);
    }

    private void VolumeList(HttpRequest r, HttpResponse w)
    {
        var filters = Filters(r);
        List<string> F(string key) => filters.TryGetValue(key, out var v) ? v : [];
        var volumes = new JsonArray();
        foreach (var name in VolumeNames())
        {
            var v = DescribeVolume(name);
            if (v is null) continue;
            if (F("name") is { Count: > 0 } names && !names.Any(n => name.Contains(n, StringComparison.Ordinal))) continue;
            if (!HasLabels(LabelsOf(v), F("label"))) continue;
            if (F("dangling") is [var dangling] && (dangling is "true" or "1") != (UsersOf(name).Count == 0)) continue;
            if (F("driver") is { Count: > 0 } drivers && !drivers.Contains("local")) continue;
            volumes.Add((JsonNode)v);
        }
        w.Json(200, new JsonObject { ["Volumes"] = volumes, ["Warnings"] = new JsonArray() });
    }

    private void VolumeInspect(HttpRequest r, HttpResponse w)
    {
        string name = r.Values["name"];
        w.Json(200, DescribeVolume(name) ?? throw EngineException.NotFound($"get {name}: no such volume"));
    }

    private void VolumeRemove(HttpRequest r, HttpResponse w)
    {
        string name = r.Values["name"];
        if (DescribeVolume(name) is null)
        {
            // As docker's: with force, a volume that is not there is no failure.
            if (r.Flag("force")) { w.Send(204); return; }
            throw EngineException.NotFound($"get {name}: no such volume");
        }
        RemoveVolume(name);
        w.Send(204);
    }

    private void RemoveVolume(string name)
    {
        lock (_volumeLock)
        {
            if (UsersOf(name) is { Count: > 0 } users)
                throw EngineException.Conflict($"remove {name}: volume is in use - [{string.Join(", ", users)}]");
            File.Delete(VolumeFile(name));
            File.Delete(VolumeInfoFile(name));
        }
    }

    /// <summary>Removes the anonymous volumes a removed container named, unless another names them.</summary>
    private void RemoveAnonymousVolumesOf(CreateRequest request)
    {
        foreach (var m in request.Mounts)
        {
            if (m.Type != "volume" || DescribeVolume(m.Source) is not { } v || !LabelsOf(v).ContainsKey(AnonymousLabel)) continue;
            try
            {
                RemoveVolume(m.Source);
            }
            catch (Exception e) when (e is EngineException or IOException)
            {
                Log($"engine: the anonymous volume {m.Source}: {e.Message}");
            }
        }
    }

    /// <summary>As docker's since API 1.42: the anonymous volumes no container names go, or with all=true every such volume.</summary>
    private void VolumePrune(HttpRequest r, HttpResponse w)
    {
        var filters = Filters(r);
        bool all = filters.TryGetValue("all", out var a) && a is ["true" or "1"];
        var labels = filters.TryGetValue("label", out var l) ? l : [];
        var deleted = new JsonArray();
        foreach (var name in VolumeNames())
        {
            var v = DescribeVolume(name);
            if (v is null || UsersOf(name).Count > 0) continue;
            var have = LabelsOf(v);
            if (!all && !have.ContainsKey(AnonymousLabel)) continue;
            if (!HasLabels(have, labels)) continue;
            try
            {
                RemoveVolume(name);
            }
            catch (EngineException)
            {
                continue;
            }
            deleted.Add((JsonNode)name);
        }
        // What a sparse file took of the host's disk is not known here: none is said.
        w.Json(200, new JsonObject { ["VolumesDeleted"] = deleted, ["SpaceReclaimed"] = 0 });
    }
}
