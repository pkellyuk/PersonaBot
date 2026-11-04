using System.Diagnostics;
using System.Text;

namespace Automaton.Cli.Services;

internal sealed record CliReviewContent(string? Text, string? Omission = null);
internal sealed record CliReviewBaseline(string Root, string Head, Dictionary<string, CliReviewContent> Existing, Dictionary<string, string> Metadata, DateTimeOffset Started);
internal sealed record CliReviewFile(string Path, string Origin, string Status, string Details);
internal sealed record CliReviewResult(string Root, string Scope, IReadOnlyList<CliReviewFile> Files, string Notice, bool Complete);

/// <summary>Read-only Git inspection. Snapshots are observations, never attribution or rollback instructions.</summary>
internal sealed class CliChangeReview
{
    internal const int MaximumFiles = 512, MaximumTextBytes = 65536, MaximumSnapshotBytes = 8 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private volatile CliReviewResult? _latest;
    internal CliReviewResult? Latest => _latest;
    internal void Starting(string directory) => _latest = new(directory, "Latest local turn", [], "The current local turn has not finished. Review becomes available after its owned work drains.", false);

    internal async Task<CliReviewBaseline> CaptureAsync(string directory, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(TimeSpan.FromSeconds(20));
        token = deadline.Token;
        var root = Path.GetFullPath((await Git(directory, token, "rev-parse", "--show-toplevel")).TrimEnd('\r', '\n'));
        var head = (await Git(root, token, "rev-parse", "--verify", "HEAD")).Trim();
        var state = await State(root, head, token);
        var existing = new Dictionary<string, CliReviewContent>(StringComparer.Ordinal);
        var remaining = MaximumSnapshotBytes;
        foreach (var path in state.Paths)
        {
            var content = await ReadFile(root, path, remaining, token);
            remaining -= content.Text == null ? 0 : Utf8.GetByteCount(content.Text);
            existing.Add(path, content);
        }
        if (head != (await Git(root, token, "rev-parse", "--verify", "HEAD")).Trim()) throw new IOException("HEAD changed during review capture. Start another turn for a fresh baseline.");
        return new(root, head, existing, state.Metadata, DateTimeOffset.UtcNow);
    }

