using Mucka.Commands;

namespace Mucka.Core;

/// <summary>This process's command line, parsed with the options the build target supports:
/// <c>-logs</c> on Windows, <c>-import</c> on the desktop targets.</summary>
internal static class LaunchArgs
{
    private const CommandLineFeatures Features =
#if WINDOWS
        CommandLineFeatures.Logs | CommandLineFeatures.Import;
#elif DESKTOP
        CommandLineFeatures.Import;
#else
        CommandLineFeatures.None;
#endif

    /// <summary>Parsed arguments from <see cref="Environment.GetCommandLineArgs"/>, skipping the executable path.</summary>
    public static CommandLineArgs Current { get; } =
        CommandLineArgs.Parse(Environment.GetCommandLineArgs().Skip(1).ToArray(), Features);
}
