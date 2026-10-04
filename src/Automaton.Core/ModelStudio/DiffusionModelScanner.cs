using System.Text.RegularExpressions;
using Automaton.Core.Services;

namespace Automaton.Core.ModelStudio;

/// <summary>
/// Discovers stable-diffusion.cpp models and assembles them into runnable bundles.
///
/// The counterpart to <see cref="ModelScanner"/>, and deliberately not an extension of
/// it. An LLM is one file behind <c>-m</c>; a modern diffusion model is a diffusion
/// model, a VAE and one or two text encoders, each behind its own flag. So where the
/// LLM scanner groups split parts into a row, this one has to work out which of the
/// other files in the tree belong with the model it is looking at.
///
/// The layout it expects is the one the stable-diffusion.cpp docs use throughout, which
/// is also what the Comfy-Org repackaged repos unpack into:
///
/// <code>
///   diffusion_models/   the models themselves
///   vae/                wan_2.1_vae.safetensors, ae.safetensors, ...
///   text_encoders/      umt5-xxl-encoder-Q8_0.gguf, t5xxl_fp16, clip_l, ...
///   clip_vision/        clip_vision_h.safetensors
///   loras/              applied by name, via --lora-model-dir
/// </code>
///
/// Directory placement is trusted first and filenames second, because filenames in this
/// ecosystem are not reliable - "wan2.2_ti2v_5B_fp16" says nothing about being a
/// diffusion model, while sitting in diffusion_models/ does.
/// </summary>
public sealed partial class DiffusionModelScanner
{
    /// <summary>Weight formats stable-diffusion.cpp will load.</summary>
    private static readonly string[] WeightExtensions =
        [".gguf", ".safetensors", ".ckpt", ".pth", ".pt"];

    /// <summary>Matches a trailing quantisation token: "-Q8_0", "_fp16", "-f16".</summary>
    [GeneratedRegex(@"[-_](?:[Qq]\d[_A-Za-z0-9]*|[Ff][Pp]?\d{1,2}|BF16|bf16)$", RegexOptions.Compiled)]
    private static partial Regex QuantSuffixRegex();

    /// <summary>Matches the split-model suffix "-00001-of-00003".</summary>
    [GeneratedRegex(@"-(\d{5})-of-(\d{5})$", RegexOptions.Compiled)]
    private static partial Regex SplitSuffixRegex();

    /// <summary>
    /// Scans a root and returns one entry per runnable model, companions already resolved.
    /// </summary>
    public List<DiffusionModelEntry> ScanModels(string? rootDir)
    {
        AutomatonDebug.LogInfo($"DiffusionModelScanner.ScanModels: Entry - root='{rootDir}'");

        if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
        {
            AutomatonDebug.LogWarning($"DiffusionModelScanner.ScanModels: Exit - root missing: '{rootDir}'");
            return [];
        }

        var components = CollectComponents(rootDir);

        var models = components
            .Where(c => c.Role is DiffusionComponentRole.DiffusionModel or DiffusionComponentRole.Checkpoint)
            .ToList();

        var highNoise = components
            .Where(c => c.Role == DiffusionComponentRole.HighNoiseDiffusionModel)
            .ToList();

        var results = new List<DiffusionModelEntry>(models.Count);
        foreach (var model in models)
        {
            results.Add(BuildEntry(rootDir, model, components, highNoise));
        }

        results = results
            .OrderBy(m => m.BaseName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Quant, StringComparer.OrdinalIgnoreCase)
            .ToList();

        AutomatonDebug.LogInfo($"DiffusionModelScanner.ScanModels: Exit - {results.Count} model(s)");
        return results;
    }

    /// <summary>Every weight file under the root, each tagged with the role it plays.</summary>
    public List<DiffusionComponent> CollectComponents(string rootDir)
    {
        var components = new List<DiffusionComponent>();

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(rootDir, "*", SearchOption.AllDirectories);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DiffusionModelScanner.CollectComponents: {ex.GetType().Name}: {ex.Message}");
            return components;
        }

