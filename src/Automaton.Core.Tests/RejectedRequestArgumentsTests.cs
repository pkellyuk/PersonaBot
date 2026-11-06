using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Automaton.AI.Interfaces;
using Automaton.AI.Providers;
using Automaton.AI.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// Azure answers 400 to a field it does not know, and a chat on thinking level Off sends two
/// that only llama-server reads (30 Oct 2026). The endpoint names the field; the request goes
/// again without it.
/// </summary>
public sealed class RejectedRequestArgumentsTests
{
    private const string AzureRefusal =
        "{\"error\":{\"code\":\"unrecognized_request_argument\",\"message\":\"Unrecognized request argument supplied: chat_template_kwargs\",\"details\":\"Unrecognized request argument supplied: chat_template_kwargs\"}}";

    private const string TokenLimitRefusal =
        "{\"error\":{\"message\":\"Unsupported parameter: 'max_tokens' is not supported with this model. Use 'max_completion_tokens' instead.\",\"type\":\"invalid_request_error\",\"param\":\"max_tokens\",\"code\":\"unsupported_parameter\"}}";

    private const string TemperatureRefusal =
        "{\"error\":{\"message\":\"Unsupported value: 'temperature' does not support 0.2 with this model. Only the default (1) value is supported.\",\"type\":\"invalid_request_error\",\"param\":\"temperature\",\"code\":\"unsupported_value\"}}";

    private const string Reply =
        "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"hello\"},\"finish_reason\":\"stop\"}]}";

    private static readonly string[] Optional = { "chat_template_kwargs", "reasoning_effort", "reasoning_budget_tokens" };

    [Fact]
    public void AzuresRefusal_NamesTheField()
    {
        Assert.Equal(new[] { "chat_template_kwargs" }, RejectedRequestArguments.Named(AzureRefusal, Optional));
    }

    [Theory]
    [InlineData("{\"error\":{\"message\":\"Unknown parameter: 'reasoning_budget_tokens'.\"}}", "reasoning_budget_tokens")]
    [InlineData("{\"error\":{\"message\":\"Unsupported parameter: 'reasoning_effort'\"}}", "reasoning_effort")]
    public void OpenAisWordingForTheSameRefusal_NamesTheField(string body, string expected)
    {
        Assert.Equal(new[] { expected }, RejectedRequestArguments.Named(body, Optional));
    }

    [Theory]
    [InlineData("{\"error\":{\"message\":\"context length exceeded by chat_template_kwargs\"}}")]
    [InlineData("{\"error\":{\"message\":\"Unrecognized request argument supplied: logit_bias\"}}")]
    [InlineData("")]
    [InlineData(null)]
    public void AnyOther400_NamesNothing(string? body)
    {
        Assert.Empty(RejectedRequestArguments.Named(body, Optional));
    }

    [Fact]
    public async Task AChatOnThinkingOff_GetsItsReplyFromAnEndpointThatRefusesItsFields_AndDoesNotAskTwice()
    {
        // As Azure does: refuses the first unknown field it reaches, one per answer.
        var strict = new[] { "chat_template_kwargs", "reasoning_budget_tokens" };
        using var server = new FakeEndpoint(body =>
        {
            var refused = strict.FirstOrDefault(field => JsonDocument.Parse(body).RootElement.TryGetProperty(field, out _));
            return refused == null
                ? (200, "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"hello\"},\"finish_reason\":\"stop\"}]}")
                : (400, AzureRefusal.Replace("chat_template_kwargs", refused));
        });

        var config = ReasoningEffortSettings.ApplyTo(new ProviderConfig(), ReasoningEffortSettings.None);
        Task<AIResponse> Ask() => new LlamaCppHttpProvider(server.BaseUrl, null, config.RequestParameters).GenerateResponseAsync(
            new List<Message> { new() { Id = "u", Role = "user", Content = "hi" } },
            new Dictionary<string, JsonSchema>(),
            "DeepSeek-V4-Flash");

        var reply = await Ask();

        Assert.Equal("hello", reply.Text);
        Assert.Equal(3, server.Requests.Count);
        var accepted = JsonDocument.Parse(server.Requests[^1]).RootElement;
        Assert.False(accepted.TryGetProperty("chat_template_kwargs", out _));
        Assert.False(accepted.TryGetProperty("reasoning_budget_tokens", out _));

        // The field every endpoint of this kind understands stays: thinking is still off.
        Assert.Equal("none", accepted.GetProperty("reasoning_effort").GetString());

        // A new provider, as the next turn builds, goes straight to the request that works.
        await Ask();
        Assert.Equal(4, server.Requests.Count);
    }

