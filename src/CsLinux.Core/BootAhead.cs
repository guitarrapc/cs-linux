namespace CsLinux;

/// <summary>
/// The boot of a machine whose OCI image is still being downloaded or converted
/// (<see cref="Oci.OciOptions.BootAhead"/>). What boots is the machine the config's boot template is
/// made from: it comes up with an empty first disk, waits for the image, makes the image's root, and
/// is saved as the template the config's machine then starts from. The image is checked before
/// that machine exists, as without this: one that cannot be prepared starts nothing.
/// </summary>
internal sealed class BootAhead : IDisposable
{
    private readonly BootTemplates.Kind _kind;
    private readonly PendingImage _image = new();
    private readonly Task<MachineSnapshot> _made;

    private BootAhead(BootTemplates.Kind kind, MachineConfig config)
    {
        _kind = kind;
        // The template's machine is made from a copy, here: the caller may go on filling its config in.
        var copy = BootTemplates.MachineOf(config, _image);
        _made = Task.Run(() => BootTemplates.BootAsync(copy, _image.Ready));
        // One that is given up is no one's failure.
        _ = _made.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    /// <summary>Starts the boot; null for a config whose machines do not start from templates.</summary>
    public static BootAhead? Start(MachineConfig config)
        => BootTemplates.KindOf(config) is { } kind ? new BootAhead(kind, config) : null;

    /// <summary>
    /// Gives the booted machine its image, which it disposes, and returns at once: a machine of the
    /// config made from now on waits for the template.
    /// </summary>
    public void Complete(Oci.OciImage image)
    {
        if (image.Size > Oci.OciImage.DiskBytes)
        {
            // Larger than the disk the machine booted with.
            image.Dispose();
            _image.Cancel();
            return;
        }
        BootTemplates.Expect(_kind.PathFor(image), _made);
        _image.Set(image);
        _ = _made.ContinueWith(static (_, image) => ((IDisposable)image!).Dispose(), image, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    /// <summary>Gives the boot up, unless it has its image.</summary>
    public void Dispose() => _image.Cancel();
}

/// <summary>An OCI image that is not there yet: an empty disk until it is.</summary>
internal sealed class PendingImage : MachineImage
{
    private readonly TaskCompletionSource<Oci.OciImage> _image = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<Oci.OciImage> Ready => _image.Task;
    /// <summary>The image, or null while it is not there.</summary>
    public Oci.OciImage? Image => _image.Task.IsCompletedSuccessfully ? _image.Task.Result : null;
    public override long Size => Oci.OciImage.DiskBytes;

    public void Set(Oci.OciImage image) => _image.TrySetResult(image);
    public void Cancel() => _image.TrySetCanceled();

    internal override Stream OpenFileSystem() => new Oci.ReadAtStream((buffer, at) =>
    {
        // Only the base system's look for a disk of its own reads it before the image is there. The guest keeps
        // nothing of a disk no one has open, so it reads the image afterwards.
        if (Image is { } image) return image.ReadDisk(buffer, at);
        buffer.Clear();
        return buffer.Length;
    }, Size);
}
