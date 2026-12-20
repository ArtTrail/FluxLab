using System;
using System.IO;

namespace SimpleFitsViewer.Services;

/// <summary>Where FluxLab keeps its settings: %AppData%\SimpleFitsViewer (the folder keeps the
/// app's old name so existing profiles carry over). The environment variable
/// FLUXLAB_CONFIG_DIR replaces it -- for test and screenshot runs, so they never read or write
/// the user's real settings.</summary>
public static class AppPaths
{
    public static string ConfigDir { get; } =
        Environment.GetEnvironmentVariable("FLUXLAB_CONFIG_DIR") is { Length: > 0 } over
            ? over
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SimpleFitsViewer");
}