    [Fact]
    public async Task AModelThatWantsMaxCompletionTokens_GetsThem_AndItsNeighbourKeepsMaxTokens()
    {
        // One Azure address, two deployments, and GPT 6.1 refuses one field per answer.
        using var server = new FakeEndpoint(body =>
        {
            var request = JsonDocument.Parse(body).RootElement;
            if (request.GetProperty("model").GetString() != "gpt-6.1-terra")
            {
                return (200, Reply);
            }

            if (request.TryGetProperty("max_tokens", out _))
            {
                return (400, TokenLimitRefusal);
            }

            return request.TryGetProperty("temperature", out _) ? (400, TemperatureRefusal) : (200, Reply);
        });

        Task<AIResponse> Ask(string model) => new LlamaCppHttpProvider(server.BaseUrl, null).GenerateResponseAsync(
            new List<Message> { new() { Id = "u", Role = "user", Content = "hi" } },
            new Dictionary<string, JsonSchema>(),
            model,
            temperature: 0.2,
            maxTokens: 500);

        var reply = await Ask("gpt-6.1-terra");

        Assert.Equal("hello", reply.Text);
        Assert.Equal(3, server.Requests.Count);
        var accepted = JsonDocument.Parse(server.Requests[^1]).RootElement;
        Assert.Equal(500, accepted.GetProperty("max_completion_tokens").GetInt32());
        Assert.False(accepted.TryGetProperty("max_tokens", out _));
        Assert.False(accepted.TryGetProperty("temperature", out _));

        // The next turn goes straight to the request that works.
        await Ask("gpt-6.1-terra");
        Assert.Equal(4, server.Requests.Count);

        await Ask("DeepSeek-V4-Flash");
        Assert.Equal(5, server.Requests.Count);
        var neighbour = JsonDocument.Parse(server.Requests[^1]).RootElement;
        Assert.Equal(500, neighbour.GetProperty("max_tokens").GetInt32());
        Assert.Equal(0.2, neighbour.GetProperty("temperature").GetDouble());
    }

    [Fact]
    public async Task ARefusalThatComesBackAfterTheChange_ReachesTheChatInsteadOfLooping()
    {
        using var server = new FakeEndpoint(_ => (400, TokenLimitRefusal));
        var provider = new LlamaCppHttpProvider(server.BaseUrl, null);

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => provider.GenerateResponseAsync(
            new List<Message> { new() { Id = "u", Role = "user", Content = "hi" } },
            new Dictionary<string, JsonSchema>(),
            "model",
            maxTokens: 500));

        Assert.Contains("max_completion_tokens", failure.Message);
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task ARefusalOfAnythingElse_StillReachesTheChat()
    {
        using var server = new FakeEndpoint(_ => (400, "{\"error\":{\"message\":\"Unrecognized request argument supplied: logit_bias\"}}"));
        var provider = new LlamaCppHttpProvider(server.BaseUrl, null);

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => provider.GenerateResponseAsync(
            new List<Message> { new() { Id = "u", Role = "user", Content = "hi" } },
            new Dictionary<string, JsonSchema>(),
            "model"));

        Assert.Contains("logit_bias", failure.Message);
        Assert.Single(server.Requests);
    }

    /// <summary>Just enough HTTP on a local port, so the real provider sends its real request.</summary>
    private sealed class FakeEndpoint : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Func<string, (int Status, string Body)> _answer;
        private readonly CancellationTokenSource _stop = new();

        public FakeEndpoint(Func<string, (int Status, string Body)> answer)
        {
            _answer = answer;
            _listener.Start();
            BaseUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/v1";
            _ = Task.Run(ServeAsync);
        }

        public string BaseUrl { get; }

        public List<string> Requests { get; } = new();

        private async Task ServeAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var stream = client.GetStream();
                    var body = await ReadBodyAsync(stream);
                    Requests.Add(body);
                    var (status, answer) = _answer(body);
                    var bytes = Encoding.UTF8.GetBytes(answer);
                    var head = $"HTTP/1.1 {status} {(status == 200 ? "OK" : "Bad Request")}\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
                    await stream.WriteAsync(bytes);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        private static async Task<string> ReadBodyAsync(NetworkStream stream)
        {
            var received = new MemoryStream();
            var buffer = new byte[8192];
            while (true)
            {
                var read = await stream.ReadAsync(buffer);
                received.Write(buffer, 0, read);
                var text = Encoding.UTF8.GetString(received.ToArray());
                var split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (split < 0)
                {
                    continue;
                }

                var length = text[..split].Split("\r\n")
                    .First(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    .Split(':')[1].Trim();
                if (received.Length >= split + 4 + int.Parse(length))
                {
                    return text[(split + 4)..];
                }
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }
    }
}
