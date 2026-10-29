using System.Threading.Channels;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Tests.Calendar;
using Xunit;

namespace Automaton.Core.Tests.Inbox;

public sealed class DirectorInboxHostTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalOrRemoteReadAndArchiveAreBroadcastToAllSubscribedPhones(bool remote)
    {
        using var database = new CalendarTestDatabase();
        var item = await database.Inbox.AddAsync(new InboxItem { Message = "Needs attention" });
        using var host = new DirectorInboxHost(database.Inbox);
        var transport = new FakeTransport();
        host.AddTransport(transport);
        transport.List("phone-one");
        await transport.NextAsync("phone-one", body => body.Items.Any(i => i.Id == item.Id));
        transport.List("phone-two");
        await transport.NextAsync("phone-two", body => body.Items.Any(i => i.Id == item.Id));

        if (remote)
        {
            transport.Mark("phone-one", item.Id, DirectorInboxActions.Read);
        }
        else
        {
            await database.Inbox.MarkReadAsync(item.Id);
        }
        await transport.NextAsync("phone-one", body => body.Items.Any(i => i.Id == item.Id && i.Status == "Read"));
        await transport.NextAsync("phone-two", body => body.Items.Any(i => i.Id == item.Id && i.Status == "Read"));
        if (remote)
        {
            transport.Mark("phone-one", item.Id, DirectorInboxActions.Archive);
        }
        else
        {
            await database.Inbox.ArchiveAsync(item.Id);
        }
        await transport.NextAsync("phone-one", body => body.Items.All(i => i.Id != item.Id));
        await transport.NextAsync("phone-two", body => body.Items.All(i => i.Id != item.Id));
    }

    [Fact]
    public async Task StaleNotificationReadDoesNotUnarchiveAnItem()
    {
        using var database = new CalendarTestDatabase();
        var item = await database.Inbox.AddAsync(new InboxItem { Message = "Already handled" });
        await database.Inbox.ArchiveAsync(item.Id);
        await database.Inbox.MarkReadAsync(item.Id);
        Assert.Equal(InboxItemStatus.Archived, (await database.Inbox.GetAsync(item.Id))!.Status);
    }

    private sealed class FakeTransport : IDirectorRemoteTransport
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Channel<DirectorInboxBody>> _messages = new();
        public string LocalDeviceId => "desktop";
        public bool IsConnected => true;
        public event Action<ConnectionEnvelope, byte[]?>? DirectorMessageReceived;

        public void List(string phone)
        {
            _messages.TryAdd(phone, Channel.CreateUnbounded<DirectorInboxBody>());
            DirectorMessageReceived?.Invoke(ConnectionMessageSerializer.CreateEnvelope(
                DirectorInboxMessageTypes.ListRequest, phone, new { }), null);
        }

        public void Mark(string phone, string id, string action)
        {
            DirectorMessageReceived?.Invoke(ConnectionMessageSerializer.CreateEnvelope(
                DirectorInboxMessageTypes.Mark, phone, new DirectorInboxMarkBody { Id = id, Action = action }), null);
        }

        public async Task NextAsync(string phone, Func<DirectorInboxBody, bool> matches)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!matches(await _messages[phone].Reader.ReadAsync(timeout.Token))) { }
        }

        public Task SendAsync(string type, object body, string targetDeviceId, string? replyTo = null)
        {
            _messages[targetDeviceId].Writer.TryWrite((DirectorInboxBody)body);
            return Task.CompletedTask;
        }

        public Task SendBinaryAsync(string type, object body, byte[] payload, string targetDeviceId, string? replyTo = null)
            => throw new NotSupportedException();
    }
}
