namespace Automaton.Cli.Services;

internal sealed record CliBrowserConfiguration(string Executable, bool SandboxDisabled)
{
    internal static CliBrowserConfiguration Resolve()
    {
        var sandbox = Environment.GetEnvironmentVariable("AUTOMATON_CLI_BROWSER_NO_SANDBOX");
        if (!string.IsNullOrEmpty(sandbox) && sandbox is not ("0" or "1") && !bool.TryParse(sandbox, out _))
            throw new InvalidOperationException("AUTOMATON_CLI_BROWSER_NO_SANDBOX must be 0, 1, false, or true.");
        var disabled = sandbox == "1" || string.Equals(sandbox, "true", StringComparison.OrdinalIgnoreCase);
        var configured = Environment.GetEnvironmentVariable("AUTOMATON_CLI_BROWSER");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (!Path.IsPathFullyQualified(configured) || !File.Exists(configured))
                throw new InvalidOperationException("AUTOMATON_CLI_BROWSER must name an existing absolute Chrome/Chromium/Edge executable.");
            return new(Path.GetFullPath(configured), disabled);
        }
        string[] candidates = OperatingSystem.IsWindows()
            ? [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google/Chrome/Application/chrome.exe"),
               Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft/Edge/Application/msedge.exe"),
               Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google/Chrome/Application/chrome.exe")]
            : ["/usr/bin/google-chrome", "/usr/bin/google-chrome-stable", "/usr/bin/chromium", "/usr/bin/chromium-browser", "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"];
        var executable = candidates.FirstOrDefault(File.Exists);
        return executable != null ? new(executable, disabled)
            : throw new FileNotFoundException("Install Chrome, Chromium, or Edge, or set AUTOMATON_CLI_BROWSER to its absolute executable path. The CLI does not download browsers automatically.");
    }
}
