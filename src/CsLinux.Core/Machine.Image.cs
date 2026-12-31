namespace CsLinux;

// OCI images: the root the machine's programs run in. A port of go-linux's container.go (MIT,
// Copyright (c) Masaaki Goshima). The guest's end of host programs does the work in the guest:
// as init it gives the root a PID namespace of its own, and as enter it starts a program there.
public sealed partial class Machine
{
    /// <summary>Where the guest has the image's root.</summary>
    private const string ImageRoot = "/run/cs-linux/root";

    /// <summary>Where the image's root has the base system's BusyBox, for the file operations.</summary>
    private const string ImageTools = "/run/cs-linux/bin";

    private const string GuestEnter = "/usr/lib/cs-linux/enter";
    private const string GuestFirst = "/usr/lib/cs-linux/first";
    private const string GuestInit = "/usr/lib/cs-linux/init";
    private const string GuestKillAll = "/usr/lib/cs-linux/killall";
    private const string DefaultTerm = "xterm-256color";

    /// <summary>
    /// Makes the image's root: the image under an overlay whose changes are in memory, with the
    /// kernel's file systems and devices, the base system's name servers, the base system's
    /// BusyBox at <see cref="ImageTools"/> and an init of its own. $1 is the root, $2 the init and
    /// $3 the tools' directory. An /etc that is a symbolic link (Android's is /system/etc) is
    /// resolved within the image's root, not the base system's.
    /// </summary>
    private const string EnterRoot = """
        set -e
        image=$1.image changes=$1.changes
        mkdir -p "$1" "$image" "$changes"
        mount -t erofs -o ro /dev/wda "$image"
        mount -t tmpfs -o mode=755,size=80% tmpfs "$changes"
        mkdir "$changes/upper" "$changes/work"
        mount -t overlay overlay -o "lowerdir=$image,upperdir=$changes/upper,workdir=$changes/work" "$1"
        mkdir -p "$1/proc" "$1/sys" "$1/dev" "$1$3"
        [ -d "$1/tmp" ] || mkdir -m 1777 "$1/tmp"
        mount -t sysfs sysfs "$1/sys"
        mount --rbind /dev "$1/dev"
        mount --bind /bin "$1$3"
        etc=$1/etc
        [ ! -L "$etc" ] || etc=$1$(chroot "$1" "$3/readlink" -f /etc)
        mkdir -p "$etc"
        [ ! -s /etc/resolv.conf ] || cat /etc/resolv.conf > "$etc/resolv.conf"
        [ -e "$etc/hosts" ] || echo '127.0.0.1 localhost' > "$etc/hosts"
        name=$(hostname)
        echo "$name" > "$etc/hostname"
        echo "127.0.0.1 $name" >> "$etc/hosts"
        "$2" "$1"
        """;

    /// <summary>The image's root as a prefix of guest paths: empty without an image.</summary>
    private string ImageRootPrefix => OciRoot is null ? "" : ImageRoot;

    /// <summary>The OCI image the machine's programs run in; null for the base system or a distribution.</summary>
    private Oci.OciImage? OciRoot => _config.Image as Oci.OciImage ?? (_config.Image as PendingImage)?.Image;

    /// <summary>Whether the machine's programs run in an OCI image, which may not be there yet.</summary>
    private bool HasImageRoot => _config.Image is Oci.OciImage or PendingImage;

    private Task EnterImageAsync()
        => RunFileCommandAsync("the image's root",
            new GuestCommand("sh", "-c", EnterRoot, "sh", ImageRoot, GuestInit, ImageTools) { User = "root", Dir = "/", Scope = GuestScope.System },
            null, null, _done.Token);

