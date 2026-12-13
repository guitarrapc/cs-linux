using Xunit;

namespace CsLinux.Tests;

/// <summary>One machine for the tests of a class: booting takes a second or more.</summary>
public sealed class MachineFixture : IAsyncLifetime
{
    public Machine Machine { get; } = new(new MachineConfig { ExecTimeout = TimeSpan.FromSeconds(60) });
    private Task<MachineExit>? _run;

    public async Task InitializeAsync()
    {
        _run = Machine.RunAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await Machine.ExecAsync(new GuestCommand("true"), cts.Token);
    }

    public Task DisposeAsync()
    {
        Machine.Dispose();
        return Task.CompletedTask;
    }
}
