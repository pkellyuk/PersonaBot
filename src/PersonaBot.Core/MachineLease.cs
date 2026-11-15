namespace PersonaBot;

/// <summary>Exclusive ownership of a VM folder, including preparation and shutdown.</summary>
public sealed class MachineLease : IDisposable
{
    private readonly FileStream _file;
    private MachineLease(FileStream file) => _file = file;

    public static MachineLease Acquire(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        Directory.CreateDirectory(folder);
        try
        {
            return new(new FileStream(Path.Combine(folder, ".personabot-running.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose));
        }
        catch (IOException ex) { throw new IOException("This virtual machine is already in use by another tab or PersonaBot instance.", ex); }
    }

    public void Dispose() => _file.Dispose();
}
