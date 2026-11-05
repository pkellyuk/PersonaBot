using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using System.Collections.Immutable;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Tools.Models;
using Basic.Reference.Assemblies;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using Automaton.Core.Services;

namespace Automaton.Tools.Tools;

public sealed class CSharpScriptTool : BaseTool<CSharpScriptToolParameters>
{
    private static readonly SemaphoreSlim ExecutionLock = new(1, 1);

    private readonly IServiceProvider _serviceProvider;
    private readonly CSharpScriptExecutionOptions _execution;

    public CSharpScriptTool(IServiceProvider serviceProvider) : this(serviceProvider, null) { }

    public CSharpScriptTool(IServiceProvider serviceProvider, CSharpScriptExecutionOptions? execution)
    {
        _serviceProvider = serviceProvider;
        _execution = execution ?? new();
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["script"] = Property("string", "Unrestricted C# script to execute in-process."),
                ["timeoutMs"] = Property("integer", "Optional timeout in milliseconds. Ignored when noTimeout is true."),
                ["workdir"] = Property("string", "Optional working directory to use while the script runs."),
                ["noTimeout"] = Property("boolean", "When true, disables the execution timeout entirely.")
            },
            new List<string> { "script" });
    }

    public override string Id => "csharp_script";

    public override string Description => "Executes in-process C# script with full .NET access and the app's built-in ASK/FULL permission flow.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(CSharpScriptToolParameters parameters, ToolContext context)
    {
        if (string.IsNullOrWhiteSpace(parameters.Script))
        {
            throw new ArgumentException("script is required");
        }

        var workdir = ResolveWorkingDirectory(parameters.Workdir, context.Directory);
        if (!_execution.PermissionAlreadyGranted) await CheckPermissionAsync(context, parameters.Script, workdir);
        var timeoutMs = parameters.NoTimeout ? (int?)null : Math.Clamp(parameters.TimeoutMs ?? 120000, 1, 1800000);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        if (timeoutMs.HasValue)
        {
            timeoutCts.CancelAfter(timeoutMs.Value);
        }

        await ExecutionLock.WaitAsync(context.CancellationToken);
        try
        {
            return await ExecuteScriptCoreAsync(parameters.Script, workdir, timeoutMs, context, timeoutCts.Token);
        }
        finally
        {
            ExecutionLock.Release();
        }
    }

    private async Task<ToolResult> ExecuteScriptCoreAsync(
        string script,
        string workdir,
        int? timeoutMs,
        ToolContext context,
        CancellationToken cancellationToken)
    {
        var originalOut = Console.Out;
        var originalError = Console.Error;
        var originalDirectory = Environment.CurrentDirectory;
        using var stdoutWriter = _execution.OutputWriterFactory?.Invoke() ?? new StringWriter();
        using var stderrWriter = _execution.OutputWriterFactory?.Invoke() ?? new StringWriter();

        try
        {
            Console.SetOut(stdoutWriter);
            Console.SetError(stderrWriter);
            Environment.CurrentDirectory = workdir;
            var strategyErrors = new List<string>();
            var (returnValue, strategy) = await ExecuteWithStrategiesAsync(
                script,
                context,
                workdir,
                cancellationToken,
                strategyErrors);

            var payload = CreatePayload(
                success: true,
                workdir,
                timeoutMs,
                returnValue,
                (stdoutWriter.ToString() ?? string.Empty),
                (stderrWriter.ToString() ?? string.Empty),
                null,
                null);

            var metadata = BuildMetadata(success: true, workdir, returnValue, (stdoutWriter.ToString() ?? string.Empty), (stderrWriter.ToString() ?? string.Empty));
            metadata["strategy"] = strategy;
            if (strategyErrors.Count > 0)
            {
                metadata["attempts"] = strategyErrors;
            }

            return new ToolResult
            {
                Title = "C# script executed",
                Output = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }),
                Metadata = metadata
            };
        }
        catch (ScriptCompilationException ex)
        {
            var payload = CreatePayload(
                success: false,
                workdir,
                timeoutMs,
                null,
                (stdoutWriter.ToString() ?? string.Empty),
                (stderrWriter.ToString() ?? string.Empty),
                "CompilationError",
                ex.Message);

            var metadata = BuildMetadata(success: false, workdir, null, (stdoutWriter.ToString() ?? string.Empty), (stderrWriter.ToString() ?? string.Empty), "CompilationError");
            metadata["strategy"] = ex.Strategy;

            return new ToolResult
            {
                Title = "C# script failed",
                Output = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }),
                Metadata = metadata
            };
        }
        catch (OperationCanceledException ex) when (!context.CancellationToken.IsCancellationRequested)
        {
            var payload = CreatePayload(
                success: false,
                workdir,
                timeoutMs,
                null,
                (stdoutWriter.ToString() ?? string.Empty),
                (stderrWriter.ToString() ?? string.Empty),
                "Timeout",
                ex.Message);

            return new ToolResult
            {
                Title = "C# script timed out",
                Output = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }),
                Metadata = BuildMetadata(success: false, workdir, null, (stdoutWriter.ToString() ?? string.Empty), (stderrWriter.ToString() ?? string.Empty), "Timeout")
            };
        }
        catch (Exception ex)
        {
            var payload = CreatePayload(
                success: false,
                workdir,
                timeoutMs,
                null,
                (stdoutWriter.ToString() ?? string.Empty),
                (stderrWriter.ToString() ?? string.Empty),
                ex.GetType().FullName,
                ex.ToString());

            return new ToolResult
            {
                Title = "C# script failed",
                Output = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }),
                Metadata = BuildMetadata(success: false, workdir, null, (stdoutWriter.ToString() ?? string.Empty), (stderrWriter.ToString() ?? string.Empty), ex.GetType().FullName)
            };
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }

    private async Task<(object? ReturnValue, string Strategy)> ExecuteWithStrategiesAsync(
        string script,
        ToolContext context,
        string workdir,
        CancellationToken cancellationToken,
        List<string> strategyErrors)
    {
        try
        {
            var returnValue = await ExecuteWithScriptingAsync(script, context, workdir, cancellationToken);
            return (returnValue, "roslyn-script");
        }
        catch (Exception ex) when (!IsCancellation(ex, cancellationToken) && (_execution.AllowRuntimeFallback || ex is ScriptCompilationException))
        {
            strategyErrors.Add($"roslyn-script: {ex.GetType().FullName}: {ex.Message}");
        }

        object? fallbackReturnValue;
        try { fallbackReturnValue = await ExecuteWithCompiledAssemblyAsync(script, context, workdir, cancellationToken); }
        catch (ScriptCompilationException ex) when (!_execution.AllowRuntimeFallback)
        { throw new ScriptCompilationException(ex.Strategy, string.Join(Environment.NewLine, strategyErrors.Append(ex.Message))); }
        return (fallbackReturnValue, "compiled-assembly");
    }

    private async Task<object?> ExecuteWithScriptingAsync(
        string script,
        ToolContext context,
        string workdir,
        CancellationToken cancellationToken)
    {
        var globals = new ScriptGlobals(_serviceProvider, context, workdir, cancellationToken);
        var options = BuildScriptOptions();
        var compiledScript = CSharpScript.Create(
            script,
            options,
            typeof(ScriptGlobals));
        var diagnostics = compiledScript.Compile();
        var errors = diagnostics
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(static diagnostic => diagnostic.ToString())
            .ToArray();

        if (errors.Length > 0)
        {
            throw new ScriptCompilationException("roslyn-script", string.Join(Environment.NewLine, errors));
        }

        var scriptState = await compiledScript.RunAsync(globals, cancellationToken);
        return scriptState.ReturnValue;
    }

    private async Task<object?> ExecuteWithCompiledAssemblyAsync(
        string script,
        ToolContext context,
        string workdir,
        CancellationToken cancellationToken)
    {
        var source = BuildCompiledAssemblySource(script);
        var syntaxTree = CSharpSyntaxTree.ParseText(
            source,
            new CSharpParseOptions(LanguageVersion.Preview),
            encoding: Encoding.UTF8);

        var compilation = CSharpCompilation.Create(
            assemblyName: $"Automaton.DynamicScript.{Guid.NewGuid():N}",
            syntaxTrees: new[] { syntaxTree },
            references: BuildCompilationReferences(),
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Debug));

        await using var peStream = new MemoryStream();
        var emitResult = compilation.Emit(peStream, cancellationToken: cancellationToken);
        if (!emitResult.Success)
        {
            var errors = emitResult.Diagnostics
                .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                .Select(static diagnostic => diagnostic.ToString())
                .ToArray();

            throw new ScriptCompilationException("compiled-assembly", string.Join(Environment.NewLine, errors));
        }

        var assembly = Assembly.Load(peStream.ToArray());
        var type = assembly.GetType("__AutomatonCompiledScript")
            ?? throw new InvalidOperationException("Compiled script type '__AutomatonCompiledScript' was not found.");
        var method = type.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)
            ?? throw new InvalidOperationException("Compiled script entry method 'Run' was not found.");
        var invocationResult = method.Invoke(null, new object?[] { _serviceProvider, context, workdir, cancellationToken });

        if (invocationResult is Task task)
        {
            await task.WaitAsync(cancellationToken);

            var taskType = task.GetType();
            if (taskType.IsGenericType)
            {
                return taskType.GetProperty("Result")?.GetValue(task);
            }

            return null;
        }

        return invocationResult;
    }

    private ScriptOptions BuildScriptOptions()
    {
        if (OperatingSystem.IsAndroid())
        {
            return BuildAndroidScriptOptions();
        }

        var referencePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.IsDynamic || string.IsNullOrWhiteSpace(assembly.Location))
            {
                continue;
            }

            TryAddReferencePath(referencePaths, assembly.Location);
        }

        if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string trustedPlatformAssemblies &&
            !string.IsNullOrWhiteSpace(trustedPlatformAssemblies))
        {
            foreach (var path in trustedPlatformAssemblies.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                TryAddReferencePath(referencePaths, path);
            }
        }

        if (Directory.Exists(AppContext.BaseDirectory))
        {
            foreach (var path in Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll", SearchOption.TopDirectoryOnly))
            {
                TryAddReferencePath(referencePaths, path);
            }
        }

        var references = referencePaths
            .Where(path => !_execution.ManagedReferencesOnly || HasManagedMetadata(path))
            .Select(static path => MetadataReference.CreateFromFile(path))
            .ToArray();

        return ScriptOptions.Default
            .WithReferences(references)
            .WithImports(
                "System",
                "System.IO",
                "System.Linq",
                "System.Text",
                "System.Text.Json",
                "System.Collections",
                "System.Collections.Generic",
                "System.Threading",
                "System.Threading.Tasks",
                "System.Net.Http",
                "Automaton.Core.Interfaces",
                "Automaton.Core.Models",
                "Automaton.Core.Services",
                "Automaton.Tools.Models",
                "Automaton.Tools.Tools");
    }

    private static ScriptOptions BuildAndroidScriptOptions()
    {
        var assemblies = AppDomain.CurrentDomain.GetAssemblies()
            .Where(static assembly => !assembly.IsDynamic)
            .Distinct()
            .ToArray();

        return ScriptOptions.Default
            .WithReferences(assemblies)
            .WithMetadataResolver(NoOpMetadataReferenceResolver.Instance)
            .WithSourceResolver(new SourceFileResolver(ImmutableArray<string>.Empty, AppContext.BaseDirectory))
            .WithFilePath(Path.Combine(AppContext.BaseDirectory, "android-script.csx"))
            .WithImports(
                "System",
                "System.IO",
                "System.Linq",
                "System.Text",
                "System.Text.Json",
                "System.Collections",
                "System.Collections.Generic",
                "System.Threading",
                "System.Threading.Tasks",
                "System.Net.Http",
                "Automaton.Core.Interfaces",
                "Automaton.Core.Models",
                "Automaton.Core.Services",
                "Automaton.Tools.Models",
                "Automaton.Tools.Tools");
    }

    private static bool HasManagedMetadata(string path)
    {
        try { using var file = File.OpenRead(path); using var image = new PEReader(file); return image.HasMetadata; }
        catch (IOException) { return false; }
        catch (BadImageFormatException) { return false; }
    }

    private static IReadOnlyList<MetadataReference> BuildCompilationReferences()
    {
        var references = new List<MetadataReference>();
        references.AddRange(Basic.Reference.Assemblies.Net100.References.All);

        var appReferencePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.IsDynamic || string.IsNullOrWhiteSpace(assembly.Location))
            {
                continue;
            }

            TryAddReferencePath(appReferencePaths, assembly.Location);
        }

        if (Directory.Exists(AppContext.BaseDirectory))
        {
            foreach (var path in Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll", SearchOption.TopDirectoryOnly))
            {
                TryAddReferencePath(appReferencePaths, path);
            }
        }

        foreach (var path in appReferencePaths.OrderBy(static path => path, StringComparer.OrdinalIgnoreCase))
        {
            var fileName = Path.GetFileName(path);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                continue;
            }

            if (fileName.StartsWith("Automaton.", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("ManagedWget.dll", StringComparison.OrdinalIgnoreCase))
            {
                references.Add(MetadataReference.CreateFromFile(path));
            }
        }

        return references;
    }

    private static string BuildCompiledAssemblySource(string script)
    {
        var (userUsings, body) = SplitLeadingUsingDirectives(script);
        var source = new StringBuilder();
        source.AppendLine("using System;");
        source.AppendLine("using System.IO;");
        source.AppendLine("using System.Linq;");
        source.AppendLine("using System.Text;");
        source.AppendLine("using System.Text.Json;");
        source.AppendLine("using System.Collections;");
        source.AppendLine("using System.Collections.Generic;");
        source.AppendLine("using System.Threading;");
        source.AppendLine("using System.Threading.Tasks;");
        source.AppendLine("using System.Net.Http;");
        source.AppendLine();

        foreach (var usingDirective in userUsings)
        {
            source.AppendLine(usingDirective);
        }

        source.AppendLine("public static class __AutomatonCompiledScript");
        source.AppendLine("{");
        source.AppendLine("    public static async Task<object?> Run(IServiceProvider __services, object? __context, string __workingDirectory, CancellationToken __cancellationToken)");
        source.AppendLine("    {");
        source.AppendLine("        var Services = __services;");
        source.AppendLine("        var Context = __context;");
        source.AppendLine("        var WorkingDirectory = __workingDirectory;");
        source.AppendLine("        var CancellationToken = __cancellationToken;");
        source.AppendLine("        T? GetService<T>() where T : class => Services.GetService(typeof(T)) as T;");
        source.AppendLine("        Type? ResolveType(string typeName)");
        source.AppendLine("        {");
        source.AppendLine("            var resolved = Type.GetType(typeName, throwOnError: false);");
        source.AppendLine("            if (resolved != null)");
        source.AppendLine("            {");
        source.AppendLine("                return resolved;");
        source.AppendLine("            }");
        source.AppendLine();
        source.AppendLine("            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())");
        source.AppendLine("            {");
        source.AppendLine("                resolved = assembly.GetType(typeName, throwOnError: false);");
        source.AppendLine("                if (resolved != null)");
        source.AppendLine("                {");
        source.AppendLine("                    return resolved;");
        source.AppendLine("                }");
        source.AppendLine("            }");
        source.AppendLine();
        source.AppendLine("            return null;");
        source.AppendLine("        }");
        source.AppendLine();
        source.AppendLine("        object? ResolveService(string typeName)");
        source.AppendLine("        {");
        source.AppendLine("            var type = ResolveType(typeName);");
        source.AppendLine("            return type == null ? null : Services.GetService(type);");
        source.AppendLine("        }");
        source.AppendLine();
        source.AppendLine("        async Task<object?> __AutomatonUserBody()");
        source.AppendLine("        {");
        source.AppendLine(IndentCode(body, 12));
        source.AppendLine();
        source.AppendLine("            return null;");
        source.AppendLine("        }");
        source.AppendLine();
        source.AppendLine("        return await __AutomatonUserBody();");
        source.AppendLine("    }");
        source.AppendLine("}");
        return source.ToString();
    }

    private static (List<string> Usings, string Body) SplitLeadingUsingDirectives(string script)
    {
        var normalized = script.Replace("\r\n", "\n");
        var lines = normalized.Split('\n');
        var usings = new List<string>();
        var bodyStartIndex = 0;
        var stillScanningHeader = true;

        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (stillScanningHeader && string.IsNullOrWhiteSpace(trimmed))
            {
                bodyStartIndex = i + 1;
                continue;
            }

            if (stillScanningHeader && (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith("/*", StringComparison.Ordinal)))
            {
                bodyStartIndex = i + 1;
                continue;
            }

            if (stillScanningHeader && trimmed.StartsWith("using ", StringComparison.Ordinal) && trimmed.EndsWith(";", StringComparison.Ordinal))
            {
                usings.Add(trimmed);
                bodyStartIndex = i + 1;
                continue;
            }

            stillScanningHeader = false;
            bodyStartIndex = i;
            break;
        }

        var body = string.Join(Environment.NewLine, lines.Skip(bodyStartIndex));
        return (usings, body);
    }

    private static string IndentCode(string code, int spaces)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return new string(' ', spaces) + "// Intentionally empty";
        }

        var indent = new string(' ', spaces);
        var lines = code.Replace("\r\n", "\n").Split('\n');
        return string.Join(Environment.NewLine, lines.Select(static line => line).Select(line => indent + line));
    }

    private static bool IsCancellation(Exception exception, CancellationToken cancellationToken)
    {
        return exception is OperationCanceledException && cancellationToken.IsCancellationRequested;
    }

    private static void TryAddReferencePath(HashSet<string> referencePaths, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            var fullPath = Path.GetFullPath(path);
            if (File.Exists(fullPath))
            {
                referencePaths.Add(fullPath);
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError("Exception in TryAddReferencePath(): " + ex.Message + ex.InnerException + ex.StackTrace);
        }
    }

    private static string ResolveWorkingDirectory(string? requested, string fallback)
    {
        var workdir = string.IsNullOrWhiteSpace(requested) ? fallback : requested;
        if (!Path.IsPathRooted(workdir))
        {
            workdir = Path.Combine(fallback, workdir);
        }

        if (!Directory.Exists(workdir))
        {
            throw new DirectoryNotFoundException($"Working directory not found: {workdir}");
        }

        return Path.GetFullPath(workdir);
    }

    private static async Task CheckPermissionAsync(ToolContext context, string script, string workdir)
    {
        if (context.AskPermissionCallback == null)
        {
            return;
        }

        var preview = script.Length <= 240 ? script : $"{script[..240]}...";

        await context.AskPermissionCallback(
            new PermissionRequest
            {
                Permission = "csharp_script",
                Patterns = new List<string> { preview },
                Always = new List<string> { "*" },
                Metadata = new Dictionary<string, object>
                {
                    ["workdir"] = workdir,
                    ["scriptLength"] = script.Length,
                    ["scriptPreview"] = preview
                }
            });
    }

    private object CreatePayload(
        bool success,
        string workdir,
        int? timeoutMs,
        object? returnValue,
        string stdout,
        string stderr,
        string? errorType,
        string? error)
    {
        return new
        {
            success,
            workdir,
            timeoutMs,
            noTimeout = timeoutMs == null,
            returnType = returnValue?.GetType().FullName ?? string.Empty,
            returnValue = FormatValue(returnValue),
            stdout,
            stderr,
            errorType = errorType ?? string.Empty,
            error = error ?? string.Empty
        };
    }

    private Dictionary<string, object> BuildMetadata(
        bool success,
        string workdir,
        object? returnValue,
        string stdout,
        string stderr,
        string? errorType = null)
    {
        return new Dictionary<string, object>
        {
            ["success"] = success,
            ["workdir"] = workdir,
            ["returnType"] = returnValue?.GetType().FullName ?? string.Empty,
            ["returnValue"] = FormatValue(returnValue),
            ["stdout"] = stdout,
            ["stderr"] = stderr,
            ["errorType"] = errorType ?? string.Empty
        };
    }

    private string FormatValue(object? value)
    {
        if (value == null)
        {
            return string.Empty;
        }

        if (value is string text)
        {
            return CheckValueLength(text);
        }

        try
        {
            if (_execution.MaximumFormattedValueCharacters is int maximum)
            {
                using var stream = new LimitedValueStream(checked(maximum * 4));
                JsonSerializer.Serialize(stream, value, value.GetType(), new JsonSerializerOptions { WriteIndented = true });
                return CheckValueLength(Encoding.UTF8.GetString(stream.GetBuffer(), 0, checked((int)stream.Length)));
            }
            return JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true });
        }
        catch (Exception ex) when (ex is not FormattedValueLimitException)
        {
            return CheckValueLength(value.ToString() ?? string.Empty);
        }
    }

    private string CheckValueLength(string value) => _execution.MaximumFormattedValueCharacters is int maximum && value.Length > maximum
        ? throw new FormattedValueLimitException() : value;
    private sealed class FormattedValueLimitException() : IOException("Script return value exceeds the configured output limit.");
    private sealed class LimitedValueStream(int maximum) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) { Check(count); base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Check(buffer.Length); base.Write(buffer); }
        public override void WriteByte(byte value) { Check(1); base.WriteByte(value); }
        private void Check(int count) { if (Position + count > maximum) throw new FormattedValueLimitException(); }
    }

    public sealed class ScriptGlobals
    {
        public ScriptGlobals(IServiceProvider services, ToolContext context, string workingDirectory, CancellationToken cancellationToken)
        {
            Services = services;
            Context = context;
            WorkingDirectory = workingDirectory;
            CancellationToken = cancellationToken;
        }

        public IServiceProvider Services { get; }

        public ToolContext Context { get; }

        public string WorkingDirectory { get; }

        public CancellationToken CancellationToken { get; }

        public T? GetService<T>() where T : class
        {
            return Services.GetService(typeof(T)) as T;
        }
    }

    private sealed class NoOpMetadataReferenceResolver : MetadataReferenceResolver
    {
        public static NoOpMetadataReferenceResolver Instance { get; } = new();

        public override bool Equals(object? other)
        {
            return ReferenceEquals(this, other);
        }

        public override int GetHashCode()
        {
            return typeof(NoOpMetadataReferenceResolver).GetHashCode();
        }

        public override ImmutableArray<PortableExecutableReference> ResolveReference(
            string reference,
            string? baseFilePath,
            MetadataReferenceProperties properties)
        {
            return ImmutableArray<PortableExecutableReference>.Empty;
        }
    }

    private sealed class ScriptCompilationException : Exception
    {
        public ScriptCompilationException(string strategy, string message)
            : base(message)
        {
            Strategy = strategy;
        }

        public string Strategy { get; }
    }
}
