using Automaton.Core.ModelStudio;

// Focused check for the Model Studio port. These are the rules the port had to preserve
// exactly, because the same config.json and the same model folders are read by the Python
// launcher and the WinUI app: a model list or a command line that differs from theirs is a
// regression even when it looks reasonable on its own.

var failures = new List<string>();

CheckSplitPartsCollapseIntoOneModel();
CheckMmprojIsNotOfferedAsAModel();
CheckProviderComesFromTheFirstFolderUnderTheRoot();
CheckMissingRootIsEmptyRatherThanAThrow();
CheckMmprojResolution();
CheckCommandUsesDashMByDefault();
CheckPositionalModelSkipsDashM();
CheckZeroThreadsAreOmitted();
CheckExplicitMmprojWinsOverExtraArgs();
CheckExtraArgsSplitting();
CheckRepoIdExtraction();
CheckGgufGroupingAndSizes();
CheckSizeFormatting();

if (failures.Count == 0)
{
    Console.WriteLine("PASS: Model Studio scanning, command building and Hugging Face grouping checks passed.");
    return 0;
}

foreach (var failure in failures)
{
    Console.WriteLine($"FAIL: {failure}");
}

return 1;

// ------------------------------------------------------------------ model scanning

// The reason the scanner groups at all: a three-part model is one thing to launch.
void CheckSplitPartsCollapseIntoOneModel()
{
    using var root = new TempModelRoot();
    root.AddModel("unsloth_Qwen3-27B", "Qwen3-27B-Q4_K_M-00001-of-00003.gguf", 100);
    root.AddModel("unsloth_Qwen3-27B", "Qwen3-27B-Q4_K_M-00002-of-00003.gguf", 100);
    root.AddModel("unsloth_Qwen3-27B", "Qwen3-27B-Q4_K_M-00003-of-00003.gguf", 50);

    var models = new ModelScanner().ScanModels(root.Path);

    Expect(models.Count == 1, $"scan: expected one grouped model, got {models.Count}");

    if (models.Count != 1)
    {
        return;
    }

    var model = models[0];
    Expect(model.FilesCount == 3, $"scan: expected three parts, got {model.FilesCount}");
    Expect(model.TotalSize == 250, $"scan: expected the parts' sizes summed to 250, got {model.TotalSize}");
    Expect(model.Quant == "Q4_K_M", $"scan: expected quant 'Q4_K_M', got '{model.Quant}'");
    Expect(model.Model == "Qwen3-27B", $"scan: expected model 'Qwen3-27B', got '{model.Model}'");

    // The first part is what llama-server is given; a later part would fail to load.
    Expect(
        Path.GetFileName(model.PrimaryPath) == "Qwen3-27B-Q4_K_M-00001-of-00003.gguf",
        $"scan: expected the first part to be primary, got '{Path.GetFileName(model.PrimaryPath)}'");
}

// An mmproj is a companion, not something -m can load.
void CheckMmprojIsNotOfferedAsAModel()
{
    using var root = new TempModelRoot();
    root.AddModel("repo", "Gemma-27B-Q4_K_M.gguf", 10);
    root.AddModel("repo", "mmproj-F16.gguf", 5);

    var models = new ModelScanner().ScanModels(root.Path);

    Expect(models.Count == 1, $"scan: expected the mmproj to be excluded, got {models.Count} model(s)");
    Expect(
        models.Count == 0 || !models[0].BaseName.Contains("mmproj", StringComparison.OrdinalIgnoreCase),
        "scan: an mmproj was listed as a model");
}

void CheckProviderComesFromTheFirstFolderUnderTheRoot()
{
    using var root = new TempModelRoot();
    root.AddModel(Path.Combine("unsloth_Qwen", "nested"), "Qwen-Q4_K_M.gguf", 10);

    var models = new ModelScanner().ScanModels(root.Path);

    Expect(
        models.Count == 1 && models[0].Provider == "unsloth_Qwen",
        $"scan: expected provider 'unsloth_Qwen', got '{(models.Count > 0 ? models[0].Provider : "(none)")}'");
}

