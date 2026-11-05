using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Automaton.AI.Interfaces;
using Automaton.AI.Providers;
using Automaton.AI.Services;
using Automaton.Cli.Services;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class ProviderLifetimeTests
{
    private const string Reply = """{"choices":[{"message":{"role":"assistant","content":"Pooled reply"},"finish_reason":"stop"}]}""";
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static ProviderConfig Config(string? key = null) => new() { Type = "openai-compatible", BaseUrl = "http://127.0.0.1:12345/v1", ApiKey = key };
    private static Task<AIResponse> Ask(IAIProvider provider, CancellationToken token = default, Action<string>? delta = null) =>
        provider.GenerateResponseAsync([], [], "fixture-model", cancellationToken: token, textDeltaCallback: delta);

    [Fact]
    public async Task Many_provider_handles_reuse_the_real_connection_without_sharing_credentials_or_cookies()
    {
        var received = new ConcurrentQueue<(string Connection, string Authorization, string Cookie, string Model)>();
        var builder = WebApplication.CreateSlimBuilder(); builder.Logging.ClearProviders(); builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        await using var server = builder.Build();
        server.Run(async context =>
        {
            using var body = await JsonDocument.ParseAsync(context.Request.Body);
            received.Enqueue((context.Connection.Id, context.Request.Headers.Authorization.ToString(), context.Request.Headers.Cookie.ToString(), body.RootElement.GetProperty("model").GetString()!));
            context.Response.Headers.SetCookie = "provider_cookie=private; Path=/";
            context.Response.ContentType = "application/json"; await context.Response.WriteAsync(Reply);
        });
        await server.StartAsync();
        await using var owner = new CliOwnedProviderFactory(NullLoggerFactory.Instance);
        for (var i = 0; i < 24; i++)
        {
            var config = Config(i % 3 == 0 ? null : "key-" + i);
            config.BaseUrl = server.Urls.Single() + (i % 2 == 0 ? "/v1" : "/other/v1");
            var provider = owner.CreateProvider("selection-" + i, config);
            var reply = await provider.GenerateResponseAsync([], [], "model-" + i);
            Assert.Equal("Pooled reply", reply.Text);
        }
        var requests = received.ToArray(); Assert.Equal(24, requests.Length); Assert.Single(requests.Select(request => request.Connection).Distinct());
        for (var i = 0; i < requests.Length; i++)
        {
            Assert.Equal(i % 3 == 0 ? "" : "Bearer key-" + i, requests[i].Authorization);
            Assert.Empty(requests[i].Cookie); Assert.Equal("model-" + i, requests[i].Model);
        }
    }

    [Fact]
    public async Task Provider_settings_are_frozen_without_mutating_the_borrowed_client_defaults()
    {
        var seen = new List<(string? Key, string Url, string Value)>();
        using var handler = new Handler(async (request, token) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            seen.Add((request.Headers.Authorization?.ToString(), request.RequestUri!.ToString(), body.RootElement.GetProperty("test_parameter").GetString()!));
            return new(HttpStatusCode.OK) { Content = new StringContent(Reply) };
        });
        var client = new HttpClient(handler); await using var owner = new CliOwnedProviderFactory(NullLoggerFactory.Instance, client: client);
        var config = Config("first-key");
        IAIProvider first;
        using (var source = JsonDocument.Parse("\"original\""))
        {
            config.RequestParameters["test_parameter"] = source.RootElement;
            first = owner.CreateProvider("first", config);
        }
        config.ApiKey = "second-key"; config.BaseUrl = "http://127.0.0.1:23456/v1";
        config.RequestParameters["test_parameter"] = JsonSerializer.SerializeToElement("edited");
        await Ask(first); await Ask(owner.CreateProvider("second", config));
        Assert.Equal(("Bearer first-key", "http://127.0.0.1:12345/v1/chat/completions", "original"), seen[0]);
        Assert.Equal(("Bearer second-key", "http://127.0.0.1:23456/v1/chat/completions", "edited"), seen[1]);
        Assert.Null(client.DefaultRequestHeaders.Authorization);
    }

    [Fact]
    public async Task Disposing_the_owner_cancels_and_drains_active_requests_before_disposing_the_pool_once()
    {
        var entered = Signal(); var cancelled = Signal(); var release = Signal();
        var handler = new Handler(async (_, token) =>
        {
            entered.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); return new(HttpStatusCode.OK); }
            finally { cancelled.SetResult(); await release.Task; }
        });
        var owner = new CliOwnedProviderFactory(NullLoggerFactory.Instance, client: new HttpClient(handler));
        var provider = owner.CreateProvider("held", Config()); var request = Ask(provider); await entered.Task;
        var first = owner.DisposeAsync().AsTask(); var second = owner.DisposeAsync().AsTask();
        try
        {
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.Same(first, second); Assert.False(first.IsCompleted); Assert.Equal(0, handler.Disposals);
            Assert.ThrowsAny<OperationCanceledException>(() => owner.CreateProvider("late", Config()));
        }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request); await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, handler.Disposals); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Ask(provider));
    }

    [Fact]
    public async Task Caller_cancellation_does_not_close_the_shared_pool_for_other_calls()
    {
        var entered = Signal(); var calls = 0;
        var handler = new Handler(async (_, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1) { entered.SetResult(); await Task.Delay(Timeout.Infinite, token); }
            return new(HttpStatusCode.OK) { Content = new StringContent(Reply) };
        });
        await using var owner = new CliOwnedProviderFactory(NullLoggerFactory.Instance, client: new HttpClient(handler));
        var provider = owner.CreateProvider("reuse", Config()); using var caller = new CancellationTokenSource();
        var request = Ask(provider, caller.Token); await entered.Task; caller.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        Assert.Equal("Pooled reply", (await Ask(provider)).Text); Assert.Equal(2, calls); Assert.Equal(0, handler.Disposals);
    }

    [Fact]
    public async Task The_application_owns_requests_that_were_started_without_a_turn_or_hosted_callback()
    {
        var app = new Automaton.Cli.Services.Application(new AppConfig());
        var services = (IServiceProvider)typeof(Automaton.Cli.Services.Application).GetField("_serviceProvider", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(app)!;
        var factory = services.GetRequiredService<IProviderFactory>();
        var entered = Signal();
        var builder = WebApplication.CreateSlimBuilder(); builder.Logging.ClearProviders(); builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        await using var server = builder.Build(); server.Run(async context => { entered.SetResult(); await Task.Delay(Timeout.Infinite, context.RequestAborted); }); await server.StartAsync();
        var config = Config(); config.BaseUrl = server.Urls.Single() + "/v1";
        var request = Ask(factory.CreateProvider("application-owned", config)); await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await app.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        Assert.ThrowsAny<OperationCanceledException>(() => factory.CreateProvider("after-shutdown", config));
    }

    [Fact]
    public async Task Error_response_content_is_disposed_even_when_cancellation_interrupts_its_body()
    {
        var entered = Signal(); var content = new HeldContent(entered);
        var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = content }));
        await using var owner = new CliOwnedProviderFactory(NullLoggerFactory.Instance, client: new HttpClient(handler));
        using var caller = new CancellationTokenSource(); var request = Ask(owner.CreateProvider("error-body", Config()), caller.Token, _ => { });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3)); caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(TimeSpan.FromSeconds(3))); Assert.True(content.Disposed);
    }

    [Fact]
    public async Task Shared_factories_borrow_clients_and_keep_mock_budget_accounting_enabled()
    {
        var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Reply) }));
        using var client = new HttpClient(handler);
        var factory = new ProviderFactory(NullLoggerFactory.Instance, client);
        await Ask(factory.CreateProvider("borrowed", Config("borrowed-key"))); Assert.Equal(0, handler.Disposals);
        await Ask(new LlamaCppHttpProvider(client, Config().BaseUrl!, null)); Assert.Equal(0, handler.Disposals);
        await using var owner = new CliOwnedProviderFactory(NullLoggerFactory.Instance);
        var guarded = new CliBudgetedProviderFactory(owner).CreateProvider("mock", new() { Type = "mock" });
        await using var budget = new CliExecutionBudget(new(1, 8, 100000), default); using var scope = ExecutionBudgetScope.Enter(budget);
        await Ask(guarded); Assert.Equal(1, budget.Usage.Requests); await Assert.ThrowsAsync<CliExecutionBudgetExceededException>(() => Ask(guarded));
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        internal int Disposals;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
        protected override void Dispose(bool disposing) { if (disposing) Interlocked.Increment(ref Disposals); base.Dispose(disposing); }
    }
    private sealed class HeldContent(TaskCompletionSource entered) : HttpContent
    {
        internal bool Disposed;
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new NotSupportedException();
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, cancellationToken); }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }
}
