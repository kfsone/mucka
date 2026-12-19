namespace Mucka.Commands;

/// <summary>Command-line options recognised only where the platform supports them.</summary>
[Flags]
public enum CommandLineFeatures
{
    None = 0,
    /// <summary><c>-logs &lt;path&gt;</c>: trace/log output to a file.</summary>
    Logs = 1,
    /// <summary><c>-import &lt;file&gt;</c>: merge a $EXPORT file into the database at start-up.</summary>
    Import = 2,
}

/// <summary>
/// Parsed command-line arguments for mucka.
/// Usage:
///   mucka -profile &lt;name&gt;
///   mucka [-host &lt;host&gt;] [-port &lt;port&gt;] [-user &lt;name&gt;] [-account &lt;id&gt;] [-password &lt;pwd&gt;]
///   mucka [-record]      - arm the session transcript on entering the game (also the in-game rec chip)
///   mucka -import &lt;file&gt; - merge a $EXPORT file into the database before anything opens it
///                          (<see cref="CommandLineFeatures.Import"/>)
///   mucka -logs &lt;path&gt;   - write trace/log output to the specified file, appended and auto-flushed
///                          (<see cref="CommandLineFeatures.Logs"/>)
/// Warning:
///   -password exposes credentials via process listings, shell history, and crash reports.
///   Prefer a saved profile or the interactive password prompt when possible.
/// </summary>
public sealed class CommandLineArgs
{
    /// <summary>Error encountered while parsing command-line arguments.</summary>
    public string? Error { get; private set; }

    /// <summary>Name of a saved profile to load.</summary>
    public string? Profile { get; private set; }

    /// <summary>Override the host name.</summary>
    public string? Host { get; private set; }

    /// <summary>Override the port number.</summary>
    public int? Port { get; private set; }

    /// <summary>Override the telnet login user name.</summary>
    public string? User { get; private set; }

    /// <summary>Override the account ID.</summary>
    public string? Account { get; private set; }

    /// <summary>Override the password.</summary>
    public string? Password { get; private set; }

    /// <summary>Arm the session transcript as soon as there is a session to record - see
    /// docs/session-rec-design.md. A flag, so it takes no value.</summary>
    public bool Record { get; private set; }

    /// <summary>If set, trace/log output is written to this file (<see cref="CommandLineFeatures.Logs"/>).</summary>
    public string? LogPath { get; private set; }

    /// <summary>If set, an export file to merge into the database at start-up
    /// (<see cref="CommandLineFeatures.Import"/>).</summary>
    public string? ImportPath { get; private set; }

    /// <summary>Whether startup arguments request a direct connection instead of showing the profile page.</summary>
    public bool HasDirectConnectOptions =>
        Profile != null || Host != null || Port.HasValue || User != null || Account != null || Password != null;

    private CommandLineArgs() { }

    /// <summary>Parses the supplied argument list into a <see cref="CommandLineArgs"/> instance.</summary>
    /// <param name="features">Platform-specific options to recognise; any other is an unknown option.</param>
    public static CommandLineArgs Parse(IReadOnlyList<string> args, CommandLineFeatures features = CommandLineFeatures.None)
    {
        var result = new CommandLineArgs();
        bool IsRecognizedFlag(string arg)
        {
            if (!arg.StartsWith('-'))
                return false;

            return arg.TrimStart('-').ToLowerInvariant() switch
            {
                "profile" => true,
                "host" => true,
                "port" => true,
                "user" => true,
                "account" => true,
                "password" => true,
                "record" => true,
                "logs" => features.HasFlag(CommandLineFeatures.Logs),
                "import" => features.HasFlag(CommandLineFeatures.Import),
                _ => false
            };
        }

        for (int i = 0; i < args.Count; i++)
        {
            var flag = args[i];
            if (!flag.StartsWith('-'))
                continue;

            var name = flag.TrimStart('-').ToLowerInvariant();

            string? TakeValue()
            {
                if (i + 1 >= args.Count || IsRecognizedFlag(args[i + 1]))
                {
                    result.Error = $"Missing value for command-line option: {flag}";
                    return null;
                }

                return args[++i];
            }

            switch (name)
            {
                case "profile":
                    if (TakeValue() is { } profile)
                        result.Profile = profile;
                    break;
                case "host":
                    if (TakeValue() is { } host)
                        result.Host = host;
                    break;
                case "port":
                    if (TakeValue() is { } portValue
                        && int.TryParse(portValue, out var port)
                        && port is >= 1 and <= 65535)
                    {
                        result.Port = port;
                    }
                    break;
                case "user":
                    if (TakeValue() is { } user)
                        result.User = user;
                    break;
                case "account":
                    if (TakeValue() is { } account)
                        result.Account = account;
                    break;
                case "password":
                    if (TakeValue() is { } password)
                        result.Password = password;
                    break;
                case "record":
                    result.Record = true;
                    break;
                case "logs" when features.HasFlag(CommandLineFeatures.Logs):
                    if (TakeValue() is { } logPath)
                        result.LogPath = logPath;
                    break;
                case "import" when features.HasFlag(CommandLineFeatures.Import):
                    if (TakeValue() is { } importPath)
                        result.ImportPath = importPath;
                    break;
                default:
                    result.Error = $"Unknown command-line option: {flag}";
                    break;
            }

            if (result.Error != null)
            {
                return result;
            }
        }

        return result;
    }
}
