using System.Text.Json;
using Automaton.Core.Director;
using Automaton.Core.Models;
using Xunit;

namespace Automaton.Core.Tests.Inbox;

public sealed class InboxNotificationStateTests
{
    private static DirectorInboxEntry Entry(string id, string status = "Unread") => new() { Id = id, Status = status };

    [Fact]
    public void FirstSnapshotIsQuietAndRepeatedSnapshotsDoNotAlert()
    {
        var state = new InboxNotificationState();
        Assert.Empty(state.Reconcile("desk", [Entry("old")], true).Added);
        Assert.Equal("new", Assert.Single(state.Reconcile("desk", [Entry("new"), Entry("old")], true).Added).Id);
        Assert.Empty(state.Reconcile("desk", [Entry("new"), Entry("old")], true).Added);
    }

    [Fact]
    public void EmptyInitialSnapshotStillEstablishesBaseline()
    {
        var state = new InboxNotificationState();
        state.Reconcile("desk", [], true);
        Assert.Single(state.Reconcile("desk", [Entry("new")], true).Added);
    }

    [Fact]
    public void DevicesHaveIndependentBaselinesAndItemIdentities()
    {
        var state = new InboxNotificationState();
        state.Reconcile("one", [], true);
        state.Reconcile("two", [Entry("old")], true);
        Assert.Single(state.Reconcile("one", [Entry("same")], true).Added);
        Assert.Single(state.Reconcile("two", [Entry("same"), Entry("old")], true).Added);
        Assert.Empty(state.Reconcile("one", [Entry("same")], true).Removed);
    }

    [Fact]
    public void PermissionDenialDefersNewAlertsUntilPermissionIsGranted()
    {
        var state = new InboxNotificationState();
        state.Reconcile("desk", [Entry("baseline")], false);
        Assert.Empty(state.Reconcile("desk", [Entry("new"), Entry("baseline")], false).Added);
        Assert.Equal("new", Assert.Single(state.Reconcile("desk", [Entry("new"), Entry("baseline")], true).Added).Id);
    }

    [Fact]
    public void ReadOrArchivedItemsCancelExistingAlertsAndNeverRealert()
    {
        var state = new InboxNotificationState();
        state.Reconcile("desk", [], true);
        state.Reconcile("desk", [Entry("read"), Entry("archive")], true);
        var changes = state.Reconcile("desk", [Entry("read", "Read")], true);
        Assert.Equal(new[] { "archive", "read" }, changes.Removed.Order().ToArray());
        Assert.Empty(changes.Added);
        Assert.Empty(state.Reconcile("desk", [Entry("read"), Entry("archive")], true).Added);
    }

    [Fact]
    public void RestartRetainsDeduplicationAndActiveNotificationReconciliation()
    {
        var state = new InboxNotificationState();
        state.Reconcile("desk", [], true);
        state.Reconcile("desk", [Entry("posted")], true);
        var restored = JsonSerializer.Deserialize<InboxNotificationState>(JsonSerializer.Serialize(state))!;
        Assert.Empty(restored.Reconcile("desk", [Entry("posted")], true).Added);
        Assert.Equal("posted", Assert.Single(restored.Reconcile("desk", [], true).Removed));
        Assert.Equal("missed", Assert.Single(restored.Reconcile("desk", [Entry("missed")], true).Added).Id);
    }
}