    /// <summary>The command that runs a program where its scope says, in a machine with an image.</summary>
    private GuestCommand InImage(GuestCommand command)
    {
        if (OciRoot is not { } image) return command;
        switch (command.Scope)
        {
            case GuestScope.System:
                return command;
            case GuestScope.Root:
                // The base system's BusyBox, in the image's root: the image may have no tools.
                return new GuestCommand("chroot", [ImageRoot, ImageTools + "/sh", "-c", "cd / && PATH=" + ImageTools + " exec \"$@\"", "sh", .. command.Args])
                {
                    User = "root",
                    Dir = "/",
                    Env = command.Env,
                    Terminal = command.Terminal,
                    Scope = GuestScope.System,
                };
            default:
                var config = image.Config;
                var env = new List<string>();
                if (command.Terminal is { } t) env.Add("TERM=" + (t.Term ?? DefaultTerm));
                env.AddRange(config.Env);
                env.AddRange(command.Env);
                string user = command.User ?? config.User;
                string dir = command.Dir ?? config.WorkingDir;
                return new GuestCommand(command.AsInit ? GuestFirst : GuestEnter, [ImageRoot, user, dir, env.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), .. env, .. command.Args])
                {
                    User = "root",
                    Dir = "/",
                    Terminal = command.Terminal,
                    Scope = GuestScope.System,
                };
        }
    }

    /// <summary>
    /// The image's own program: its entrypoint, with <paramref name="args"/>, or with the image's
    /// Cmd when none are given (as <c>docker run IMAGE [ARGS]</c>). Run it with
    /// <see cref="StartProcessAsync"/> or <see cref="ExecAsync(GuestCommand, CancellationToken)"/>.
    /// </summary>
    public GuestCommand EntrypointCommand(params string[] args)
    {
        var image = OciRoot ?? throw new InvalidOperationException("the machine has no OCI image");
        var config = image.Config;
        string[] program = [.. config.Entrypoint, .. (args.Length > 0 ? args : config.Cmd)];
        if (program.Length == 0) throw new InvalidOperationException("the image names no program: it has neither Entrypoint nor Cmd");
        return new GuestCommand(program[0], program[1..]);
    }

    /// <summary>
    /// Waits until the image's health check succeeds: runs it (as the image's programs run,
    /// "CMD" with its program or "CMD-SHELL" with /bin/sh -c) every 50 ms until it exits 0.
    /// Cancel the token to give up. Fails with <see cref="InvalidOperationException"/> when the
    /// machine has no image or its image no health check.
    /// </summary>
    public async Task WaitHealthyAsync(CancellationToken cancellationToken = default)
    {
        string[]? test = OciRoot?.Config.Healthcheck?.Test.ToArray();
        if (test is null || test.Length == 0 || test[0] == "NONE") throw new InvalidOperationException("the machine's image has no health check");
        GuestCommand command = test switch
        {
            ["CMD", var program, .. var args] => new GuestCommand(program, args),
            ["CMD-SHELL", var script] => new GuestCommand("/bin/sh", "-c", script),
            _ => throw new InvalidOperationException($"the image's health check is of no known form: [{string.Join(", ", test)}]"),
        };
        while (true)
        {
            var r = await ExecAsync(command, cancellationToken).ConfigureAwait(false);
            if (r.ExitCode == 0 && r.Signal == 0) return;
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Ends every program running in the image's root with SIGKILL, as the end of a docker
    /// container's first process ends its others. A machine without an image has none.
    /// </summary>
    public async Task KillImageProgramsAsync(CancellationToken cancellationToken = default)
    {
        if (OciRoot is null) return;
        // The programs StartProcessAsync started before this call: their sessions' processes are
        // ended too, for a program the image's init has not been asked for yet.
        GuestProcess[] started;
        lock (_imagePrograms) started = [.. _imagePrograms];
        await PrepareAsync(cancellationToken).ConfigureAwait(false);
        await RunFileCommandAsync("kill the image's programs",
            new GuestCommand(GuestKillAll, ImageRoot) { User = "root", Dir = "/", Scope = GuestScope.System },
            null, null, cancellationToken).ConfigureAwait(false);
        foreach (var p in started)
        {
            if (p.Exited.IsCompleted) continue;
            try
            {
                p.Signal("KILL");
            }
            catch (Exception)
            {
                // A program that ends takes no signal (the kill above may have ended it, and its
                // session ends after it).
            }
            try
            {
                await p.Exited.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // A broken session has ended too.
            }
        }
    }

    private readonly List<GuestProcess> _imagePrograms = [];

    /// <summary>Records a program started in the image, for <see cref="KillImageProgramsAsync"/>, and lets go of those that ended.</summary>
    private void AddImageProgram(GuestProcess p)
    {
        lock (_imagePrograms)
        {
            _imagePrograms.RemoveAll(q => q.Exited.IsCompleted);
            _imagePrograms.Add(p);
        }
    }
}
