namespace YCraSy.Agent.Runtime.Configuration;

public static class AgentPaths
{
    private const UnixFileMode DirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode FileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public static string Home { get; } = Resolve();

    public static string SettingsFile => Path.Combine(Home, "runtime-settings-v1.json");


    public static void EnsureHome()
    {
        if (new DirectoryInfo(Home).LinkTarget != null)
            throw new IOException("Account storage cannot be a symbolic link.");
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        Directory.CreateDirectory(Home, DirectoryMode);
        var mode = File.GetUnixFileMode(Home);
        if ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            throw new IOException("Account storage must not be writable by other users.");
    }

    public static void Restrict(string path)
    {
        if (!OperatingSystem.IsWindows() && File.Exists(path))
        {
            File.SetUnixFileMode(path, FileMode);
        }
    }

    private static string Resolve()
    {
        var configured = Environment.GetEnvironmentVariable("YCRASY_AGENT_HOME");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
        {
            home = Environment.GetEnvironmentVariable("HOME") ?? Path.GetTempPath();
        }

        return Path.Combine(home, ".ycrasy-agent");
    }
}
