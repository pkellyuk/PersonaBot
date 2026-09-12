using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Automaton.Core.Services.ComputerUse;

namespace Automaton.CuEval;

/// <summary>What a model was asked, what it said, and what it cost.</summary>
public sealed record ModelAnswer(string Text, TimeSpan Elapsed, int PromptTokens, int CompletionTokens);

/// <summary>
/// One vision question to a chat-completions endpoint.
///
/// Deliberately not the app's provider stack: an eval that shares plumbing with the
/// thing it measures cannot be trusted when the plumbing changes, and every endpoint
/// worth testing — DeepSeek, llama-server, anything else — speaks the same
/// OpenAI-compatible shape.
/// </summary>
public interface IModelClient
{
    string Name { get; }

    /// <summary>The region and grid the next image will show. Only the stubs care.</summary>
    void Frame(ScreenRect region, int rows, int columns)
    {
    }

    Task<ModelAnswer> AskAsync(string systemPrompt, string question, byte[] image, string mediaType, CancellationToken cancel);
}

public sealed class HttpModelClient : IModelClient
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(3) };
    private readonly string _endpoint;
    private readonly string _model;

    public HttpModelClient(string endpoint, string model, string? apiKey)
    {
        _endpoint = endpoint;
        _model = model;
        Name = model;

        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }
    }

    public string Name { get; }

    public async Task<ModelAnswer> AskAsync(string systemPrompt, string question, byte[] image, string mediaType, CancellationToken cancel)
    {
        var payload = new
        {
            model = _model,
            temperature = 0,
            max_tokens = 200,
            messages = new object[]
            {
                new { role = "system", content = systemPrompt },
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "image_url", image_url = new { url = $"data:{mediaType};base64,{Convert.ToBase64String(image)}" } },
                        new { type = "text", text = question }
                    }
                }
            }
        };

        var clock = Stopwatch.StartNew();

        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync(_endpoint, content, cancel);
        var body = await response.Content.ReadAsStringAsync(cancel);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"{(int)response.StatusCode} from {_endpoint}: {body[..Math.Min(400, body.Length)]}");
        }

        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;

        var text = root.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? string.Empty;
        var prompt = 0;
        var completion = 0;

        if (root.TryGetProperty("usage", out var usage))
        {
            prompt = usage.TryGetProperty("prompt_tokens", out var p) ? p.GetInt32() : 0;
            completion = usage.TryGetProperty("completion_tokens", out var c) ? c.GetInt32() : 0;
        }

        return new ModelAnswer(text.Trim(), clock.Elapsed, prompt, completion);
    }
}

/// <summary>
/// A stand-in model, for proving the harness itself scores correctly before any real
/// model or API key is involved.
///
/// "oracle" answers from the ground truth and should score every target a hit;
/// "blind" always answers dead centre and should miss almost everything. If those two
/// do not come out that way, the harness is measuring itself wrong and no run against
/// a real model means anything.
/// </summary>
public sealed class StubModelClient : IModelClient
{
    private readonly bool _oracle;
    private readonly ScreenRect _truth;
    private ScreenRect _frame;
    private int _rows = 1;
    private int _columns = 1;

    public StubModelClient(bool oracle, ScreenRect truth, ScreenRect frame)
    {
        _oracle = oracle;
        _truth = truth;
        _frame = frame;
        Name = oracle ? "stub-oracle" : "stub-blind";
    }

    public string Name { get; }

    /// <summary>The oracle answers in the frame it is being shown, which changes as a descent zooms.</summary>
    public void Frame(ScreenRect region, int rows, int columns)
    {
        _frame = region;
        _rows = rows;
        _columns = columns;
    }

    public Task<ModelAnswer> AskAsync(string systemPrompt, string question, byte[] image, string mediaType, CancellationToken cancel)
    {
        var (x, y) = _oracle ? TruthFraction() : (0.5, 0.5);

        // Answered in whichever form the question asked for, with the chattiness of a
        // real reply so the parser is exercised rather than flattered.
        var answer = question.Contains("label", StringComparison.OrdinalIgnoreCase) && !question.Contains("fraction", StringComparison.OrdinalIgnoreCase)
            ? $"Looking at the markers, the one on the target is {StubLabel(x, y, _rows, _columns)}."
            : $"The target's centre is at about {x:0.000},{y:0.000} of the image.";

        return Task.FromResult(new ModelAnswer(answer, TimeSpan.FromMilliseconds(1), 0, 0));
    }

    /// <summary>Where the truth sits in the frame now on screen, clamped to it.</summary>
    private (double X, double Y) TruthFraction()
    {
        var centreX = _truth.X + _truth.Width / 2.0;
        var centreY = _truth.Y + _truth.Height / 2.0;
        return (Math.Clamp((centreX - _frame.X) / _frame.Width, 0, 1), Math.Clamp((centreY - _frame.Y) / _frame.Height, 0, 1));
    }

    /// <summary>
    /// The grid label nearest a fraction of the view. Needs the real grid: a stub that
    /// answers for a 3x4 grid while the descent has switched to 4x4 is not an oracle,
    /// and its misses would look like the method failing.
    /// </summary>
    private static string StubLabel(double x, double y, int rows, int columns)
    {
        var column = (int)Math.Round(x * columns) + 1;
        var row = (char)('A' + (int)Math.Round(y * rows));
        return $"{row}{column}";
    }
}