// A model root pointing at a drive that is not mounted must not take the UI down.
void CheckMissingRootIsEmptyRatherThanAThrow()
{
    var scanner = new ModelScanner();

    Expect(scanner.ScanModels(@"Z:\definitely\not\here").Count == 0, "scan: a missing root did not return empty");
    Expect(scanner.ScanModels(null).Count == 0, "scan: a null root did not return empty");
    Expect(scanner.ScanModels("   ").Count == 0, "scan: a blank root did not return empty");
}

void CheckMmprojResolution()
{
    using var root = new TempModelRoot();
    var modelDir = root.AddModel("repo", "Gemma-Q4_K_M.gguf", 10);
    root.AddModel("repo", "mmproj-F16.gguf", 5);

    var scanner = new ModelScanner();

    // Blank means auto-discover the companion beside the model.
    Expect(
        Path.GetFileName(scanner.ResolveMmproj(modelDir, "")) == "mmproj-F16.gguf",
        "mmproj: an empty setting did not auto-discover the companion file");

    // A bare filename is relative to the model's own directory, not the working directory.
    var relative = scanner.ResolveMmproj(modelDir, "mmproj-F16.gguf");
    Expect(
        Path.IsPathRooted(relative) && relative.StartsWith(modelDir, StringComparison.OrdinalIgnoreCase),
        $"mmproj: a relative path was not resolved against the model directory, got '{relative}'");

    // An absolute path is taken as given.
    Expect(
        scanner.ResolveMmproj(modelDir, @"D:\elsewhere\other.gguf") == @"D:\elsewhere\other.gguf",
        "mmproj: an absolute path was rewritten");
}

// ---------------------------------------------------------------- command building

void CheckCommandUsesDashMByDefault()
{
    var args = BuildArgs(new ModelStudioConfig { Port = 8080, Context = 4096 }, @"C:\models\m.gguf");

    Expect(args.Count >= 2 && args[0] == "-m" && args[1] == @"C:\models\m.gguf",
        $"command: expected to start with -m and the model, got '{string.Join(' ', args.Take(2))}'");
    Expect(Follows(args, "--port", "8080"), "command: the port was not passed");
    Expect(Follows(args, "-c", "4096"), "command: the context was not passed");
}

// Some servers take the model positionally and do not parse -m at all.
void CheckPositionalModelSkipsDashM()
{
    var args = BuildArgs(new ModelStudioConfig { ModelPositional = true }, @"C:\models\m.gguf");

    Expect(args.Count > 0 && args[0] == @"C:\models\m.gguf",
        "command: the positional model was not first");
    Expect(!args.Contains("-m"), "command: -m was still passed for a positional model");
}

// Zero means "let llama-server choose", so the flag must not appear at all.
void CheckZeroThreadsAreOmitted()
{
    var zero = BuildArgs(new ModelStudioConfig { Threads = 0, ThreadsBatch = 0 }, @"C:\models\m.gguf");
    Expect(!zero.Contains("-t") && !zero.Contains("-tb"), "command: zero threads were passed as flags");

    var set = BuildArgs(new ModelStudioConfig { Threads = 8, ThreadsBatch = 16 }, @"C:\models\m.gguf");
    Expect(Follows(set, "-t", "8") && Follows(set, "-tb", "16"), "command: thread counts were not passed");
}

// A stale --mmproj in extra args would reach llama-server as a second, conflicting flag.
void CheckExplicitMmprojWinsOverExtraArgs()
{
    using var root = new TempModelRoot();
    var modelDir = root.AddModel("repo", "m-Q4.gguf", 10);
    root.AddModel("repo", "mmproj-F16.gguf", 5);

    var modelPath = Path.Combine(modelDir, "m-Q4.gguf");
    var config = new ModelStudioConfig { ExtraArgs = "--mmproj old.gguf -ngl 999" };

    var args = BuildArgs(config, modelPath);
    var mmprojCount = args.Count(a => a == "--mmproj");

    Expect(mmprojCount == 1, $"command: expected exactly one --mmproj, got {mmprojCount}");
    Expect(!args.Contains("old.gguf"), "command: the superseded mmproj value was left behind");
    Expect(args.Contains("-ngl") && args.Contains("999"), "command: unrelated extra args were dropped");
}