        foreach (var fullPath in files)
        {
            var name = Path.GetFileName(fullPath);
            var extension = Path.GetExtension(name);

            if (!WeightExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            // Only the first part of a split model is passed on the command line; the
            // loader picks up the rest. Listing every part would offer the same model
            // several times over.
            var stem = name[..^extension.Length];
            var split = SplitSuffixRegex().Match(stem);
            if (split.Success && split.Groups[1].Value != "00001")
            {
                continue;
            }

            long size;
            try
            {
                size = new FileInfo(fullPath).Length;
            }
            catch (IOException)
            {
                // Being downloaded right now. Zero is better than dropping it from the list.
                size = 0;
            }

            var relative = GetRelativeSegments(rootDir, fullPath);

            components.Add(new DiffusionComponent
            {
                Path = fullPath,
                Name = name,
                Size = size,
                Role = ClassifyRole(name, relative, size)
            });
        }

        return components;
    }

    /// <summary>
    /// Works out what a file is for. Directory first, filename second.
    /// </summary>
    public static DiffusionComponentRole ClassifyRole(
        string fileName,
        IReadOnlyList<string> relativeDirSegments,
        long size)
    {
        var lower = fileName.ToLowerInvariant();

        // Order matters throughout: "clip_vision_h" contains "clip", and "taesd" is a
        // kind of VAE. The most specific test has to run first or the general one
        // swallows it.
        if (lower.Contains("clip_vision") || lower.Contains("clip-vision"))
        {
            return DiffusionComponentRole.ClipVision;
        }

        if (lower.Contains("taesd") || lower.Contains("taef1") || lower.StartsWith("tae"))
        {
            return DiffusionComponentRole.Taesd;
        }

        // A high-noise model has to be recognised before the plain diffusion-model test,
        // because it is one - just the half that goes behind its own flag.
        if (lower.Contains("highnoise") || lower.Contains("high_noise") || lower.Contains("high-noise"))
        {
            return DiffusionComponentRole.HighNoiseDiffusionModel;
        }

        // Before the folder test: the audio VAE ships in vae/ beside the video one, and
        // passed behind --vae it is simply the wrong model.
        if (lower.Contains("audio_vae") || lower.Contains("audio-vae"))
        {
            return DiffusionComponentRole.AudioVae;
        }

        foreach (var segment in relativeDirSegments)
        {
            var dir = segment.ToLowerInvariant();

            switch (dir)
            {
                case "clip_vision":
                case "clip-vision":
                    return DiffusionComponentRole.ClipVision;
                case "vae":
                case "vae_decoder":
                    return DiffusionComponentRole.Vae;
                case "loras":
                case "lora":
                    return DiffusionComponentRole.Lora;
                case "upscale_models":
                case "esrgan":
                    return DiffusionComponentRole.Upscaler;
                case "controlnet":
                case "control_net":
                    return DiffusionComponentRole.Unknown;
                case "diffusion_models":
                case "unet":
                    return DiffusionComponentRole.DiffusionModel;
                case "checkpoints":
                    return DiffusionComponentRole.Checkpoint;
                case "text_encoders":
                case "text_encoder":
                case "clip":
                    return ClassifyTextEncoder(lower);
            }
        }

        if (lower.Contains("lora"))
        {
            return DiffusionComponentRole.Lora;
        }

        if (lower.Contains("esrgan") || lower.Contains("upscal"))
        {
            return DiffusionComponentRole.Upscaler;
        }

        var encoder = ClassifyTextEncoder(lower);
        if (encoder != DiffusionComponentRole.Unknown)
        {
            return encoder;
        }

        // "ae.safetensors" is what the Flux VAE ships as, so a bare "ae" counts too.
        if (lower.Contains("vae") || lower == "ae.safetensors" || lower.StartsWith("ae."))
        {
            return DiffusionComponentRole.Vae;
        }

        // The MiniMax H3 GGUF repos are flat: the denoisers sit loose beside the text
        // encoder, in no diffusion_models/ folder. Left to the size test below they would be
        // taken for all-in-one checkpoints and passed behind -m with no VAE or encoder.
        if (lower.Contains("minimax"))
        {
            return DiffusionComponentRole.DiffusionModel;
        }

        // Nothing named it, so fall back to size. An all-in-one checkpoint carries a VAE
        // and text encoders inside it and is never small; a loose file of a few hundred
        // megabytes at this point is a component this scanner has no name for, and
        // guessing "diffusion model" would put an unloadable row in the list.
        const long CheckpointFloor = 1_500L * 1024 * 1024;
        return size >= CheckpointFloor
            ? DiffusionComponentRole.Checkpoint
            : DiffusionComponentRole.Unknown;
    }

