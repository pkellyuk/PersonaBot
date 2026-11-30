using System.ComponentModel;
using System.Diagnostics;

namespace PersonaBot;

/// <summary>One row per chat instruction, plus scheduled runs from the calendar's own run history.</summary>
public static class ActivityLog
{
    private static readonly long OwnerStarted = ProcessStarted(Environment.ProcessId) ?? 0;

    public static string Start(Persona persona, string projectId, string chatId, string chatTitle, string instruction)
    {
        var id = Guid.NewGuid().ToString("N");
        PersonaBotDatabase.EnsureReady().Execute("""
            INSERT INTO PersonaBotActivityLog
                (Id, PersonaId, PersonaName, ProjectId, ChatId, ChatTitle, Title, Status, StartedAt, OwnerPid, OwnerStarted)
            VALUES (@Id, @Persona, @Name, @Project, @Chat, @ChatTitle, @Title, @Status, @Started, @Pid, @OwnerStarted)
            """, ChatStore.P("@Id", id), ChatStore.P("@Persona", persona.Id), ChatStore.P("@Name", persona.Name),
            ChatStore.P("@Project", projectId), ChatStore.P("@Chat", chatId), ChatStore.P("@ChatTitle", Preview(chatTitle, 160)),
            ChatStore.P("@Title", Preview(instruction, 200)), ChatStore.P("@Status", (int)ActivityStatus.InProgress),
            ChatStore.P("@Started", DateTimeOffset.UtcNow.ToString("O")), ChatStore.P("@Pid", Environment.ProcessId),
            ChatStore.P("@OwnerStarted", OwnerStarted));
        return id;
    }

    public static void Finish(string id, ActivityStatus status, string? detail)
    {
        PersonaBotDatabase.EnsureReady().Execute("""
            UPDATE PersonaBotActivityLog SET Status = @Status, Detail = @Detail, FinishedAt = @Finished
            WHERE Id = @Id AND Status = @Running
            """, ChatStore.P("@Id", id), ChatStore.P("@Status", (int)status), ChatStore.P("@Detail", Preview(detail, 600)),
            ChatStore.P("@Finished", DateTimeOffset.UtcNow.ToString("O")), ChatStore.P("@Running", (int)ActivityStatus.InProgress));
    }

    public static ActivityLogPage Read(ActivityLogQuery query)
    {
        if (query.Count is < 1 or > ActivityLogQuery.MaxCount || query.Search is not { Length: <= ActivityLogQuery.MaxSearchLength } ||
            (query.Status is { } status && !Enum.IsDefined(status)))
            throw new ArgumentException(Loc.Text("Invalid companion request."));

        MarkInterruptedRuns();
        return ReadPage(query, bookingId: null, offset: 0);
    }

    public static ActivityLogPage ReadBookingRuns(string? bookingId, int offset = 0)
    {
        if (string.IsNullOrWhiteSpace(bookingId) || bookingId.Length > 128 || offset is < 0 or > int.MaxValue - ActivityLogQuery.PageSize)
            throw new ArgumentException(Loc.Text("Invalid companion request."));

        return ReadPage(new(), bookingId, offset);
    }

