using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Automaton.Core.Services;

namespace Automaton.Core.ModelStudio;

/// <summary>
/// What the installed <c>sd-cli</c> can actually do, read out of its own help text.
///
/// stable-diffusion.cpp says of itself that "API and command-line option may change
/// frequently", and it means it - the binary was called <c>sd</c> until 2026 and is
/// <c>sd-cli</c> now, and the sampler list has roughly trebled since the project
/// started. Hardcoding those lists would mean a dropdown that quietly drifts out of step
/// with the binary and offers samplers it will reject.
///
/// So the lists come from <c>sd-cli -h</c>, which prints them from the same enums the
/// parser validates against. A probe that fails is not fatal: the fallbacks below are
/// enough to generate an image, and the user gets told the probe failed rather than
/// getting an empty dropdown.
/// </summary>
public sealed partial class SdCliCapabilities
{
    /// <summary>Names the binary has shipped under, newest first.</summary>
    public static readonly string[] KnownExecutableNames = ["sd-cli", "sd"];

    /// <summary>Used when the binary could not be probed. Enough to run, not exhaustive.</summary>
    private static readonly string[] FallbackSamplers =
        ["euler", "euler_a", "heun", "dpm2", "dpm++2s_a", "dpm++2m", "dpm++2mv2", "lcm", "ddim_trailing"];

    private static readonly string[] FallbackSchedulers =
        ["discrete", "karras", "exponential", "ays", "gits", "sgm_uniform", "simple", "smoothstep"];

    private static readonly string[] FallbackModes =
        ["img_gen", "vid_gen", "upscale", "convert", "metadata"];

    /// <summary>Pulls "one of [a, b, c]" out of a help line.</summary>
    [GeneratedRegex(@"one of \[([^\]]+)\]", RegexOptions.Compiled)]
    private static partial Regex OneOfRegex();

    public bool Probed { get; private init; }
    public string VersionLine { get; private init; } = string.Empty;
    public IReadOnlyList<string> Samplers { get; private init; } = FallbackSamplers;
    public IReadOnlyList<string> Schedulers { get; private init; } = FallbackSchedulers;
    public IReadOnlyList<string> Modes { get; private init; } = FallbackModes;

    /// <summary>Every long flag the help text mentions, for the extra-args sanity check.</summary>
    public IReadOnlyCollection<string> Flags { get; private init; } = new HashSet<string>(StringComparer.Ordinal);

    public bool SupportsVideo => Modes.Contains("vid_gen");

    /// <summary>The unprobed default, used before a binary has been chosen.</summary>
    public static SdCliCapabilities Unknown { get; } = new();

    /// <summary>
    /// Runs <c>sd-cli -h</c> and reads the answer.
    ///
    /// Never throws: a missing or broken binary is a normal state for a tab the user has
    /// not configured yet, and the caller wants to show that, not handle an exception.
    /// </summary>
    public static async Task<SdCliCapabilities> ProbeAsync(
        string? exePath,
        string? cudaBin = null,
        CancellationToken cancellationToken = default)
    {
        AutomatonDebug.LogInfo($"SdCliCapabilities.ProbeAsync: Entry - exe='{exePath}'");

        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            AutomatonDebug.LogWarning("SdCliCapabilities.ProbeAsync: Exit - no executable");
            return Unknown;
        }