    private static DiffusionComponentRole ClassifyTextEncoder(string lowerName)
    {
        if (lowerName.Contains("clip_vision") || lowerName.Contains("clip-vision"))
        {
            return DiffusionComponentRole.ClipVision;
        }

        if (lowerName.Contains("qwen3vl") || lowerName.Contains("qwen3-vl") || lowerName.Contains("qwen3_vl"))
        {
            return DiffusionComponentRole.Llm;
        }

        if (lowerName.Contains("umt5") || lowerName.Contains("t5xxl") || lowerName.Contains("t5-xxl")
            || lowerName.Contains("t5_xxl") || lowerName.Contains("mt5"))
        {
            return DiffusionComponentRole.T5;
        }

        if (lowerName.Contains("clip_g") || lowerName.Contains("clip-g") || lowerName.Contains("clipg"))
        {
            return DiffusionComponentRole.ClipG;
        }

        if (lowerName.Contains("clip_l") || lowerName.Contains("clip-l") || lowerName.Contains("clipl"))
        {
            return DiffusionComponentRole.ClipL;
        }

        // A bare "t5" is only a T5 once the more specific spellings above have missed.
        return lowerName.Contains("t5") ? DiffusionComponentRole.T5 : DiffusionComponentRole.Unknown;
    }

    /// <summary>Which family a model belongs to, read off its name and its folder.</summary>
    public static DiffusionFamily ClassifyFamily(string fileName, IReadOnlyList<string> relativeDirSegments)
    {
        var haystack = (string.Join('/', relativeDirSegments) + "/" + fileName).ToLowerInvariant();

        // First, because its files borrow other families' tokens: the text encoder is a
        // "qwen3vl" and the unsloth quants end in "_XL".
        if (haystack.Contains("minimax")) return DiffusionFamily.MiniMaxH3;
        if (haystack.Contains("wan")) return DiffusionFamily.Wan;
        if (haystack.Contains("ltx")) return DiffusionFamily.Ltx;
        if (haystack.Contains("hunyuan")) return DiffusionFamily.HunyuanVideo;
        if (haystack.Contains("flux")) return DiffusionFamily.Flux;
        if (haystack.Contains("qwen")) return DiffusionFamily.QwenImage;
        if (haystack.Contains("chroma")) return DiffusionFamily.Chroma;
        if (haystack.Contains("z-image") || haystack.Contains("z_image")) return DiffusionFamily.ZImage;
        if (haystack.Contains("sd3") || haystack.Contains("sd_3") || haystack.Contains("stable-diffusion-3"))
            return DiffusionFamily.StableDiffusion3;
        if (haystack.Contains("xl")) return DiffusionFamily.StableDiffusionXl;
        if (haystack.Contains("v1-5") || haystack.Contains("sd15") || haystack.Contains("sd_15")
            || haystack.Contains("v1.5")) return DiffusionFamily.StableDiffusion1;

        return DiffusionFamily.Unknown;
    }

