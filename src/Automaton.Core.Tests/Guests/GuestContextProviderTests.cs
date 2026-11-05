using System.Collections.Generic;
using System.Linq;
using Automaton.Core.Interfaces;
using Automaton.Core.Services.Goals;
using Automaton.Core.Services.Guests;
using Automaton.Core.Services.RequestContext;
using Automaton.Core.Services.TaskLists;
using Xunit;

namespace Automaton.Core.Tests.Guests;

/// <summary>"The LLM knows they are the guest": what each request is told, and what a guest's turn is not given.</summary>
/// <remarks>In the goal tests' collection: both swap the process-wide provider list.</remarks>
[Collection("goal-tool-services")]
public sealed class GuestContextProviderTests
{
    private static ToolContext Context(GuestTurn? guest, params Message[] messages) => new()
    {
        SessionId = "session-1",
        ConversationStateId = "state-1",
        Guest = guest,
        Messages = messages.ToList(),
    };

    [Fact]
    public void A_guest_turn_names_the_guest_and_says_there_are_no_tools()
    {
        var text = new GuestContextProvider().BuildTransientContext(
            Context(new GuestTurn("inv-1", "Alice"), new Message { Role = "user", Content = "[Guest Alice] hi" }),
            new List<string>());

        Assert.NotNull(text);
        Assert.Contains("from Alice, a guest - not the owner", text);
        Assert.Contains("[Guest Alice]", text);
        Assert.Contains("no tools", text);
        Assert.Contains("Do not reveal the owner's private information", text);
    }

    [Fact]
    public void The_owner_turn_in_a_chat_with_guests_is_marked_as_the_owner()
    {
        var text = new GuestContextProvider().BuildTransientContext(
            Context(null, new Message { Role = "user", Content = "[Guest Alice] hi" }, new Message { Role = "user", Content = "owner here" }),
            new List<string>());

        Assert.Equal(GuestContextProvider.OwnerTurnNote, text);
    }

    [Fact]
    public void A_chat_that_never_had_guests_gets_nothing()
    {
        var text = new GuestContextProvider().BuildTransientContext(
            Context(null, new Message { Role = "user", Content = "hello" }),
            new List<string>());

        Assert.Null(text);
    }

    [Fact]
    public void A_guest_turn_is_not_given_the_owners_goals_or_task_list()
    {
        Assert.True(RequestContextProviders.IsGuestSafe(new GuestContextProvider()));
        Assert.True(RequestContextProviders.IsGuestSafe(new VerbosityContextProvider()));
        Assert.False(RequestContextProviders.IsGuestSafe(new GoalDigestProvider()));
        Assert.False(RequestContextProviders.IsGuestSafe(new TaskListContextProvider()));
    }

    [Fact]
    public void Withheld_providers_are_not_even_asked_on_a_guest_turn()
    {
        var spy = new SpyProvider();
        RequestContextProviders.Use(new IRequestContextProvider[] { spy, new GuestContextProvider() });
        try
        {
            var guestTurn = RequestContextProviders.Build(Context(new GuestTurn("inv-1", "Alice"), new Message { Role = "user", Content = "[Guest Alice] hi" }), new List<string>());
            Assert.Equal(0, spy.Calls);
            Assert.Contains("[Guest turn]", guestTurn);

            var ownerTurn = RequestContextProviders.Build(Context(null, new Message { Role = "user", Content = "hello" }), new List<string>());
            Assert.Equal(1, spy.Calls);
            Assert.Equal("owner's goals", ownerTurn);
        }
        finally
        {
            RequestContextProviders.Use(null);
        }
    }

    [Fact]
    public void The_instruction_rides_on_the_request_and_never_in_the_saved_messages()
    {
        var context = Context(new GuestTurn("inv-1", "Alice"), new Message { Id = "u1", Role = "user", Content = "[Guest Alice] hi" });

        var request = RequestContextProviders.Apply(context, new List<string>());

        Assert.Contains("[Guest turn]", request.Last().Content);
        Assert.Equal("[Guest Alice] hi", context.Messages.Single().Content);
    }

    private sealed class SpyProvider : IRequestContextProvider
    {
        public int Calls { get; private set; }

        public string? BuildTransientContext(ToolContext context, IReadOnlyCollection<string> toolIds)
        {
            Calls++;
            return "owner's goals";
        }
    }
}
