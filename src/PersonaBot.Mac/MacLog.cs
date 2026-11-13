namespace PersonaBot.Mac;

/// <summary>Host diagnostics. Never log provider keys, guest scripts or typed text.</summary>
public static class MacLog
{
    private static readonly object Gate = new();

    public static void Write(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var line = DateTimeOffset.UtcNow.ToString("O") + " " + message;
        Console.Error.WriteLine(line);
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Settings.Root);
                var path = Path.Combine(Settings.Root, "mac.log");
                if (File.Exists(path) && new FileInfo(path).Length > 4 * 1024 * 1024)
                {
                    File.Move(path, path + ".1", true);
                }
                File.AppendAllText(path, line + Environment.NewLine);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
