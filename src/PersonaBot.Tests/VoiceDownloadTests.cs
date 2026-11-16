using System.Diagnostics;
using PersonaBot;
using Xunit;

/// <summary>
/// The real voice downloads, end to end: fetch each model from sherpa-onnx's releases, unpack it, then have the built
/// personabot-voice helper speak with the voice and hear that speech back. Hundreds of megabytes, so it only runs when
/// PB_VOICE_DOWNLOAD_TEST=1; it uses its own temporary data folder.
/// </summary>
public sealed class VoiceDownloadTests
{
    private static bool Enabled => Environment.GetEnvironmentVariable("PB_VOICE_DOWNLOAD_TEST") == "1";

    [Fact]
    public async Task TheModelsDownloadAndTheHelperSpeaksAndHears()
    {
        if (!Enabled) return;
        var data = Path.Combine(Path.GetTempPath(), "pb-voice-download-" + Guid.NewGuid().ToString("N"));
        var previous = Settings.DataDirectory;
        Settings.DataDirectory = data;
        try
        {
            using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            foreach (var model in new[] { VoiceModels.Hearing, VoiceModels.Speech })
            {
                var reports = 0;
                var progress = new Progress<(double Fraction, string Status)>(_ => reports++);
                await VoiceModels.InstallAsync(model, client, progress, CancellationToken.None);
                Assert.True(VoiceModels.IsInstalled(model), model.Kind);
                Assert.False(Directory.Exists(VoiceModels.FolderOf(model) + ".partial"));
                Assert.True(reports > 5, $"{reports} progress reports for {model.Kind}");
                Assert.Equal(model.Keep.Order(), Directory.GetFiles(VoiceModels.FolderOf(model)).Select(Path.GetFileName).Order()!);
            }

            // The helper beside the app speaks into a wave file with the downloaded voice, then hears it.
            // (The helper is bundled into the app's own output, not the tests'.)
            var helper = Path.Combine(AppContext.BaseDirectory.Replace("PersonaBot.Tests", "PersonaBot.Desktop"), "voice", "personabot-voice.exe");
            Assert.True(File.Exists(helper), helper);
            var wav = Path.Combine(data, "check.wav");
            var made = Run(helper, "--wav", VoiceModels.FolderOf(VoiceModels.Speech), wav, "21", "gb", "Please open your emails and check the options.");
            Assert.Contains("of speech made", made);
            var heard = Run(helper, "--hear", VoiceModels.FolderOf(VoiceModels.Hearing), wav).ToLowerInvariant();
            Assert.Contains("emails", heard);
            Assert.Contains("options", heard);

            VoiceModels.Remove(VoiceModels.Hearing);
            Assert.False(VoiceModels.IsInstalled(VoiceModels.Hearing));
        }
        finally
        {
            Settings.DataDirectory = previous;
            if (Directory.Exists(data)) Directory.Delete(data, recursive: true);
        }
    }

    private static string Run(string exe, params string[] args)
    {
        var info = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit(120_000);
        Assert.True(process.ExitCode == 0, $"{Path.GetFileName(exe)} {args[0]} failed: {errors.Result}");
        return output;
    }
}