    internal async Task<CliReviewResult> ReviewAsync(CliReviewBaseline baseline, bool workingTree, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(TimeSpan.FromSeconds(30));
        token = deadline.Token;
        var scope = workingTree ? "Working tree against HEAD" : "Changes observed during latest local turn";
        if (baseline.Head != (await Git(baseline.Root, token, "rev-parse", "--verify", "HEAD")).Trim())
            return new(baseline.Root, scope, [], "HEAD changed. This baseline cannot distinguish turn changes. Refresh the working-tree view or start another local turn.", false);
        var state = await State(baseline.Root, baseline.Head, token);
        var paths = state.Paths.Union(baseline.Existing.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (paths.Length > MaximumFiles) throw new IOException($"Review exceeds {MaximumFiles} paths. Narrow the repository changes before reviewing.");
        var files = new List<CliReviewFile>(); var remaining = MaximumSnapshotBytes; var patchRemaining = MaximumSnapshotBytes; var complete = true;
        foreach (var path in paths)
        {
            var after = await ReadFile(baseline.Root, path, remaining, token);
            remaining -= after.Text == null ? 0 : Utf8.GetByteCount(after.Text);
            var preExisting = baseline.Existing.TryGetValue(path, out var saved);
            var before = workingTree || !preExisting ? await HeadFile(baseline.Root, baseline.Head, path, token) : saved!;
            if (before.Omission != null || after.Omission != null)
            {
                complete = false;
                files.Add(new(path, preExisting ? "Pre-existing changes" : "Clean/unlisted at turn start", "not compared",
                    $"{path}\n\nContent was not compared.\nBefore: {before.Omission ?? (before.Text == null ? "absent" : "text available")}\nAfter: {after.Omission ?? (after.Text == null ? "absent" : "text available")}\nNo patch or claim of unchanged content is available."));
                continue;
            }
            if (Normalize(before.Text) == Normalize(after.Text))
            {
                var oldMetadata = workingTree ? null : baseline.Metadata.GetValueOrDefault(path);
                var newMetadata = state.Metadata.GetValueOrDefault(path);
                if (oldMetadata != newMetadata)
                    files.Add(new(path, preExisting ? "Pre-existing path" : "Clean/unlisted at turn start", "metadata/index",
                        "Text is unchanged after CRLF/LF normalization. Git reports a metadata/index change.\n" +
                        "Raw columns: old mode, new mode, old object, new object, status; zero objects represent unstaged content.\n" +
                        $"Before: {oldMetadata ?? "HEAD / absent"}\nAfter: {newMetadata ?? "HEAD / absent"}"));
                continue;
            }
            var status = before.Text == null ? "added" : after.Text == null ? "deleted" : "modified";
            var origin = workingTree ? preExisting ? "Present at review capture" : "Working tree" : preExisting ? "Pre-existing edits; changed again" : "Clean/unlisted at turn start";
            var patch = Unified(path, before.Text, after.Text);
            if (patch.Length > patchRemaining)
            {
                complete = false;
                files.Add(new(path, origin, "not compared", "Diff omitted: review's 8 Mi-character patch allowance was reached."));
            }
            else { patchRemaining -= patch.Length; files.Add(new(path, origin, status, patch)); }
        }
        if (baseline.Head != (await Git(baseline.Root, token, "rev-parse", "--verify", "HEAD")).Trim())
            return new(baseline.Root, scope, [], "HEAD changed while reviewing. Refresh for a new observation.", false);
        var notice = $"Baseline HEAD: {baseline.Head}. Capture completed: {baseline.Started:O}. " +
            "Combined staged and unstaged files, plus non-ignored untracked files. Renames appear as add/delete. CRLF/LF-only text differences are normalized; Git metadata/index changes are shown separately. " +
            "Read-only observation: concurrent editors/background jobs may also change files; this is not proof of model authorship. Ignored paths are outside the baseline. No staging, undo, commit or checkout is performed. " +
            "External diff/textconv and clean/process filters are disabled during inspection; filtered files are compared as local content. " +
            (workingTree ? "" : $"{baseline.Existing.Count} paths already had changes at turn start; unchanged pre-existing edits are omitted from this view. ") +
            (complete ? "" : "Review is incomplete: some content could not be compared. ");
        return new(baseline.Root, scope, files, notice, complete);
    }

    internal async Task FinishAsync(CliReviewBaseline baseline, CancellationToken token)
    {
        try { _latest = await ReviewAsync(baseline, false, token); }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        { _latest = Unavailable(baseline.Root, ex); }
    }
    internal void Failed(string directory, Exception error) => _latest = Unavailable(directory, error);
    private static CliReviewResult Unavailable(string directory, Exception error) => new(directory, "Latest local turn", [], "Change review unavailable: " + error.Message, false);

    private sealed record GitState(string[] Paths, Dictionary<string, string> Metadata);
    private static async Task<GitState> State(string root, string head, CancellationToken token)
    {
        // A normal Git diff may execute clean/process filters while inspecting working files.
        // Disable every configured filter before that command, as well as diff/textconv drivers.
        var keys = (await Git(root, token, "config", "--null", "--name-only", "--list")).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var filters = keys.Where(key => key.StartsWith("filter.", StringComparison.OrdinalIgnoreCase) && key.LastIndexOf('.') > 7)
            .Select(key => key[7..key.LastIndexOf('.')]).Distinct(StringComparer.Ordinal).ToArray();
        if (filters.Length > 32 || filters.Any(name => name.Length > 128)) throw new IOException("Review cannot disable more than 32 Git filters or filter names longer than 128 characters.");
        var disable = filters.SelectMany(name => new[] { "-c", $"filter.{name}.clean=", "-c", $"filter.{name}.smudge=", "-c", $"filter.{name}.process=", "-c", $"filter.{name}.required=false" });
        var changed = await Git(root, token, disable.Concat(["diff", "--no-color", "--no-ext-diff", "--no-textconv", "--no-renames", "--raw", "--no-abbrev", "-z", head, "--"]).ToArray());
        var untracked = await Git(root, token, "ls-files", "--others", "--exclude-standard", "-z");
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        var fields = changed.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length % 2 != 0) throw new IOException("Git returned an incomplete review path record.");
        for (var i = 0; i < fields.Length; i += 2)
        {
            if (!fields[i].StartsWith(':')) throw new IOException("Git returned an unsupported review record.");
            metadata.Add(fields[i + 1], fields[i][1..]);
        }
        foreach (var path in untracked.Split('\0', StringSplitOptions.RemoveEmptyEntries)) metadata.TryAdd(path, "untracked");
        var paths = metadata.Keys.Order(StringComparer.Ordinal).ToArray();
        if (paths.Length > MaximumFiles) throw new IOException($"Review exceeds {MaximumFiles} changed/untracked paths.");
        return new(paths, metadata);
    }

    private static async Task<CliReviewContent> HeadFile(string root, string head, string path, CancellationToken token)
    {
        var entry = await Git(root, token, "ls-tree", "-z", head, "--", path);
        if (entry.Length == 0) return new(null);
        var tab = entry.IndexOf('\t');
        if (tab < 0) return new(null, "Unrecognized Git tree entry.");
        var fields = entry[..tab].Split(' ');
        if (fields.Length != 3 || fields[0] is not ("100644" or "100755")) return new(null, "Symlink, submodule or non-file entry.");
        var sizeText = await Git(root, token, "cat-file", "-s", fields[2]);
        if (!long.TryParse(sizeText.Trim(), out var size) || size > MaximumTextBytes) return new(null, "HEAD file exceeds the 64 KiB text limit.");
        var text = await Git(root, token, "cat-file", "blob", fields[2]);
        return text.Contains('\0') || text.Contains('\uFFFD') ? new(null, "Binary or non-UTF-8 HEAD content.") : new(text);
    }

