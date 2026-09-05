using System;
using System.IO;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;

namespace Automaton.Core.Tests.Calendar;

/// <summary>
/// An isolated config.db in a temp folder with one project, one thread and the workspace chat,
/// so calendar tests never touch the developer's real database.
/// </summary>
public sealed class CalendarTestDatabase : IDisposable
{
    public const string ThreadStateId = "state-thread-1";
    public const string ThreadSessionId = "session-thread-1";
    public const string WorkspaceStateId = "desktop_default";

    private readonly string _directory;

    public CalendarTestDatabase()
    {
        _directory = Path.Combine(Path.GetTempPath(), "automaton-calendar-tests", Guid.NewGuid().ToString("N"));
        Database = new ConfigDatabase(Path.Combine(_directory, "config.db"));
        Calendar = new CalendarService(Database);
        Inbox = new InboxService(Database);
        Seed();
    }

    public ConfigDatabase Database { get; }
    public CalendarService Calendar { get; }
    public InboxService Inbox { get; }

    private void Seed()
    {
        var now = DateTime.UtcNow.ToString("O");
        Database.Execute("INSERT INTO Projects(Id, Name, Path, CreatedAt, UpdatedAt) VALUES('project-1', 'Demo', 'C:\\demo', @Now, @Now)",
            new SqliteParameter("@Now", now));
        Database.Execute(@"INSERT INTO Threads(Id, ProjectId, Name, StateFilePath, CreatedAt, LastModifiedAt)
            VALUES('thread-1', 'project-1', 'Main thread', @State, @Now, @Now)",
            new SqliteParameter("@State", ThreadStateId), new SqliteParameter("@Now", now));
        Database.Execute(@"INSERT INTO ConversationState(Id, ProjectId, ThreadId, State, SessionId, CreatedAt, UpdatedAt)
            VALUES(@State, 'project-1', 'thread-1', '{}', @Session, @Now, @Now)",
            new SqliteParameter("@State", ThreadStateId), new SqliteParameter("@Session", ThreadSessionId), new SqliteParameter("@Now", now));
        Database.Execute(@"INSERT INTO ConversationState(Id, State, SessionId, CreatedAt, UpdatedAt)
            VALUES(@State, '{}', 'session-workspace', @Now, @Now)",
            new SqliteParameter("@State", WorkspaceStateId), new SqliteParameter("@Now", now));
    }

    /// <summary>A one-off task targeting the seeded thread that fell due one minute ago.</summary>
    public static CalendarTask DueOneOff(string title = "Due task")
    {
        var due = DateTime.UtcNow.AddMinutes(-1);
        return new CalendarTask
        {
            Title = title,
            Description = "Do the thing.",
            TaskType = CalendarTaskType.OneOff,
            DueDate = due.Date,
            DueTime = due.ToString("HH\\:mm"),
            NextRunAt = due,
            SourceSessionId = ThreadStateId,
            Schedule = new CalendarScheduleOptions { TargetSessionId = ThreadStateId, TimeZoneId = "UTC" }
        };
    }

    /// <summary>A daily 09:00 UTC task whose pending run fell due one minute ago.</summary>
    public static CalendarTask DueDaily(string title = "Daily task")
    {
        var due = DateTime.UtcNow.AddMinutes(-1);
        return new CalendarTask
        {
            Title = title,
            Description = "Do the daily thing.",
            TaskType = CalendarTaskType.Recurring,
            Recurrence = RecurrenceType.Daily,
            DueDate = due.Date.AddDays(-3),
            DueTime = due.ToString("HH\\:mm"),
            NextRunAt = due,
            SourceSessionId = ThreadStateId,
            Schedule = new CalendarScheduleOptions { TargetSessionId = ThreadStateId, TimeZoneId = "UTC" }
        };
    }

    public void Dispose()
    {
        Database.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Pooled handles on Windows can outlive ClearAllPools briefly; the temp folder is harmless.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
