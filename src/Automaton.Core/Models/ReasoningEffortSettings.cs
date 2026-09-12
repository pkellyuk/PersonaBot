using System.Text.Json;
using Automaton.Core.Services;

namespace Automaton.Core.Models;

/// <summary>
/// The per-chat thinking level, and how it reaches the model.
///
/// A chat stores nothing but a level string; the request fields are derived here so the
/// local chat path and the remote-driven one cannot drift apart. Null or blank means the
/// chat has never touched the control, and the provider's own configured parameters are
/// left exactly as the user set them in Settings.
///
/// llama-server reads <c>reasoning_effort: "none"</c> as "no thinking, and discard the
/// effort the server was started with", which is what makes an explicit Off meaningful on
/// a server launched with thinking on. The same value is repeated inside
/// <c>chat_template_kwargs</c> because some chat templates read it from there instead.
/// </summary>
public static class ReasoningEffortSettings
{
    public const string None = "none";
    public const string Low = "low";
    public const string Medium = "medium";
    public const string High = "high";

    /// <summary>
    /// A rung above <see cref="High"/>. llama.cpp interpolates the level into the model's
    /// Jinja chat template, so which levels mean anything is a property of that template
    /// rather than of any standard: templates that do not branch on <c>xhigh</c> simply
    /// ignore it. Automaton offers it because the servers this app is pointed at are
    /// started at it - see the shared-server note in AUTOMATONPLAN.md.
    /// </summary>
    public const string XHigh = "xhigh";

    /// <summary>
    /// The order the chat-area control steps through on each click: rising effort, then off.
    /// </summary>
    public static readonly IReadOnlyList<string> CycleOrder = new[] { Low, Medium, High, XHigh, None };

    /// <summary>
    /// Trims and lower-cases a stored or wire value, returning null for anything that is
    /// not a known level. Unknown values are dropped rather than forwarded: a typo in a
    /// synced chat must not silently become a request field.
    /// </summary>
    public static string? Normalize(string? effort)
    {
        if (string.IsNullOrWhiteSpace(effort))
        {
            return null;
        }

        var trimmed = effort.Trim().ToLowerInvariant();
        if (trimmed != None && trimmed != Low && trimmed != Medium && trimmed != High && trimmed != XHigh)
        {
            AutomatonDebug.LogWarning($"[ReasoningEffortSettings] Discarding unknown reasoning effort '{effort}'");
            return null;
        }

        return trimmed;
    }

    /// <summary>
    /// The level after this one in the cycle. An unset level starts the cycle at its head.
    /// </summary>
    public static string Next(string? current)
    {
        var normalized = Normalize(current);
        if (normalized == null)
        {
            return CycleOrder[0];
        }

        var index = CycleOrder.ToList().IndexOf(normalized);
        return CycleOrder[(index + 1) % CycleOrder.Count];
    }

    /// <summary>
    /// A copy of <paramref name="config"/> whose request parameters carry
    /// <paramref name="effort"/>. The original is never mutated - it belongs to the loaded
    /// app config, which every other chat shares. Returns the original instance when there
    /// is no level to apply, so the no-override path allocates nothing.
    /// </summary>
    public static ProviderConfig ApplyTo(ProviderConfig config, string? effort)
    {
        if (config == null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        var normalized = Normalize(effort);
        if (normalized == null)
        {
            return config;
        }

        AutomatonDebug.Log($"[ReasoningEffortSettings] Enter {nameof(ApplyTo)} - effort={normalized}, existingParameters={config.RequestParameters?.Count ?? 0}");

        var parameters = config.RequestParameters == null
            ? new Dictionary<string, JsonElement>()
            : new Dictionary<string, JsonElement>(config.RequestParameters);

        parameters["reasoning_effort"] = JsonSerializer.SerializeToElement(normalized);
        parameters["chat_template_kwargs"] = BuildChatTemplateKwargs(config, normalized);

        // Only the Off level asserts a budget. Any other level leaves the server's own
        // budget alone, because a number chosen here would silently cap a model the user
        // deliberately started with room to think.
        if (normalized == None)
        {
            parameters["reasoning_budget_tokens"] = JsonSerializer.SerializeToElement(0);
        }

        var applied = new ProviderConfig
        {
            Type = config.Type,
            ApiKey = config.ApiKey,
            BaseUrl = config.BaseUrl,
            DefaultModel = config.DefaultModel,
            MaxContextTokens = config.MaxContextTokens,
            MaxOutputTokens = config.MaxOutputTokens,
            Enabled = config.Enabled,
            RequestParameters = parameters
        };

        AutomatonDebug.Log($"[ReasoningEffortSettings] Exit {nameof(ApplyTo)} - parameters={parameters.Count}");
        return applied;
    }

    /// <summary>
    /// The template arguments, keeping any keys the provider was already configured with so
    /// a hand-written kwarg is not lost the moment the user clicks the effort control.
    /// </summary>
    private static JsonElement BuildChatTemplateKwargs(ProviderConfig config, string normalized)
    {
        var kwargs = new Dictionary<string, object?>();

        if (config.RequestParameters != null &&
            config.RequestParameters.TryGetValue("chat_template_kwargs", out var existing) &&
            existing.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in existing.EnumerateObject())
            {
                kwargs[property.Name] = property.Value;
            }
        }

        kwargs["enable_thinking"] = normalized != None;
        kwargs["reasoning_effort"] = normalized;

        return JsonSerializer.SerializeToElement(kwargs);
    }
}
