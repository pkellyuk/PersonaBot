using PersonaBot;
using Xunit;

[Collection(SessionCollection.Name)]
public sealed class ActivityLogTests
{
    [Fact]
    public void ChatActionsAppearWhileRunningAndKeepTheirOutcomesAfterChatDeletion()
    {
        var persona = new PersonaStore().Get("researcher");
        var chats = new ChatStore(persona.ProjectId);
        var original = chats.ActiveId;
        var chat = chats.Create();
        var marker = $"Activity {Guid.NewGuid():N}";
        try
        {
            chats.Rename(chat.Id, marker);
            var success = ActivityLog.Start(persona, chats.ProjectId, chat.Id, marker, $"{marker} check one");
            var failure = ActivityLog.Start(persona, chats.ProjectId, chat.Id, marker, $"{marker} check two");
            var attention = ActivityLog.Start(persona, chats.ProjectId, chat.Id, marker, $"{marker} check three");
            var running = ActivityLog.Read(new(ActivityStatus.InProgress, marker, Count: 2));
            Assert.Equal(2, running.Items.Count);
            Assert.True(running.HasMore);
            Assert.All(running.Items, item =>
            {
                Assert.Equal((persona.Id, chat.Id, marker), (item.PersonaId, item.ChatId, item.ChatTitle));
                Assert.True(item.ChatAvailable);
                Assert.Null(item.FinishedAt);
            });

            ActivityLog.Finish(success, ActivityStatus.Success, "Checked");
            ActivityLog.Finish(failure, ActivityStatus.Failure, "   Timed out\n");
            ActivityLog.Finish(attention, ActivityStatus.NeedsAttention, "Needs a password");
            ActivityLog.Finish(failure, ActivityStatus.Success, "This must not replace its first outcome");
            Assert.Empty(ActivityLog.Read(new(ActivityStatus.InProgress, marker)).Items);
            Assert.Equal("Timed out", Assert.Single(ActivityLog.Read(new(ActivityStatus.Failure, marker)).Items).Detail);
            Assert.Equal("Needs a password", Assert.Single(ActivityLog.Read(new(ActivityStatus.NeedsAttention, marker)).Items).Detail);

            chats.Activate(original);
            chats.Delete(chat.Id);
            var result = Assert.Single(ActivityLog.Read(new(ActivityStatus.Success, marker)).Items);
            Assert.False(result.ChatAvailable);
            Assert.Equal(marker, result.ChatTitle);
            Assert.NotNull(result.FinishedAt);
        }
        finally
        {
            if (ChatStore.ExistingChat(chats.ProjectId, chat.Id)) chats.Delete(chat.Id);
        }
    }
}
