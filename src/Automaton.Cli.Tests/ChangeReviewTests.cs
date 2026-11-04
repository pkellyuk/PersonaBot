using System.Diagnostics;
using System.Text;
using Automaton.Cli.Services;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class ChangeReviewTests : IDisposable
{
    private readonly string _root = Path.Combine(CliTestEnvironment.HomeDirectory, "review-" + Guid.NewGuid().ToString("N"));
    private readonly CliChangeReview _review = new();
    public ChangeReviewTests() { Directory.CreateDirectory(_root); Git("init", "--quiet"); Git("config", "core.autocrlf", "false"); }
    public void Dispose()
    {
        Assert.StartsWith(Path.GetFullPath(CliTestEnvironment.HomeDirectory) + Path.DirectorySeparatorChar, Path.GetFullPath(_root), StringComparison.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(_root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            File.SetAttributes(file, FileAttributes.Normal); // Git objects are read-only on Windows.
        Directory.Delete(_root, true);
    }
    private void Write(string path, string text) => File.WriteAllText(Path.Combine(_root, path), text, new UTF8Encoding(false));
    private void Commit() { Git("add", "--all"); Git("-c", "user.name=CLI fixture", "-c", "user.email=fixture@example.invalid", "commit", "--quiet", "-m", "fixture"); }
    private string Git(params string[] arguments) => Execute(_root, "git", arguments);
    internal static string Execute(string directory, string executable, params string[] arguments)
    {
        var start = new ProcessStartInfo(executable) { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["GIT_OPTIONAL_LOCKS"] = "0"; start.Environment["GIT_CONFIG_NOSYSTEM"] = "1"; start.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(directory, "missing-global-config");
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!; var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(15000)) { process.Kill(true); process.WaitForExit(); throw new TimeoutException("Fixture process timed out."); }
        var text = output.GetAwaiter().GetResult(); Assert.True(process.ExitCode == 0, error.GetAwaiter().GetResult()); return text;
    }

    [Fact]
    public async Task Turn_diff_preserves_preexisting_staged_and_untracked_edits_and_never_changes_the_index()
    {
        Write("edited.txt", "original\n"); Write("deleted.txt", "keep\n"); Commit();
        Write("edited.txt", "user edit\n"); Git("add", "edited.txt"); Write("personal.txt", "private notes\n");
        var indexBefore = Git("write-tree"); var indexBytes = await File.ReadAllBytesAsync(Path.Combine(_root, ".git", "index")); var configBytes = await File.ReadAllBytesAsync(Path.Combine(_root, ".git", "config")); var baseline = await _review.CaptureAsync(_root, default);
        Write("edited.txt", "user edit\nnew observation\n"); Write("new.txt", "new file\n"); File.Delete(Path.Combine(_root, "deleted.txt"));
        await _review.FinishAsync(baseline, default); var result = _review.Latest!;
        Assert.True(result.Complete); Assert.Equal(3, result.Files.Count);
        var edited = Assert.Single(result.Files, file => file.Path == "edited.txt");
        Assert.Contains("Pre-existing", edited.Origin); Assert.Contains("+new observation", edited.Details); Assert.DoesNotContain("-original", edited.Details);
        Assert.Equal("deleted", Assert.Single(result.Files, file => file.Path == "deleted.txt").Status);
        Assert.Equal("added", Assert.Single(result.Files, file => file.Path == "new.txt").Status);
        Assert.DoesNotContain(result.Files, file => file.Path == "personal.txt");
        var all = await _review.ReviewAsync(baseline, true, default);
        Assert.Contains(all.Files, file => file.Path == "personal.txt"); Assert.Contains("-original", Assert.Single(all.Files, file => file.Path == "edited.txt").Details);
        Assert.Equal(indexBytes, await File.ReadAllBytesAsync(Path.Combine(_root, ".git", "index"))); Assert.Equal(configBytes, await File.ReadAllBytesAsync(Path.Combine(_root, ".git", "config")));
        Assert.Equal(indexBefore, Git("write-tree")); Assert.Equal("private notes\n", File.ReadAllText(Path.Combine(_root, "personal.txt")));
    }

    [Fact]
    public async Task Unchanged_dirty_files_and_restored_preexisting_deletions_are_distinguished_from_HEAD()
    {
        Write("dirty.txt", "base\n"); Write("restore.txt", "restore\n"); Commit(); Write("dirty.txt", "user\n"); File.Delete(Path.Combine(_root, "restore.txt"));
        var baseline = await _review.CaptureAsync(_root, default); Assert.Empty((await _review.ReviewAsync(baseline, false, default)).Files);
        Write("restore.txt", "restore\n");
        var result = await _review.ReviewAsync(baseline, false, default); var file = Assert.Single(result.Files);
        Assert.Equal("restore.txt", file.Path); Assert.Equal("added", file.Status); Assert.Contains("Pre-existing", file.Origin);
        Assert.DoesNotContain((await _review.ReviewAsync(baseline, true, default)).Files, item => item.Path == "restore.txt");
    }

    [Fact]
    public async Task HEAD_movement_invalidates_turn_comparison_instead_of_returning_a_false_clean_result()
    {
        Write("file", "a"); Commit(); var baseline = await _review.CaptureAsync(_root, default); Write("file", "b"); Commit();
        var result = await _review.ReviewAsync(baseline, false, default); Assert.False(result.Complete); Assert.Empty(result.Files); Assert.Contains("HEAD changed", result.Notice);
    }

    [Fact]
    public async Task Staging_and_executable_mode_changes_are_visible_even_when_file_text_is_identical()
    {
        Write("file", "original\n"); Commit(); Write("file", "edited\n"); var baseline = await _review.CaptureAsync(_root, default);
        Git("add", "file"); var staging = Assert.Single((await _review.ReviewAsync(baseline, false, default)).Files);
        Assert.Equal("metadata/index", staging.Status); Assert.Contains("Raw columns", staging.Details);
        Git("config", "core.filemode", "false"); baseline = await _review.CaptureAsync(_root, default); Git("update-index", "--chmod=+x", "file");
        var mode = Assert.Single((await _review.ReviewAsync(baseline, false, default)).Files); Assert.Equal("metadata/index", mode.Status); Assert.Contains("100755", mode.Details);
    }

    [Fact]
    public async Task Aggregate_snapshot_text_is_bounded_with_explicit_omissions()
    {
        Write("marker", "x"); Commit(); for (var i = 0; i < 130; i++) Write("untracked-" + i.ToString("D3"), new string('x', CliChangeReview.MaximumTextBytes));
        var baseline = await _review.CaptureAsync(_root, default);
        Assert.True(baseline.Existing.Values.Sum(value => value.Text?.Length ?? 0) <= CliChangeReview.MaximumSnapshotBytes);
        Assert.Contains(baseline.Existing.Values, value => value.Omission?.Contains("8 MiB") == true);
    }

    [Theory]
    [InlineData("--format", "jsonl")]
    [InlineData("--cwd")]
    [InlineData("--format", "json", "--format", "text")]
    [InlineData("--unknown", "value")]
    [InlineData("unexpected")]
    public void Review_parser_rejects_unknown_missing_duplicate_or_unsupported_options(params string[] options)
        => Assert.Throws<ArgumentException>(() => CliCommandLine.Parse(["review", .. options]));

    [Fact]
    public void Review_help_and_completions_expose_the_command_without_starting_an_application()
    {
        Assert.Equal("help", CliCommandLine.Parse(["review", "--help"]).Command);
        var options = CliCommandLine.Parse(["review", "--cwd", "folder with spaces", "--format", "json"]);
        Assert.Equal("folder with spaces", options.Review!.Cwd); Assert.Equal("json", options.Format);
        foreach (var shell in new[] { "bash", "powershell", "zsh" }) Assert.Contains("review", CliCommandLine.Completion(shell));
    }

    [Fact]
    public async Task Nested_working_folder_and_literal_pathspec_characters_are_supported()
    {
        Directory.CreateDirectory(Path.Combine(_root, "nested")); Write("[literal].txt", "before"); Write("marker", "x"); Commit();
        var baseline = await _review.CaptureAsync(Path.Combine(_root, "nested"), default); Write("[literal].txt", "after");
        var result = await _review.ReviewAsync(baseline, false, default); Assert.Equal(_root, result.Root, ignoreCase: OperatingSystem.IsWindows());
        Assert.Equal("[literal].txt", Assert.Single(result.Files).Path); Assert.Contains("-before", result.Files[0].Details);
    }

    [Theory]
    [InlineData("binary")]
    [InlineData("invalid-utf8")]
    [InlineData("large")]
    public async Task Unsupported_content_is_explicitly_incomplete_with_no_fabricated_patch(string kind)
    {
        Write("marker", "a"); Commit(); var baseline = await _review.CaptureAsync(_root, default);
        var bytes = kind == "large" ? new byte[CliChangeReview.MaximumTextBytes + 1] : kind == "binary" ? new byte[] { 65, 0, 66 } : new byte[] { 0xC3, 0x28 };
        await File.WriteAllBytesAsync(Path.Combine(_root, "unsupported"), bytes);
        var result = await _review.ReviewAsync(baseline, false, default); Assert.False(result.Complete); var file = Assert.Single(result.Files);
        Assert.Equal("not compared", file.Status); Assert.DoesNotContain("@@", file.Details); Assert.Contains("incomplete", result.Notice);
    }

    [Fact]
    public async Task UTF8_preamble_is_preserved_in_the_HEAD_baseline()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "bom.txt"), "before\n", new UTF8Encoding(true)); Commit();
        var baseline = await _review.CaptureAsync(_root, default); await File.WriteAllTextAsync(Path.Combine(_root, "bom.txt"), "after\n", new UTF8Encoding(true));
        var result = await _review.ReviewAsync(baseline, false, default); var file = Assert.Single(result.Files);
        Assert.Contains("-\uFEFFbefore", file.Details); Assert.Contains("+\uFEFFafter", file.Details);
    }

    [Fact]
    public async Task Ignored_paths_are_not_read_or_offered_for_review()
    {
        Write(".gitignore", "ignored/\n"); Commit(); Directory.CreateDirectory(Path.Combine(_root, "ignored")); Write("ignored/secret", "DO NOT INCLUDE");
        var baseline = await _review.CaptureAsync(_root, default); Assert.Empty(baseline.Existing);
        Assert.Empty((await _review.ReviewAsync(baseline, true, default)).Files);
    }

    [Theory]
    [InlineData("clean")]
    [InlineData("process")]
    public async Task Inspection_disables_configured_effectful_Git_filters_and_external_diff_drivers(string filter)
    {
        Write(".gitattributes", "*.txt filter=fixture\n"); Write("file.txt", "before\n"); Commit();
        Git("config", "filter.fixture." + filter, "echo INVOKED > invoked; exit 1"); Git("config", "filter.fixture.required", "true");
        Git("config", "diff.external", "echo DIFF_INVOKED > invoked; exit 1"); Write("file.txt", "after\n");
        var baseline = await _review.CaptureAsync(_root, default); var result = await _review.ReviewAsync(baseline, true, default);
        Assert.True(result.Complete); Assert.Contains("+after", Assert.Single(result.Files).Details); Assert.False(File.Exists(Path.Combine(_root, "invoked")));
    }

    [Fact]
    public async Task Junction_or_symlink_paths_cannot_read_outside_the_repository()
    {
        Write("marker", "x"); Commit(); var outside = Path.Combine(CliTestEnvironment.HomeDirectory, "outside-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(outside);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(outside, "secret"), "OUTSIDE SECRET"); var link = Path.Combine(_root, "linked");
            if (OperatingSystem.IsWindows()) Execute(_root, "powershell.exe", "-NoProfile", "-NonInteractive", "-Command", $"New-Item -ItemType Junction -Path '{link.Replace("'", "''")}' -Value '{outside.Replace("'", "''")}' | Out-Null");
            else Directory.CreateSymbolicLink(link, outside);
            var baseline = await _review.CaptureAsync(_root, default); var result = await _review.ReviewAsync(baseline, true, default);
            Assert.False(result.Complete); Assert.All(result.Files, file => Assert.DoesNotContain("OUTSIDE SECRET", file.Details));
            Directory.Delete(link);
        }
        finally { Directory.Delete(outside, true); }
    }

    [Fact]
    public async Task Missing_repository_and_unborn_HEAD_fail_without_creating_configuration_or_commits()
    {
        await Assert.ThrowsAsync<IOException>(() => _review.CaptureAsync(_root, default));
        // A separate directory outside this repository is needed for the non-repository case.
        var missing = Path.Combine(CliTestEnvironment.HomeDirectory, "plain-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(missing);
        try { await Assert.ThrowsAsync<IOException>(() => _review.CaptureAsync(missing, default)); Assert.Empty(Directory.GetFileSystemEntries(missing)); }
        finally { Directory.Delete(missing); }
    }

    [Fact]
    public async Task Path_count_limit_refuses_partial_baselines_and_pre_cancelled_capture_starts_no_Git_work()
    {
        Write("marker", "x"); Commit(); for (var i = 0; i <= CliChangeReview.MaximumFiles; i++) Write("untracked-" + i, "x");
        var error = await Assert.ThrowsAsync<IOException>(() => _review.CaptureAsync(_root, default)); Assert.Contains("512", error.Message);
        using var stop = new CancellationTokenSource(); stop.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _review.CaptureAsync(_root, stop.Token));
    }

    [Theory]
    [InlineData(null, "a\n", "+a\n")]
    [InlineData("a\n", null, "-a\n")]
    [InlineData("a", "a\n", "\\ No newline at end of file")]
    [InlineData("a\n", "a", "\\ No newline at end of file")]
    [InlineData("a\nb\nc\n", "a\nB\nc\n", "-b\n+B\n")]
    public void Unified_preview_handles_creation_deletion_and_final_newlines(string? before, string? after, string expected)
        => Assert.Contains(expected, CliChangeReview.Unified("file", before, after));
}
