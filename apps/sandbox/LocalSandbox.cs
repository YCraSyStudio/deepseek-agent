namespace YCraSy.Agent.Sandbox;

public sealed class LocalSandbox : ILocalSandbox
{
    public SandboxCapability GetCapability() =>
        OperatingSystem.IsLinux()
            ? new LinuxBubblewrapSandbox().GetCapability()
            : new SandboxCapability("unavailable", false,
                "No native backend implemented for the operating system.");

    public Task<SandboxResult> ExecuteAsync(
        SandboxRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (OperatingSystem.IsLinux())
            return new LinuxBubblewrapSandbox().ExecuteAsync(request, cancellationToken);

        var capability = GetCapability();
        return Task.FromResult(new SandboxResult(
            SandboxStatus.Unavailable, capability.Backend, SandboxNetwork.Denied,
            null, "", "", false, [], capability.Description));
    }
}
