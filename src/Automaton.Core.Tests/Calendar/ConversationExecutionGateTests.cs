using System;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Core.Tests.Calendar;

/// <summary>
/// A scheduled run and a foreground turn on the same chat must not interleave their load/save;
/// different chats must not block each other.
/// </summary>
public sealed class ConversationExecutionGateTests
{
    [Fact]
    public async Task SameConversation_IsSerialised()
    {
        var id = Guid.NewGuid().ToString();
        var first = await ConversationExecutionGate.EnterAsync(id, CancellationToken.None);
        var second = ConversationExecutionGate.EnterAsync(id, CancellationToken.None);

        await Task.Delay(50);
        Assert.False(second.IsCompleted);

        first.Dispose();
        using var lease = await second.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(lease);
    }

    [Fact]
    public async Task DifferentConversations_DoNotBlockEachOther()
    {
        using var first = await ConversationExecutionGate.EnterAsync(Guid.NewGuid().ToString(), CancellationToken.None);
        using var second = await ConversationExecutionGate.EnterAsync(Guid.NewGuid().ToString(), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(second);
    }

    [Fact]
    public async Task DisposingTwice_ReleasesOnce()
    {
        var id = Guid.NewGuid().ToString();
        var lease = await ConversationExecutionGate.EnterAsync(id, CancellationToken.None);
        lease.Dispose();
        lease.Dispose();

        using var again = await ConversationExecutionGate.EnterAsync(id, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        var blocked = ConversationExecutionGate.EnterAsync(id, CancellationToken.None);
        await Task.Delay(50);
        Assert.False(blocked.IsCompleted, "a double dispose must not over-release the gate");
    }

    [Fact]
    public async Task Cancellation_WhileWaiting_Throws()
    {
        var id = Guid.NewGuid().ToString();
        using var held = await ConversationExecutionGate.EnterAsync(id, CancellationToken.None);
        using var cts = new CancellationTokenSource(50);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ConversationExecutionGate.EnterAsync(id, cts.Token));
    }
}
