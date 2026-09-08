using System;
using System.IO;
using System.Text.Json;
using Automaton.Core.ModelStudio;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// The Model Studio config file, which Automaton shares byte for byte with another application.
/// </summary>
public sealed class ModelStudioConfigTests : IDisposable
{
    private readonly string _directory;

    public ModelStudioConfigTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "automaton-modelstudio-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void AutoStart_IsOffUntilItIsAskedFor()
    {
        var config = new ModelStudioConfig();

        Assert.False(config.AutoStartInference);
        Assert.False(config.AutoStartVoice);
        Assert.False(config.AutoStartEmbedding);
    }

    /// <summary>
    /// <see cref="ModelStudioConfig.CopyFrom"/> is written by hand, field by field, so a new
    /// setting that is added to the class and forgotten here is silently dropped the moment
    /// someone switches config file - while the UI carries on showing the old value. This is
    /// the guard for that, and it is why every new field belongs in this test too.
    /// </summary>
    [Fact]
    public void CopyFrom_CarriesTheAutostartAndEmbeddingSettings()
    {
        var source = new ModelStudioConfig
        {
            AutoStartInference = true,
            AutoStartVoice = true,
            AutoStartEmbedding = true,
            EmbeddingModel = @"E:\models\qwen3-embedding.gguf",
            EmbeddingPort = 8099,
            EmbeddingDimension = 768,
        };

        var target = new ModelStudioConfig();
        target.CopyFrom(source);

        Assert.True(target.AutoStartInference);
        Assert.True(target.AutoStartVoice);
        Assert.True(target.AutoStartEmbedding);
        Assert.Equal(source.EmbeddingModel, target.EmbeddingModel);
        Assert.Equal(8099, target.EmbeddingPort);
        Assert.Equal(768, target.EmbeddingDimension);
    }

    /// <summary>
    /// The embedding keys are another application's, spelled exactly as it spells them, because both
    /// applications read and write the same file. A rename here would leave two embedding
    /// servers competing for one port to say the same thing twice.
    /// </summary>
    [Fact]
    public void TheEmbeddingAndAutostartKeys_AreSpelledAsTheSharedFileSpellsThem()
    {
        var json = JsonSerializer.Serialize(new ModelStudioConfig
        {
            EmbeddingModel = "model.gguf",
            AutoStartVoice = true,
        });

        Assert.Contains("\"embedding_model\"", json);
        Assert.Contains("\"embedding_port\"", json);
        Assert.Contains("\"embedding_dimension\"", json);
        Assert.Contains("\"autostart_inference\"", json);
        Assert.Contains("\"autostart_voice\"", json);
        Assert.Contains("\"autostart_embedding\"", json);
    }

    /// <summary>
    /// Keys this build does not model must survive a save. The other application writes settings
    /// Automaton has no property for, and a round trip that dropped them would quietly
    /// reconfigure the other application every time this one saved.
    /// </summary>
    [Fact]
    public void SavingAConfig_KeepsKeysThisBuildDoesNotKnowAbout()
    {
        var path = Path.Combine(_directory, "config.json");
        File.WriteAllText(path, """
            {
              "embedding_model": "E:\\models\\qwen3.gguf",
              "embedding_port": 8083,
              "autostart_voice": true,
              "a_setting_from_another_build": "keep me"
            }
            """);

        var service = new ModelStudioConfigService(path);
        var config = service.Load();

        Assert.Equal(8083, config.EmbeddingPort);
        Assert.True(config.AutoStartVoice);
        Assert.False(config.AutoStartInference);

        Assert.True(service.Save(config));
        Assert.Contains("a_setting_from_another_build", File.ReadAllText(path));
    }
}
