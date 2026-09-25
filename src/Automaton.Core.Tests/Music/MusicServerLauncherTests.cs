using Automaton.Core.Models;
using Automaton.Core.Music;
using Xunit;

namespace Automaton.Core.Tests.Music;

/// <summary>What a Start would run, worked out from the settings (MUSIC.md §6).</summary>
public sealed class MusicServerLauncherTests : IDisposable
{
    private readonly TempFolder _repo = new();

    public void Dispose() => _repo.Dispose();

    private void MakeCheckout(bool venv = true, bool script = true)
    {
        if (venv)
        {
            Directory.CreateDirectory(Path.Combine(_repo.Path, ".venv", "Scripts"));
            File.WriteAllText(Path.Combine(_repo.Path, ".venv", "Scripts", "python.exe"), "");
        }

        if (script)
        {
            Directory.CreateDirectory(Path.Combine(_repo.Path, "acestep"));
            File.WriteAllText(Path.Combine(_repo.Path, "acestep", "api_server.py"), "");
        }
    }

    [Fact]
    public void Plan_RunsTheApiServerFromTheVenv_Lazily_OnTheChosenCard()
    {
        MakeCheckout();
        var config = new MusicConfig { RepoFolder = _repo.Path, ServerUrl = "http://localhost:8001", Gpu = "1" };

        var plan = MusicServerLauncher.Plan(config, out var problem);

        Assert.NotNull(plan);
        Assert.Equal(string.Empty, problem);
        Assert.Equal(Path.Combine(_repo.Path, ".venv", "Scripts", "python.exe"), plan!.PythonPath);
        Assert.Equal(_repo.Path, plan.WorkingDirectory);
        Assert.Equal(
            new[] { "-u", Path.Combine(_repo.Path, "acestep", "api_server.py"), "--host", "127.0.0.1", "--port", "8001" },
            plan.Arguments);
        Assert.Equal("true", plan.Environment["ACESTEP_NO_INIT"]);
        Assert.Equal("1", plan.Environment["CUDA_VISIBLE_DEVICES"]);
        Assert.Equal("utf-8", plan.Environment["PYTHONIOENCODING"]);
    }

    [Fact]
    public void Plan_LoadModelsAtStart_AndApiKey()
    {
        MakeCheckout();
        var config = new MusicConfig { RepoFolder = _repo.Path, LoadModelsAtStart = true, ApiKey = "sk-1" };

        var plan = MusicServerLauncher.Plan(config, out _)!;

        Assert.Equal("false", plan.Environment["ACESTEP_NO_INIT"]);
        Assert.False(plan.Environment.ContainsKey("CUDA_VISIBLE_DEVICES"));
        Assert.Equal(new[] { "--api-key", "sk-1" }, plan.Arguments.TakeLast(2));
    }

    [Fact]
    public void Plan_MissingVenv_SaysToRunUvSync()
    {
        MakeCheckout(venv: false);

        var plan = MusicServerLauncher.Plan(new MusicConfig { RepoFolder = _repo.Path }, out var problem);

        Assert.Null(plan);
        Assert.Contains("uv sync", problem);
    }

    [Fact]
    public void Plan_NotAnAceStepCheckout_SaysSo()
    {
        MakeCheckout(script: false);

        var plan = MusicServerLauncher.Plan(new MusicConfig { RepoFolder = _repo.Path }, out var problem);

        Assert.Null(plan);
        Assert.Contains("api_server.py", problem);
    }

    [Fact]
    public void Plan_ARemoteAddress_IsNotStartedHere()
    {
        MakeCheckout();

        var plan = MusicServerLauncher.Plan(new MusicConfig { RepoFolder = _repo.Path, ServerUrl = "http://192.168.0.20:8001" }, out var problem);

        Assert.Null(plan);
        Assert.Contains("another machine", problem);
    }
}