    private static async Task<CliReviewContent> ReadFile(string root, string path, int remaining, CancellationToken token)
    {
        try
        {
            var absolute = Path.GetFullPath(Path.Combine(root, path));
            var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
            if (!absolute.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return new(null, "Path escapes repository.");
            for (var current = absolute; !string.Equals(Path.TrimEndingDirectorySeparator(current), Path.TrimEndingDirectorySeparator(root), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal); current = Path.GetDirectoryName(current)!)
            {
                try { if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return new(null, "Symlink/reparse path is not followed."); }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
            if (Directory.Exists(absolute)) return new(null, "Directory/submodule content is not compared.");
            await using var stream = new FileStream(absolute, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, true);
            if (stream.Length > MaximumTextBytes) return new(null, "Working file exceeds the 64 KiB text limit.");
            if (stream.Length > remaining) return new(null, "Review's 8 MiB retained-text allowance was reached.");
            var bytes = new byte[MaximumTextBytes + 1]; var count = 0;
            while (count < bytes.Length)
            {
                var read = await stream.ReadAsync(bytes.AsMemory(count), token); if (read == 0) break; count += read;
            }
            if (count > MaximumTextBytes || count > remaining) return new(null, "File grew beyond the review text allowance.");
            var text = Utf8.GetString(bytes, 0, count);
            return text.Contains('\0') ? new(null, "Binary working content.") : new(text);
        }
        catch (FileNotFoundException) { return new(null); }
        catch (DirectoryNotFoundException) { return new(null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException or ArgumentException)
        { return new(null, "Unreadable/unsupported file: " + ex.Message); }
    }

    private static string? Normalize(string? text) => text?.Replace("\r\n", "\n");
    internal static string Unified(string path, string? before, string? after)
    {
        // One exact hunk with shared prefix/suffix context; linear work and bounded source text.
        static string[] Lines(string? text)
        {
            if (string.IsNullOrEmpty(text)) return [];
            var lines = Normalize(text)!.Split('\n');
            return lines.Select((line, index) => index < lines.Length - 1 ? line + "\n" : line).Where(line => line.Length != 0).ToArray();
        }
        var a = Lines(before); var b = Lines(after); var prefix = 0; var suffix = 0;
        while (prefix < Math.Min(a.Length, b.Length) && a[prefix] == b[prefix]) prefix++;
        while (suffix < Math.Min(a.Length, b.Length) - prefix && a[^(suffix + 1)] == b[^(suffix + 1)]) suffix++;
        var start = Math.Max(0, prefix - 3); var aEnd = Math.Min(a.Length, a.Length - suffix + 3); var bEnd = Math.Min(b.Length, b.Length - suffix + 3);
        var result = new StringBuilder($"--- {(before == null ? "/dev/null" : "a/" + path)}\n+++ {(after == null ? "/dev/null" : "b/" + path)}\n@@ -{(a.Length == 0 ? 0 : start + 1)},{aEnd - start} +{(b.Length == 0 ? 0 : start + 1)},{bEnd - start} @@\n");
        void Append(char kind, string line)
        {
            result.Append(kind).Append(line.TrimEnd('\n')).Append('\n');
            if (!line.EndsWith('\n')) result.Append("\\ No newline at end of file\n");
        }
        for (var i = start; i < prefix; i++) Append(' ', a[i]);
        for (var i = prefix; i < a.Length - suffix; i++) Append('-', a[i]);
        for (var i = prefix; i < b.Length - suffix; i++) Append('+', b[i]);
        for (var i = a.Length - suffix; i < aEnd; i++) Append(' ', a[i]);
        return result.ToString();
    }

    private static async Task<string> Git(string directory, CancellationToken token, params string[] arguments)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) throw new IOException("A local existing working folder is required.");
        var start = new ProcessStartInfo("git") { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["GIT_OPTIONAL_LOCKS"] = "0"; start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var variable in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_COMMON_DIR", "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES" }) start.Environment.Remove(variable);
        foreach (var arg in new[] { "--no-pager", "--literal-pathspecs", "-c", "core.fsmonitor=false" }.Concat(arguments)) start.ArgumentList.Add(arg);
        await using var process = CliOwnedProcess.Start(start, token, preserveUtf8Preamble: true);
        await process.Completion.WaitAsync(token);
        if (process.Stdout.Truncated || process.Stderr.Truncated) throw new IOException("Git review output exceeded 65,536 characters; no partial result was accepted.");
        if (process.ExitCode != 0) throw new IOException("Git inspection failed: " + process.Stderr.Text.Trim());
        return process.Stdout.Text;
    }
}
