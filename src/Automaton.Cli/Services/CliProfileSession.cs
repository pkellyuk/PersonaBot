using Automaton.Core.Services;

namespace Automaton.Cli.Services;

/// <summary>One executable owns the CLI profile until all services and saves finish.</summary>
internal sealed class CliProfileSession : IDisposable
{
    internal const string HomeEnvironmentVariable = "AUTOMATON_CLI_HOME";
    internal const string LockFileName = ".cli-writer.lock";
    private readonly FileStream _lease;

    private CliProfileSession(FileStream lease) => _lease = lease;

    internal static CliProfileSession Open(bool readOnly = false)
    {
        var selected = Environment.GetEnvironmentVariable(HomeEnvironmentVariable);
        if (selected != null) AutomatonPaths.ConfigureHomeDirectory(selected);
        CliDatabaseBootstrap.Configure();
        var session = Acquire(AutomatonPaths.HomeDirectory);
        try
        {
            if (!readOnly && CliProfilePrivacy.Reason(AutomatonPaths.HomeDirectory) is { } reason)
                throw new ArgumentException(reason);
            return session;
        }
        catch { session.Dispose(); throw; }
    }

    internal static CliProfileSession Acquire(string directory)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            // Keep the file after closing. Deleting a lock file allows another
            // process to lock a different inode while an existing owner holds it.
            // OS handles release exclusivity even when the process is killed.
            return new(new FileStream(Path.Combine(directory, LockFileName),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 11 or 32 or 33)
        {
            throw new CliProfileInUseException(ex);
        }
    }

    public void Dispose() => _lease.Dispose();
}

internal sealed class CliProfileInUseException(Exception inner) : IOException(
    "This CLI profile is already in use. Close its other Automaton CLI process, or select a separate absolute directory with AUTOMATON_CLI_HOME.", inner);