    private DiffusionModelEntry BuildEntry(
        string rootDir,
        DiffusionComponent model,
        List<DiffusionComponent> all,
        List<DiffusionComponent> highNoiseCandidates)
    {
        var dir = Path.GetDirectoryName(model.Path) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(model.Name);

        var split = SplitSuffixRegex().Match(stem);
        if (split.Success)
        {
            stem = stem[..split.Index];
        }

        var quantMatch = QuantSuffixRegex().Match(stem);
        var baseName = quantMatch.Success ? stem[..quantMatch.Index] : stem;
        var quant = quantMatch.Success ? quantMatch.Value.TrimStart('-', '_') : string.Empty;

        // The family is read from the model's path *relative to the model root*, never the
        // absolute path. The absolute path carries the user's own folder names, so a root
        // as ordinary as "D:\AI\Wan Models" would otherwise make every model in the tree -
        // Flux included - classify as Wan, and offer video generation for models that
        // cannot do it.
        var family = ClassifyFamily(model.Name, GetRelativeSegments(rootDir, model.Path));

        // A checkpoint already contains its VAE and encoders. Resolving companions for it
        // would pass flags that override what is baked in, which is a way to make a model
        // that worked stop working.
        if (model.Role == DiffusionComponentRole.Checkpoint)
        {
            return new DiffusionModelEntry
            {
                Model = model,
                Family = family,
                Dir = dir,
                BaseName = baseName,
                Quant = quant
            };
        }

        if (family == DiffusionFamily.MiniMaxH3)
        {
            // H3 loads only its own VAE pair and its own cut of Qwen3-VL (50 layers, no
            // final norm). A Wan VAE or a stock Qwen3-VL in the same tree is a near miss
            // that fails deep in the loader, so only files carrying the family name are
            // candidates and anything else is reported as missing.
            var own = all
                .Where(c => c.Name.Contains("minimax", StringComparison.OrdinalIgnoreCase))
                .ToList();

            return new DiffusionModelEntry
            {
                Model = model,
                Family = family,
                Dir = dir,
                BaseName = baseName,
                Quant = quant,
                Vae = PickBest(own, DiffusionComponentRole.Vae, family, model.Name),
                AudioVae = PickBest(own, DiffusionComponentRole.AudioVae, family, model.Name),
                Llm = PickBest(own, DiffusionComponentRole.Llm, family, model.Name)
            };
        }

        return new DiffusionModelEntry
        {
            Model = model,
            Family = family,
            Dir = dir,
            BaseName = baseName,
            Quant = quant,
            HighNoiseModel = FindHighNoisePartner(model, baseName, highNoiseCandidates),
            Vae = PickBest(all, DiffusionComponentRole.Vae, family, model.Name),
            T5 = PickBest(all, DiffusionComponentRole.T5, family, model.Name),
            ClipL = PickBest(all, DiffusionComponentRole.ClipL, family, model.Name),
            ClipG = PickBest(all, DiffusionComponentRole.ClipG, family, model.Name),
            ClipVision = PickBest(all, DiffusionComponentRole.ClipVision, family, model.Name)
        };
    }

    /// <summary>
    /// Finds the high-noise half of a Wan2.2 A14B pair.
    ///
    /// Matched on the name with the noise token removed, so
    /// "Wan2.2-T2V-A14B-LowNoise-Q8_0" finds "Wan2.2-T2V-A14B-HighNoise-Q8_0" and not the
    /// I2V model sitting in the same folder.
    /// </summary>
    private static DiffusionComponent? FindHighNoisePartner(
        DiffusionComponent model,
        string baseName,
        List<DiffusionComponent> candidates)
    {
        if (candidates.Count == 0)
        {
            return null;
        }

        var lower = model.Name.ToLowerInvariant();
        if (!lower.Contains("lownoise") && !lower.Contains("low_noise") && !lower.Contains("low-noise"))
        {
            return null;
        }

        var wanted = StripNoiseToken(baseName);

        return candidates
            .Select(c => new
            {
                Component = c,
                Stem = StripNoiseToken(StripQuant(Path.GetFileNameWithoutExtension(c.Name)))
            })
            .Where(x => string.Equals(x.Stem, wanted, StringComparison.OrdinalIgnoreCase))
            .Select(x => x.Component)
            .FirstOrDefault();
    }

    private static string StripQuant(string stem)
    {
        var match = QuantSuffixRegex().Match(stem);
        return match.Success ? stem[..match.Index] : stem;
    }