void CheckExtraArgsSplitting()
{
    var simple = LlamaCommandBuilder.SplitArgs("-ngl 999 --jinja");
    Expect(simple.SequenceEqual(["-ngl", "999", "--jinja"]),
        $"args: simple splitting gave [{string.Join(" | ", simple)}]");

    // A quoted path with spaces has to survive as one argument.
    var quoted = LlamaCommandBuilder.SplitArgs("--chat-template \"C:\\my models\\t.jinja\"");
    Expect(quoted.SequenceEqual(["--chat-template", @"C:\my models\t.jinja"]),
        $"args: quoted splitting gave [{string.Join(" | ", quoted)}]");

    // The real config stores extra args across lines, so newlines are separators too.
    var multiline = LlamaCommandBuilder.SplitArgs("-ngl 99\r\n--jinja\n-fit off");
    Expect(multiline.SequenceEqual(["-ngl", "99", "--jinja", "-fit", "off"]),
        $"args: multiline splitting gave [{string.Join(" | ", multiline)}]");

    // A JSON value keeps its inner quotes: the token is already open at the brace, so
    // those quotes are content rather than grouping.
    var json = LlamaCommandBuilder.SplitArgs("--chat-template-kwargs {\"reasoning_effort\":\"xhigh\"}");
    Expect(json.SequenceEqual(["--chat-template-kwargs", "{\"reasoning_effort\":\"xhigh\"}"]),
        $"args: json splitting gave [{string.Join(" | ", json)}]");

    // The same value wrapped the way llama-server's usage text suggests.
    var singleQuoted = LlamaCommandBuilder.SplitArgs("--chat-template-kwargs QQ{\"a\":\"b c\"}QQ".Replace("QQ", "" + (char)39));
    Expect(singleQuoted.SequenceEqual(["--chat-template-kwargs", "{\"a\":\"b c\"}"]),
        $"args: single-quoted splitting gave [{string.Join(" | ", singleQuoted)}]");

    // An apostrophe inside a path is content, not a quote.
    var apostrophe = LlamaCommandBuilder.SplitArgs("--chat-template C:\\AlexQQs models\\t.jinja".Replace("QQ", "" + (char)39));
    Expect(apostrophe.SequenceEqual(["--chat-template", "C:\\AlexQQs".Replace("QQ", "" + (char)39), "models\\t.jinja"]),
        $"args: apostrophe splitting gave [{string.Join(" | ", apostrophe)}]");

    // A quote right after "=" still groups, so --opt="a b" survives as one token.
    var equals = LlamaCommandBuilder.SplitArgs("--chat-template=\"C:\\my models\\t.jinja\"");
    Expect(equals.SequenceEqual(["--chat-template=C:\\my models\\t.jinja"]),
        $"args: equals-quoted splitting gave [{string.Join(" | ", equals)}]");

    Expect(LlamaCommandBuilder.SplitArgs("").Count == 0, "args: empty input produced tokens");
    Expect(LlamaCommandBuilder.SplitArgs(null).Count == 0, "args: null input produced tokens");
}

// ------------------------------------------------------------------- Hugging Face

void CheckRepoIdExtraction()
{
    Expect(HuggingFaceModelClient.ExtractRepoId("unsloth/Qwen3-27B-GGUF") == "unsloth/Qwen3-27B-GGUF",
        "repo: a bare org/name was not accepted");
    Expect(HuggingFaceModelClient.ExtractRepoId("https://huggingface.co/unsloth/Qwen3-27B-GGUF") == "unsloth/Qwen3-27B-GGUF",
        "repo: a plain URL was not parsed");
    Expect(HuggingFaceModelClient.ExtractRepoId("https://huggingface.co/unsloth/Qwen3-27B-GGUF/tree/main") == "unsloth/Qwen3-27B-GGUF",
        "repo: a URL with a trailing path was not parsed");

    // Prose is not a repo id, and guessing at one would fetch nonsense.
    Expect(HuggingFaceModelClient.ExtractRepoId("some model with spaces") == string.Empty,
        "repo: prose was accepted as a repo id");
    Expect(HuggingFaceModelClient.ExtractRepoId("") == string.Empty, "repo: empty input was accepted");
    Expect(HuggingFaceModelClient.ExtractRepoId(null) == string.Empty, "repo: null input was accepted");
}

