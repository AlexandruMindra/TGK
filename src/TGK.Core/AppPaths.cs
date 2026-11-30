using System;
using System.IO;

namespace TGK.Core;

/// <summary>Per-user locations for TGK's local files.</summary>
public static class AppPaths
{
    /// <summary>Environment variable that puts the config directory elsewhere (an absolute path).</summary>
    public const string ConfigDirectoryVariable = "TGK_CONFIG_DIR";

    /// <summary>
    /// <c>%TGK_CONFIG_DIR%</c> when set (tests, a second TGK for development); otherwise Linux/macOS:
    /// <c>$XDG_CONFIG_HOME/tgk</c> (default <c>~/.config/tgk</c>), Windows: <c>%APPDATA%\TGK</c>.
    /// The directory is not created here; writers create it on demand.
    /// </summary>
    public static string ConfigDirectory { get; } = ResolveConfigDirectory();

    /// <summary>The config directory comes from <see cref="ConfigDirectoryVariable"/>.</summary>
    public static bool IsOverridden { get; } = Override() is not null;

    private static string ResolveConfigDirectory()
    {
        if (Override() is { } chosen)
            return chosen;
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TGK");

        string? xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        string root = !string.IsNullOrWhiteSpace(xdg) && Path.IsPathRooted(xdg)
            ? xdg
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(root, "tgk");
    }

    // On Windows .NET reads the known folders from the system, not from APPDATA: this variable is the way to move them.
    private static string? Override() =>
        Environment.GetEnvironmentVariable(ConfigDirectoryVariable) is { } dir && !string.IsNullOrWhiteSpace(dir) && Path.IsPathRooted(dir)
            ? Path.GetFullPath(dir)
            : null;
}
