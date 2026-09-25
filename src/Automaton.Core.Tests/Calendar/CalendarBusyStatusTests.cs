using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Core.Tests.Calendar;

/// <summary>
/// A scheduled run tells every surface its chat is busy, as a typed message does (25 Sep 2026:
/// the chat showed no "LLM busy" while a scheduled run worked in it, because the scheduler calls
/// the runner directly rather than through RemoteSessionService).
/// </summary>
public sealed class CalendarBusyStatusTests : IDisposable
{
    private readonly CalendarTestDatabase _db = new();
    private readonly FakeConversationRunner _runner = new();
    private readonly List<ConversationGenerationStatusEventInfo> _statuses = new();
    private readonly Action<ConversationGenerationStatusEventInfo> _listener;

    // A chat of this class's own: the event is process-wide, and the other calendar tests run
    // alongside against the shared seeded chat id.
    private readonly string _chat = "state-busy-" + Guid.NewGuid().ToString("N");

    public CalendarBusyStatusTests()
    {
        var now = DateTime.UtcNow.ToString("O");
        _db.Database.Execute(@"INSERT INTO Threads(Id, ProjectId, Name, StateFilePath, CreatedAt, LastModifiedAt)
            VALUES(@Thread, 'project-1', 'Busy thread', @State, @Now, @Now)",
            new SqliteParameter("@Thread", "thread-" + _chat), new SqliteParameter("@State", _chat), new SqliteParameter("@Now", now));
        _db.Database.Execute(@"INSERT INTO ConversationState(Id, ProjectId, ThreadId, State, SessionId, CreatedAt, UpdatedAt)
            VALUES(@State, 'project-1', @Thread, '{}', @Session, @Now, @Now)",
            new SqliteParameter("@State", _chat), new SqliteParameter("@Thread", "thread-" + _chat),
            new SqliteParameter("@Session", "session-" + _chat), new SqliteParameter("@Now", now));

        _listener = info =>
        {
            if (info.StateId == _chat)
            {
                lock (_statuses)
                {
                    _statuses.Add(info);
                }
            }
        };
        SystemEvents.OnConversationGenerationStatusChanged += _listener;
    }

    public void Dispose()
    {
        SystemEvents.OnConversationGenerationStatusChanged -= _listener;
        _db.Dispose();
    }

    private CalendarTask DueTask()
    {
        var task = CalendarTestDatabase.DueOneOff();
        task.SourceSessionId = _chat;
        task.Schedule.TargetSessionId = _chat;
        return task;
    }

    private async Task RunOnceAsync(CalendarTask task)
    {
        var scheduler = new CalendarSchedulerService(_db.Calendar, _runner, _db.Inbox);
        await _db.Calendar.CreateTaskAsync(task);
        await scheduler.PollOnceAsync(CancellationToken.None);

        var stopwatch = Stopwatch.StartNew();
        while (scheduler.IsTaskRunning(task.Id))
        {
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15), "run did not finish");
            await Task.Delay(25);
        }
    }

    [Fact]
    public async Task ARunMarksItsChatBusy_WhileTheTurnRuns_ThenReady()
    {
        var busyDuringTurn = false;
        _runner.OnTurn = (_, _, _) =>
        {
            lock (_statuses)
            {
                busyDuringTurn = _statuses.Count == 1 && _statuses[0].IsProcessing;
            }

            return Task.FromResult("Done.");
        };

        await RunOnceAsync(DueTask());

        Assert.True(busyDuringTurn, "the chat was not marked busy before the turn ran");
        lock (_statuses)
        {
            Assert.Equal(2, _statuses.Count);
            Assert.Equal("LLM busy", _statuses[0].StatusText);
            Assert.False(_statuses[1].IsProcessing);
        }
    }

    [Fact]
    public async Task AFailedRunStillMarksItsChatReady()
    {
        _runner.OnTurn = (_, _, _) => throw new InvalidOperationException("Model unavailable");

        await RunOnceAsync(DueTask());

        lock (_statuses)
        {
            Assert.Equal(2, _statuses.Count);
            Assert.True(_statuses[0].IsProcessing);
            Assert.False(_statuses[1].IsProcessing);
        }
    }
}
