using System.Text.Json.Serialization;

namespace CsLinux.Bundles;

/// <summary>What a bundle says of itself: the JSON document in front of its footer.</summary>
internal sealed class BundleManifest
{
    /// <summary>The bundle's name: its messages, and the directory of its named volumes.</summary>
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    /// <summary>The cslinux that made it.</summary>
    [JsonPropertyName("madeBy")] public string MadeBy { get; set; } = "";
    [JsonPropertyName("created")] public string Created { get; set; } = "";
    /// <summary>The image as it was named when the bundle was made.</summary>
    [JsonPropertyName("image")] public string Image { get; set; } = "";
    /// <summary>The image's id in the cache it came from (the hex of its digest), or null.</summary>
    [JsonPropertyName("imageId")] public string? ImageId { get; set; }
    /// <summary>The words of <c>cslinux run</c>'s options, as they were written: read again at each run.</summary>
    [JsonPropertyName("options")] public List<string> Options { get; set; } = [];
    /// <summary>The program's arguments when a run gives none; empty for the image's own.</summary>
    [JsonPropertyName("args")] public List<string> Args { get; set; } = [];
    /// <summary>The converted image (<see cref="Oci.OciImage.WriteTo"/>).</summary>
    [JsonPropertyName("imageFile")] public BundleSection ImageFile { get; set; } = new();
    /// <summary>A boot template for the machine the options describe, or null.</summary>
    [JsonPropertyName("template")] public BundleTemplate? Template { get; set; }
}

/// <summary>A part of the bundle's file. Its offset is from the file's start.</summary>
internal class BundleSection
{
    [JsonPropertyName("offset")] public long Offset { get; set; }
    [JsonPropertyName("length")] public long Length { get; set; }
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
}

internal sealed class BundleTemplate : BundleSection
{
    /// <summary>The kind of machine it is of (<see cref="BootTemplates.Key"/>): any other machine does not use it.</summary>
    [JsonPropertyName("key")] public string Key { get; set; } = "";
}

[JsonSerializable(typeof(BundleManifest))]
internal sealed partial class BundleJson : JsonSerializerContext;
