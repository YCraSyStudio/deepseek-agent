using System.Text;

namespace YCraSy.Agent.Sandbox.Windows;

internal static class WindowsCommandLine
{
    internal static string Build(string executable, IReadOnlyList<string> arguments)
    {
        var commandLine = string.Join(" ", arguments.Prepend(executable).Select(Quote));
        if (commandLine.Length >= 32767)
            throw new ArgumentException("Windows command line exceeds its system limit.");
        return commandLine;
    }

    // CreateProcess-style quoting for normal Windows argv parsing. No host
    // shell is involved; an explicitly requested shell runs only inside MXC.
    private static string Quote(string value)
    {
        if (value.Contains('\0'))
            throw new ArgumentException("NUL is not valid in a command argument.");

        var output = new StringBuilder("\"");
        var slashes = 0;
        foreach (var character in value)
        {
            if (character == '\\')
            {
                slashes++;
                continue;
            }

            output.Append('\\', character == '"' ? slashes * 2 + 1 : slashes);
            output.Append(character);
            slashes = 0;
        }

        output.Append('\\', slashes * 2);
        return output.Append('"').ToString();
    }
}
