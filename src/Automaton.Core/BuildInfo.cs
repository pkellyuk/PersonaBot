using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Automaton.Core.Services;

namespace Automaton.Core;

/// <summary>
/// What this build is. Automaton has no version numbers: a build is named by the
/// commit it came from and that commit's date, e.g. <c>a8df8d3-2026-11-05</c>.
/// </summary>
/// <remarks>
/// The repository's <c>Directory.Build.targets</c> stamps every assembly from git
/// at build time; this only reads the stamp back. It reads the assembly this
/// class is compiled into, which is Automaton.Core for most apps and the app
/// itself where Core sources are linked in (AndroidHelper). Every Automaton
/// assembly in one build carries the same stamp.
/// </remarks>
public static class BuildInfo
{
    /// <summary>Value used when a build was made without git, e.g. from a source copy.</summary>
    public const string Unknown = "unknown";

    /// <summary>Short commit and commit date, e.g. "a8df8d3-2026-11-05". The one string to show or send.</summary>
    public static string Id { get; }

    /// <summary>Full 40-character commit sha, or <see cref="Unknown"/>.</summary>
    public static string Commit { get; }

    /// <summary>Commit date as yyyy-MM-dd, or <see cref="Unknown"/>.</summary>
    public static string CommitDate { get; }

    /// <summary>"commit a8df8d3afe49… of 2026-11-05": for tooltips and diagnostics.</summary>
    public static string Detail => Commit == Unknown
        ? "built without git: commit unknown"
        : $"commit {Commit} of {CommitDate}";

    static BuildInfo()
    {
        var assembly = typeof(BuildInfo).Assembly;
        AutomatonDebug.LogInfo($"[BUILDINFO] Reading build stamp: entry assembly={assembly.GetName().Name}");

        var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Where(attribute => !string.IsNullOrWhiteSpace(attribute.Key))
            .GroupBy(attribute => attribute.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Value, StringComparer.Ordinal);

        Id = Read(metadata, "AutomatonBuildId");
        Commit = Read(metadata, "AutomatonCommit");
        CommitDate = Read(metadata, "AutomatonCommitDate");

        if (Id == Unknown)
        {
            AutomatonDebug.LogWarning($"[BUILDINFO] {assembly.GetName().Name} carries no build stamp; reporting '{Unknown}'");
        }

        AutomatonDebug.LogInfo($"[BUILDINFO] Exit: id={Id} commit={Commit} date={CommitDate}");
    }

    private static string Read(IReadOnlyDictionary<string, string?> metadata, string key)
    {
        if (!metadata.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
        {
            AutomatonDebug.LogWarning($"[BUILDINFO] Assembly metadata '{key}' is missing");
            return Unknown;
        }

        return value.Trim();
    }
}