    private static string StripNoiseToken(string value) => value
        .Replace("LowNoise", string.Empty, StringComparison.OrdinalIgnoreCase)
        .Replace("Low_Noise", string.Empty, StringComparison.OrdinalIgnoreCase)
        .Replace("Low-Noise", string.Empty, StringComparison.OrdinalIgnoreCase)
        .Replace("HighNoise", string.Empty, StringComparison.OrdinalIgnoreCase)
        .Replace("High_Noise", string.Empty, StringComparison.OrdinalIgnoreCase)
        .Replace("High-Noise", string.Empty, StringComparison.OrdinalIgnoreCase)
        .Trim('-', '_', ' ');

    /// <summary>
    /// Picks the companion that best fits a model, or nothing when the root holds none.
    ///
    /// Scored rather than taken first-found, because a root with several VAEs in it is
    /// the normal case once more than one family has been downloaded, and handing Wan the
    /// Flux VAE produces a confusing failure deep inside the loader rather than an
    /// obvious one here.
    /// </summary>
    private static DiffusionComponent? PickBest(
        List<DiffusionComponent> all,
        DiffusionComponentRole role,
        DiffusionFamily family,
        string modelName)
    {
        var candidates = all.Where(c => c.Role == role).ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        if (candidates.Count == 1)
        {
            return candidates[0];
        }

        return candidates
            .OrderByDescending(c => ScoreCandidate(c, family, modelName))
            .ThenByDescending(c => c.IsGguf)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .First();
    }

    private static int ScoreCandidate(DiffusionComponent candidate, DiffusionFamily family, string modelName)
    {
        var name = candidate.Name.ToLowerInvariant();
        var model = modelName.ToLowerInvariant();
        var score = 0;

        var familyToken = family switch
        {
            DiffusionFamily.Wan => "wan",
            DiffusionFamily.Flux => "flux",
            DiffusionFamily.QwenImage => "qwen",
            DiffusionFamily.Ltx => "ltx",
            DiffusionFamily.HunyuanVideo => "hunyuan",
            DiffusionFamily.MiniMaxH3 => "minimax",
            DiffusionFamily.StableDiffusion3 => "sd3",
            DiffusionFamily.StableDiffusionXl => "xl",
            DiffusionFamily.Chroma => "chroma",
            _ => string.Empty
        };

        if (familyToken.Length > 0 && name.Contains(familyToken))
        {
            score += 10;
        }

        // Within a family the version has to agree as well: Wan2.2 TI2V 5B is the one Wan
        // that wants wan2.2_vae, and every other Wan wants wan_2.1_vae. Matching the
        // version token is what keeps those apart.
        foreach (var version in (string[])["2.2", "2_2", "2.1", "2_1", "3.5", "1.5"])
        {
            if (model.Contains(version) && name.Contains(version))
            {
                score += 5;
            }
        }

        // Wan conditions on umT5 and nothing else in a Wan tree is one. A umT5 encoder
        // named the way its model card names it - "umt5-xxl-encoder-Q5_K_M.gguf" - carries
        // no family token, so it scores the same as a Flux T5-v1.1 encoder sitting beside
        // it and loses the alphabetical tie-break to "t5-v1_1-...". Wan then conditions on
        // the wrong encoder and emits noise, with nothing in the failure pointing back at
        // the file name. Same shape of trap as the Flux VAE below.
        if (family == DiffusionFamily.Wan
            && candidate.Role == DiffusionComponentRole.T5
            && (name.Contains("umt5") || name.Contains("mt5")))
        {
            score += 8;
        }

        // The Flux VAE ships as a bare "ae.safetensors" with nothing to match on.
        if (family == DiffusionFamily.Flux && (name == "ae.safetensors" || name.StartsWith("ae.")))
        {
            score += 8;
        }

        return score;
    }

    private static List<string> GetRelativeSegments(string rootDir, string fullPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(fullPath) ?? rootDir;
            var relative = Path.GetRelativePath(rootDir, dir);

            if (string.IsNullOrEmpty(relative) || relative == ".")
            {
                return [];
            }

            return [.. relative.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries)];
        }
        catch (ArgumentException)
        {
            return [];
        }
    }
}
