using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Core.Tests;

public sealed class ExecutionBudgetScopeTests
{
    [Fact]
    public async Task Optional_scopes_flow_to_children_and_restore_the_parent_without_leaking_into_the_caller()
    {
        Assert.Null(ExecutionBudgetScope.Current); var outer = new Budget(); var inner = new Budget();
        using (ExecutionBudgetScope.Enter(outer))
        {
            Assert.Same(outer, await Task.Run(() => ExecutionBudgetScope.Current));
            using (ExecutionBudgetScope.Enter(inner)) Assert.Same(inner, ExecutionBudgetScope.Current);
            Assert.Same(outer, ExecutionBudgetScope.Current);
        }
        Assert.Null(ExecutionBudgetScope.Current);
    }
    [Fact]
    public void Context_operation_tokens_are_independent_while_shared_conversation_and_callback_references_are_preserved()
    {
        var original = new ToolContext { SessionId = "session", Directory = "folder", AskPermissionCallback = _ => Task.CompletedTask };
        using var stop = new CancellationTokenSource(); var operation = original.WithCancellation(stop.Token);
        Assert.NotSame(original, operation); Assert.Same(original.Messages, operation.Messages); Assert.Same(original.AskPermissionCallback, operation.AskPermissionCallback);
        Assert.Equal(original.SessionId, operation.SessionId); Assert.Equal(original.Directory, operation.Directory);
        stop.Cancel(); Assert.True(operation.CancellationToken.IsCancellationRequested); Assert.False(original.CancellationToken.IsCancellationRequested);
    }
    private sealed class Budget : IExecutionBudget
    {
        public CancellationToken Token => default;
        public void Check() { }
        public void BeforeModelRequest() { }
        public IModelExecution BeginModel(List<Message> messages, Dictionary<string, JsonSchema> tools, int? maximumOutputTokens, CancellationToken token) => throw new NotSupportedException();
    }
}