    private static ActivityLogPage ReadPage(ActivityLogQuery query, string? bookingId, int offset)
    {
        var rows = PersonaBotDatabase.EnsureReady().Query("""
            WITH activity AS (
                SELECT 'chat:' || log.Id AS Id, log.PersonaId,
                    COALESCE(p.Name, log.PersonaName) AS Persona, log.ProjectId, log.ChatId,
                    COALESCE(thread.Name, log.ChatTitle) AS ChatTitle, log.Title, log.Detail,
                    log.StartedAt, log.FinishedAt, log.Status, 0 AS Scheduled,
                    chat.ThreadId IS NOT NULL AND COALESCE(thread.IsArchived, 0) = 0 AS ChatAvailable
                FROM PersonaBotActivityLog log
                LEFT JOIN PersonaBotPersonas p ON p.Id = log.PersonaId
                LEFT JOIN Threads thread ON thread.Id = log.ChatId AND thread.ProjectId = log.ProjectId
                LEFT JOIN PersonaBotChats chat ON chat.ThreadId = thread.Id
                WHERE @Booking IS NULL
                UNION ALL
                SELECT 'booking:' || run.Id, booking.PersonaId, COALESCE(p.Name, booking.PersonaId),
                    CASE WHEN instr(run.SessionId, '/') > 0 THEN substr(run.SessionId, 1, instr(run.SessionId, '/') - 1) END,
                    CASE WHEN instr(run.SessionId, '/') > 0 THEN substr(run.SessionId, instr(run.SessionId, '/') + 1) END,
                    thread.Name, task.Title, substr(run.Summary, 1, CASE WHEN @Booking IS NULL THEN 600 ELSE 4000 END), run.StartedAt, run.FinishedAt,
                    CASE run.Outcome
                        WHEN 'Succeeded' THEN @Success
                        WHEN 'Failed' THEN @Failure
                        WHEN 'Running' THEN CASE WHEN task.ClaimedRunId = run.Id THEN @Running ELSE @Attention END
                        ELSE @Attention
                    END, 1, chat.ThreadId IS NOT NULL AND COALESCE(thread.IsArchived, 0) = 0
                FROM CalendarRuns run
                JOIN CalendarTasks task ON task.Id = run.TaskId
                JOIN PersonaBotBookings booking ON booking.TaskId = run.TaskId
                LEFT JOIN PersonaBotPersonas p ON p.Id = booking.PersonaId
                LEFT JOIN Threads thread ON thread.StateFilePath = run.SessionId
                LEFT JOIN PersonaBotChats chat ON chat.ThreadId = thread.Id
                WHERE @Booking IS NULL OR (run.TaskId = @Booking AND (run.Outcome != 'Running' OR task.ClaimedRunId IS NOT run.Id))
            )
            SELECT * FROM activity
            WHERE (@Status IS NULL OR Status = @Status)
                AND (@Search = '' OR instr(lower(Persona), lower(@Search)) > 0
                    OR instr(lower(ChatTitle), lower(@Search)) > 0 OR instr(lower(Title), lower(@Search)) > 0)
            ORDER BY Status = @Running DESC, StartedAt DESC, Id DESC LIMIT @Limit OFFSET @Offset
            """, ChatStore.P("@Search", query.Search.Trim()), ChatStore.P("@Limit", query.Count + 1),
            ChatStore.P("@Booking", bookingId), ChatStore.P("@Offset", offset),
            ChatStore.P("@Status", query.Status is { } requested ? (int)requested : null),
            ChatStore.P("@Success", (int)ActivityStatus.Success), ChatStore.P("@Failure", (int)ActivityStatus.Failure),
            ChatStore.P("@Running", (int)ActivityStatus.InProgress), ChatStore.P("@Attention", (int)ActivityStatus.NeedsAttention));

        var items = rows.Take(query.Count).Select(row => new ActivityLogItem((string)row["Id"]!, (string)row["PersonaId"]!,
            Preview((string)row["Persona"]!, 160), row["ProjectId"] as string, row["ChatId"] as string,
            row["ChatTitle"] is string title ? Preview(title, 160) : null, Preview((string)row["Title"]!, 200), row["Detail"] as string,
            DateTimeOffset.Parse((string)row["StartedAt"]!),
            row["FinishedAt"] is string finished ? DateTimeOffset.Parse(finished) : null,
            (ActivityStatus)Convert.ToInt32(row["Status"]), Convert.ToInt64(row["Scheduled"]) != 0,
            Convert.ToInt64(row["ChatAvailable"]) != 0)).ToArray();
        return new(items, rows.Count > query.Count && (bookingId != null || query.Count < ActivityLogQuery.MaxCount));
    }

    private static void MarkInterruptedRuns()
    {
        var db = PersonaBotDatabase.EnsureReady();
        foreach (var owner in db.Query("""
            SELECT DISTINCT OwnerPid, OwnerStarted FROM PersonaBotActivityLog
            WHERE Status = @Running AND (OwnerPid != @Pid OR OwnerStarted != @Started)
            """, ChatStore.P("@Running", (int)ActivityStatus.InProgress), ChatStore.P("@Pid", Environment.ProcessId),
            ChatStore.P("@Started", OwnerStarted)))
        {
            var pid = Convert.ToInt32(owner["OwnerPid"]);
            var started = Convert.ToInt64(owner["OwnerStarted"]);
            // A PID may already have been reused. Keep a run if we cannot inspect its owner.
            var actual = ProcessStarted(pid);
            if (actual == null || (actual != -1 && (started == 0 || actual == started))) continue;
            db.Execute("""
                UPDATE PersonaBotActivityLog SET Status = @Attention, Detail = @Interrupted
                WHERE Status = @Running AND OwnerPid = @Pid AND OwnerStarted = @Started
                """, ChatStore.P("@Running", (int)ActivityStatus.InProgress), ChatStore.P("@Pid", pid),
                ChatStore.P("@Started", started), ChatStore.P("@Attention", (int)ActivityStatus.NeedsAttention),
                ChatStore.P("@Interrupted", Loc.Text("The run was interrupted.")));
        }
    }

    // -1 means no such process. Null means access to its start time was unavailable.
    private static long? ProcessStarted(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return -1; }
        catch (Win32Exception) { return null; }
    }

    private static string Preview(string? text, int limit)
    {
        var preview = string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return preview.Length <= limit ? preview : preview[..limit] + "…";
    }
}