void CheckGgufGroupingAndSizes()
{
    List<string> files =
    [
        "Qwen3-27B-Q4_K_M-00001-of-00002.gguf",
        "Qwen3-27B-Q4_K_M-00002-of-00002.gguf",
        "Qwen3-27B-Q8_0.gguf",
        "mmproj-F16.gguf"
    ];

    var sizes = new Dictionary<string, long?>
    {
        ["Qwen3-27B-Q4_K_M-00001-of-00002.gguf"] = 1000,
        ["Qwen3-27B-Q4_K_M-00002-of-00002.gguf"] = 500,
        ["Qwen3-27B-Q8_0.gguf"] = 2000,
        ["mmproj-F16.gguf"] = 50
    };

    var groups = HuggingFaceModelClient.GroupGgufFiles(files, sizes);

    Expect(groups.Count == 3, $"group: expected three selections, got {groups.Count}");

    var split = groups.FirstOrDefault(g => g.Label.StartsWith("Q4_K_M", StringComparison.Ordinal));
    Expect(split != null, "group: the split quant was not grouped");
    Expect(split?.Parts == 2, $"group: expected two parts, got {split?.Parts}");
    Expect(split?.SizeBytes == 1500, $"group: expected the parts' sizes summed to 1500, got {split?.SizeBytes}");
    Expect(split?.Label.Contains("(2 files)") == true, $"group: the part count was not labelled, got '{split?.Label}'");

    // mmproj files are listed separately, and last, because they accompany a quant.
    Expect(groups[^1].Label == "mmproj-F16.gguf", $"group: expected the mmproj last, got '{groups[^1].Label}'");

    // A repo that reports no sizes must say so rather than claiming zero bytes.
    var unknown = HuggingFaceModelClient.GroupGgufFiles(["a-Q4.gguf"], new Dictionary<string, long?> { ["a-Q4.gguf"] = null });
    Expect(unknown.Count == 1 && unknown[0].SizeBytes == null, "group: a missing size was not left unknown");
    Expect(unknown.Count == 1 && unknown[0].SizeDisplay == "Unknown", "group: an unknown size did not display as Unknown");
}

void CheckSizeFormatting()
{
    Expect(ModelSizeFormatter.HumanSize(0) == "0.0 B", $"size: got '{ModelSizeFormatter.HumanSize(0)}'");
    Expect(ModelSizeFormatter.HumanSize(1536) == "1.5 KB", $"size: got '{ModelSizeFormatter.HumanSize(1536)}'");
    Expect(ModelSizeFormatter.HumanSize2(null) == "Unknown", "size: null did not display as Unknown");
    Expect(ModelSizeFormatter.HumanSize2(1536) == "1.50 KB", $"size: got '{ModelSizeFormatter.HumanSize2(1536)}'");
}

// ------------------------------------------------------------------------ plumbing

void Expect(bool condition, string failure)
{
    if (!condition)
    {
        failures.Add(failure);
    }
}

static List<string> BuildArgs(ModelStudioConfig config, string modelPath) =>
    new LlamaCommandBuilder(new ModelScanner()).BuildArguments(config, modelPath);

/// <summary>True when <paramref name="value"/> immediately follows <paramref name="flag"/>.</summary>
static bool Follows(List<string> args, string flag, string value)
{
    var index = args.IndexOf(flag);
    return index >= 0 && index + 1 < args.Count && args[index + 1] == value;
}

/// <summary>A throwaway model root on disk, because the scanner's whole job is reading one.</summary>
internal sealed class TempModelRoot : IDisposable
{
    public TempModelRoot()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "automaton-modelstudio-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    /// <summary>Creates a file of the given size and returns the directory holding it.</summary>
    public string AddModel(string relativeDir, string fileName, int sizeBytes)
    {
        var dir = System.IO.Path.Combine(Path, relativeDir);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(System.IO.Path.Combine(dir, fileName), new byte[sizeBytes]);
        return dir;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
            // A temp directory left behind is not worth failing the check over.
        }
    }
}