        string helpText;
        try
        {
            helpText = await RunHelpAsync(exePath, cudaBin, cancellationToken);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"SdCliCapabilities.ProbeAsync: {ex.GetType().Name}: {ex.Message}");
            return Unknown;
        }

        if (string.IsNullOrWhiteSpace(helpText))
        {
            AutomatonDebug.LogWarning("SdCliCapabilities.ProbeAsync: Exit - empty help output");
            return Unknown;
        }

        var result = Parse(helpText);
        AutomatonDebug.LogInfo(
            $"SdCliCapabilities.ProbeAsync: Exit - {result.Samplers.Count} sampler(s), " +
            $"{result.Modes.Count} mode(s), video={result.SupportsVideo}");
        return result;
    }

    /// <summary>Parses help output. Split out so it can be tested without a binary.</summary>
    public static SdCliCapabilities Parse(string helpText)
    {
        var lines = helpText.Replace("\r\n", "\n").Split('\n');

        var samplers = new List<string>();
        var schedulers = new List<string>();
        var modes = new List<string>();
        var flags = new HashSet<string>(StringComparer.Ordinal);
        var version = string.Empty;

        foreach (var line in lines)
        {
            foreach (Match flag in Regex.Matches(line, @"(?<![\w-])--[a-zA-Z0-9][a-zA-Z0-9_-]*"))
            {
                flags.Add(flag.Value);
            }

            // The version banner is the first line, before the usage block.
            if (version.Length == 0 && line.Contains("stable-diffusion", StringComparison.OrdinalIgnoreCase)
                && !line.TrimStart().StartsWith('-'))
            {
                version = line.Trim();
            }

            var oneOf = OneOfRegex().Match(line);
            if (!oneOf.Success)
            {
                continue;
            }

            var values = oneOf.Groups[1].Value
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();

            // Which list a "one of [...]" belongs to is decided by the flag on the same
            // line. The high-noise variants repeat the sampler list verbatim, so they are
            // skipped rather than appended - otherwise the dropdown shows every sampler
            // twice.
            if (line.Contains("--sampling-method") && !line.Contains("--high-noise"))
            {
                samplers = values;
            }
            else if (line.Contains("--scheduler") && !line.Contains("--high-noise"))
            {
                schedulers = values;
            }
            else if (line.Contains("--mode") || line.Contains("run mode"))
            {
                modes = values;
            }
        }

        return new SdCliCapabilities
        {
            Probed = true,
            VersionLine = version,
            Samplers = samplers.Count > 0 ? samplers : FallbackSamplers,
            Schedulers = schedulers.Count > 0 ? schedulers : FallbackSchedulers,
            Modes = modes.Count > 0 ? modes : FallbackModes,
            Flags = flags
        };
    }

    private static async Task<string> RunHelpAsync(string exePath, string? cudaBin, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        startInfo.ArgumentList.Add("-h");
        SdProcessEnvironment.ApplyCudaBin(startInfo, cudaBin);

        using var process = new Process { StartInfo = startInfo };
        var output = new StringBuilder();

        process.Start();

        // Both streams, because the help text has moved between stdout and stderr across
        // releases and reading only one has silently returned nothing before.
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw new TimeoutException($"'{Path.GetFileName(exePath)} -h' did not return within 30 seconds.");
        }

        output.Append(await stdout);
        output.Append(await stderr);
        return output.ToString();
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"SdCliCapabilities.TryKill: {ex.Message}");
        }
    }

    /// <summary>
    /// Looks for an sd-cli next to a llama-server, and on PATH.
    ///
    /// Worth doing because the two are almost always installed together - both are ggml
    /// projects, and the release zips get unpacked side by side - so the path the user
    /// already gave us for llama-server is the best guess available.
    /// </summary>
    public static string TryDiscover(string? llamaServerPath)
    {
        var candidateDirs = new List<string>();

        if (!string.IsNullOrWhiteSpace(llamaServerPath))
        {
            var dir = Path.GetDirectoryName(llamaServerPath);
            if (!string.IsNullOrEmpty(dir))
            {
                candidateDirs.Add(dir);

                var parent = Path.GetDirectoryName(dir);
                if (!string.IsNullOrEmpty(parent))
                {
                    candidateDirs.Add(parent);
                    candidateDirs.Add(Path.Combine(parent, "bin"));
                }
            }
        }

        var pathVariable = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        candidateDirs.AddRange(pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));

        var suffixes = OperatingSystem.IsWindows() ? new[] { ".exe" } : new[] { string.Empty };

        foreach (var dir in candidateDirs)
        {
            foreach (var name in KnownExecutableNames)
            {
                foreach (var suffix in suffixes)
                {
                    try
                    {
                        var candidate = Path.Combine(dir, name + suffix);
                        if (File.Exists(candidate))
                        {
                            AutomatonDebug.LogInfo($"SdCliCapabilities.TryDiscover: found '{candidate}'");
                            return candidate;
                        }
                    }
                    catch (ArgumentException)
                    {
                        // A malformed PATH entry. Skip it.
                    }
                }
            }
        }

        return string.Empty;
    }
}

/// <summary>Shared process-environment handling for the stable-diffusion.cpp binaries.</summary>
public static class SdProcessEnvironment
{
    /// <summary>
    /// Puts the CUDA bin directory on PATH for a child process.
    ///
    /// The same problem <see cref="LlamaServerLauncher"/> solves, for the same reason: a
    /// GUI-launched process does not inherit the developer shell's PATH, so the CUDA DLLs
    /// are not found and the binary silently falls back to CPU - which for a 14B video
    /// model is the difference between minutes and hours.
    /// </summary>
    public static void ApplyCudaBin(ProcessStartInfo startInfo, string? cudaBin)
    {
        if (string.IsNullOrWhiteSpace(cudaBin) || !Directory.Exists(cudaBin))
        {
            return;
        }

        var existing = startInfo.Environment.TryGetValue("PATH", out var path)
            ? path ?? string.Empty
            : Environment.GetEnvironmentVariable("PATH") ?? string.Empty;

        startInfo.Environment["PATH"] = cudaBin + Path.PathSeparator + existing;
    }
}
