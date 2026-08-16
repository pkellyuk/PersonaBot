using System.Text;
using Automaton.Core.Services;

namespace Automaton.Core.ModelStudio;

/// <summary>
/// Builds the llama-server argument list from the shared config.
///
/// A port of the Python launcher's <c>_build_command</c>. The order and spelling of the
/// flags are deliberately identical: the command line is shown to the user and compared
/// by eye against what the other tools produce.
/// </summary>
public sealed class LlamaCommandBuilder
{
    private readonly ModelScanner _scanner;

    public LlamaCommandBuilder(ModelScanner scanner)
    {
        _scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
    }

    /// <summary>The arguments after the executable itself.</summary>
    public List<string> BuildArguments(ModelStudioConfig config, string modelPath)
    {
        AutomatonDebug.LogInfo($"LlamaCommandBuilder.BuildArguments: Entry - model='{modelPath}'");

        if (config == null)
        {
            AutomatonDebug.LogError("LlamaCommandBuilder.BuildArguments: config is null");
            throw new ArgumentNullException(nameof(config));
        }

        if (string.IsNullOrWhiteSpace(modelPath))
        {
            AutomatonDebug.LogError("LlamaCommandBuilder.BuildArguments: modelPath is null or empty");
            throw new ArgumentException("A model path is required.", nameof(modelPath));
        }

        var modelDir = Path.GetDirectoryName(modelPath) ?? string.Empty;
        var mmproj = _scanner.ResolveMmproj(modelDir, config.MmprojPath);

        var extraArgs = string.IsNullOrWhiteSpace(config.ExtraArgs)
            ? []
            : SplitArgs(config.ExtraArgs);

        // The first-class mmproj setting owns this flag, auto-discovery included. A legacy
        // copy left in Extra Args would otherwise reach llama-server as a second,
        // conflicting --mmproj.
        if (!string.IsNullOrEmpty(mmproj))
        {
            RemoveOptionWithValue(extraArgs, "--mmproj");
        }

        var args = new List<string>();

        // Most servers take the model behind "-m". Some builds - llama-diffusion-gemma-server
        // among them - want it as the first positional argument and do not parse -m at all.
        if (config.ModelPositional)
        {
            args.Add(modelPath);
        }
        else
        {
            args.Add("-m");
            args.Add(modelPath);
        }

        if (!string.IsNullOrEmpty(mmproj))
        {
            args.Add("--mmproj");
            args.Add(mmproj);
        }

        args.Add("--host");
        args.Add(config.Host);
        args.Add("--port");
        args.Add(config.Port.ToString());
        args.Add("-c");
        args.Add(config.Context.ToString());
        args.Add("-fa");
        args.Add(config.FlashAttention);
        args.Add("--cache-type-k");
        args.Add(config.CacheTypeK);
        args.Add("--cache-type-v");
        args.Add(config.CacheTypeV);

        // Zero means "let llama-server decide", so the flag is omitted rather than sent
        // as -t 0, which would pin it to no threads.
        if (config.Threads > 0)
        {
            args.Add("-t");
            args.Add(config.Threads.ToString());
        }

        if (config.ThreadsBatch > 0)
        {
            args.Add("-tb");
            args.Add(config.ThreadsBatch.ToString());
        }

        args.AddRange(extraArgs);

        AutomatonDebug.LogInfo($"LlamaCommandBuilder.BuildArguments: Exit - {args.Count} argument(s)");
        return args;
    }

    /// <summary>
    /// Splits the extra-args text into tokens, honouring double-quoted spans so a path
    /// with spaces survives as one argument. Newlines count as whitespace, because the
    /// text box is multi-line and the stored value contains carriage returns.
    ///
    /// Surrounding quotes are dropped; each token is re-quoted by the process launcher
    /// as needed, so quoting here as well would pass literal quotes to the server.
    /// </summary>
    public static List<string> SplitArgs(string? input)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(input))
        {
            return result;
        }

        var current = new StringBuilder();
        var inQuotes = false;
        var hasToken = false;

        foreach (var character in input)
        {
            if (character == '"')
            {
                inQuotes = !inQuotes;

                // An empty quoted string is still an argument, so the token is marked as
                // started even though nothing was appended.
                hasToken = true;
                continue;
            }

            if (!inQuotes && char.IsWhiteSpace(character))
            {
                if (hasToken)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }

                continue;
            }

            current.Append(character);
            hasToken = true;
        }

        if (hasToken)
        {
            result.Add(current.ToString());
        }

        return result;
    }

    /// <summary>Removes "--option value" and "--option=value" forms alike.</summary>
    private static void RemoveOptionWithValue(List<string> args, string option)
    {
        for (var index = 0; index < args.Count;)
        {
            if (string.Equals(args[index], option, StringComparison.OrdinalIgnoreCase))
            {
                args.RemoveAt(index);

                // The value that followed it goes too, or it would be left behind as a
                // stray positional argument.
                if (index < args.Count)
                {
                    args.RemoveAt(index);
                }

                continue;
            }

            if (args[index].StartsWith(option + "=", StringComparison.OrdinalIgnoreCase))
            {
                args.RemoveAt(index);
                continue;
            }

            index++;
        }
    }

    /// <summary>Renders a command for display and logging, quoting what needs it.</summary>
    public static string Render(string exePath, IReadOnlyList<string> args)
    {
        var builder = new StringBuilder();
        builder.Append(Quote(exePath));

        if (args == null)
        {
            return builder.ToString();
        }

        foreach (var arg in args)
        {
            builder.Append(' ');
            builder.Append(Quote(arg));
        }

        return builder.ToString();
    }

    private static string Quote(string value)
    {
        return value.Contains(' ') ? $"\"{value}\"" : value;
    }
}
