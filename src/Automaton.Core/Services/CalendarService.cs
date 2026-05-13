using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Automaton.Core.Models;
using Microsoft.Data.Sqlite;

namespace Automaton.Core.Services;

/// <summary>
/// Service for calendar task CRUD and recurrence computation.
/// Backed by CalendarTasks and CalendarTaskOccurrences tables in config.db.
/// </summary>
public class CalendarService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    // ── CRUD ──────────────────────────────────────────────────────────

    public Task<CalendarTask> CreateTaskAsync(CalendarTask task)
    {
        return Task.Run(() =>
        {
            var db = ConfigDatabase.Instance;
            var now = DateTime.UtcNow;

            if (string.IsNullOrWhiteSpace(task.Id))
                task.Id = Guid.NewGuid().ToString();

            task.CreatedAt = now;
            task.UpdatedAt = now;

            db.Execute(@"
                INSERT INTO CalendarTasks (Id, TaskType, Title, Description, DueDate, DueTime,
                    Recurrence, EndAfter, EndDate, Tags, Status, CreatedAt, UpdatedAt)
                VALUES (@Id, @TaskType, @Title, @Description, @DueDate, @DueTime,
                    @Recurrence, @EndAfter, @EndDate, @Tags, @Status, @CreatedAt, @UpdatedAt)",
                new SqliteParameter("@Id", task.Id),
                new SqliteParameter("@TaskType", task.TaskType.ToString()),
                new SqliteParameter("@Title", task.Title),
                new SqliteParameter("@Description", (object?)task.Description ?? DBNull.Value),
                new SqliteParameter("@DueDate", task.DueDate.ToString("yyyy-MM-dd")),
                new SqliteParameter("@DueTime", (object?)task.DueTime ?? DBNull.Value),
                new SqliteParameter("@Recurrence", (object?)task.Recurrence?.ToString() ?? DBNull.Value),
                new SqliteParameter("@EndAfter", (object?)task.EndAfter ?? DBNull.Value),
                new SqliteParameter("@EndDate", (object?)task.EndDate?.ToString("yyyy-MM-dd") ?? DBNull.Value),
                new SqliteParameter("@Tags", JsonSerializer.Serialize(task.Tags, JsonOptions)),
                new SqliteParameter("@Status", task.Status.ToString()),
                new SqliteParameter("@CreatedAt", task.CreatedAt.ToString("O")),
                new SqliteParameter("@UpdatedAt", task.UpdatedAt.ToString("O"))
            );

            return task;
        });
    }

    public Task<List<CalendarTask>> ListTasksAsync(DateTime? from = null, DateTime? to = null,
        string? status = null, string? taskType = null, string? taskId = null)
    {
        return Task.Run(() =>
        {
            var db = ConfigDatabase.Instance;
            var results = new List<CalendarTask>();

            var sql = "SELECT * FROM CalendarTasks WHERE 1=1";
            var parameters = new List<SqliteParameter>();

            if (from.HasValue)
            {
                sql += " AND DueDate >= @From";
                parameters.Add(new SqliteParameter("@From", from.Value.ToString("yyyy-MM-dd")));
            }
            if (to.HasValue)
            {
                sql += " AND DueDate <= @To";
                parameters.Add(new SqliteParameter("@To", to.Value.ToString("yyyy-MM-dd")));
            }
            var normalizedStatus = NormalizeStatusFilter(status);
            if (!string.IsNullOrWhiteSpace(normalizedStatus))
            {
                sql += " AND Status = @Status COLLATE NOCASE";
                parameters.Add(new SqliteParameter("@Status", normalizedStatus));
            }
            var normalizedTaskType = NormalizeTaskTypeFilter(taskType);
            if (!string.IsNullOrWhiteSpace(normalizedTaskType))
            {
                sql += " AND TaskType = @TaskType COLLATE NOCASE";
                parameters.Add(new SqliteParameter("@TaskType", normalizedTaskType));
            }
            if (!string.IsNullOrWhiteSpace(taskId))
            {
                sql += " AND Id = @Id";
                parameters.Add(new SqliteParameter("@Id", taskId));
            }

            sql += " ORDER BY DueDate ASC, DueTime ASC";

            var rows = db.Query(sql, parameters.ToArray());

            foreach (var row in rows)
            {
                var task = RowToTask(row);
                results.Add(task);
            }

            // Expand recurring tasks into individual occurrences for the date range
            var expanded = new List<CalendarTask>();
            foreach (var task in results)
            {
                if (task.TaskType == CalendarTaskType.Recurring && task.Recurrence.HasValue)
                {
                    var occurrences = ComputeOccurrences(task, from ?? DateTime.MinValue,
                        to ?? DateTime.MaxValue);
                    foreach (var occDate in occurrences)
                    {
                        var occTask = CloneForOccurrence(task, occDate);
                        expanded.Add(occTask);
                    }
                }
                else
                {
                    expanded.Add(task);
                }
            }

            return expanded.OrderBy(t => t.DueDate).ThenBy(t => t.DueTime).ToList();
        });
    }

    public Task<CalendarTask?> GetTaskAsync(string taskId)
    {
        return Task.Run(() =>
        {
            var db = ConfigDatabase.Instance;
            var rows = db.Query("SELECT * FROM CalendarTasks WHERE Id = @Id",
                new SqliteParameter("@Id", taskId));

            if (rows.Count == 0)
                return null;

            return RowToTask(rows[0]);
        });
    }

    public Task UpdateTaskAsync(CalendarTask updates)
    {
        return Task.Run(() =>
        {
            var db = ConfigDatabase.Instance;
            var now = DateTime.UtcNow;

            var sets = new List<string> { "UpdatedAt = @UpdatedAt" };
            var parameters = new List<SqliteParameter>
            {
                new("@Id", updates.Id),
                new("@UpdatedAt", now.ToString("O"))
            };

            if (updates.Title != null)
            {
                sets.Add("Title = @Title");
                parameters.Add(new SqliteParameter("@Title", updates.Title));
            }
            if (updates.Description != null)
            {
                sets.Add("Description = @Description");
                parameters.Add(new SqliteParameter("@Description", updates.Description));
            }
            if (updates.DueDate != default)
            {
                sets.Add("DueDate = @DueDate");
                parameters.Add(new SqliteParameter("@DueDate", updates.DueDate.ToString("yyyy-MM-dd")));
            }
            if (updates.DueTime != null)
            {
                sets.Add("DueTime = @DueTime");
                parameters.Add(new SqliteParameter("@DueTime", updates.DueTime));
            }
            if (updates.Recurrence.HasValue)
            {
                sets.Add("Recurrence = @Recurrence");
                parameters.Add(new SqliteParameter("@Recurrence", updates.Recurrence.ToString()));
            }
            if (updates.EndAfter.HasValue)
            {
                sets.Add("EndAfter = @EndAfter");
                parameters.Add(new SqliteParameter("@EndAfter", updates.EndAfter.Value));
            }
            if (updates.EndDate.HasValue)
            {
                sets.Add("EndDate = @EndDate");
                parameters.Add(new SqliteParameter("@EndDate", updates.EndDate.Value.ToString("yyyy-MM-dd")));
            }
            if (updates.Tags.Count > 0)
            {
                sets.Add("Tags = @Tags");
                parameters.Add(new SqliteParameter("@Tags", JsonSerializer.Serialize(updates.Tags, JsonOptions)));
            }

            if (sets.Count <= 1) return; // nothing to update besides timestamp

            var sql = $"UPDATE CalendarTasks SET {string.Join(", ", sets)} WHERE Id = @Id";
            db.Execute(sql, parameters.ToArray());
        });
    }

    public Task DeleteTaskAsync(string taskId)
    {
        return Task.Run(() =>
        {
            var db = ConfigDatabase.Instance;
            // Occurrences cascade-delete via FK
            db.Execute("DELETE FROM CalendarTasks WHERE Id = @Id",
                new SqliteParameter("@Id", taskId));
        });
    }

    public Task CompleteTaskAsync(string taskId, DateTime? occurrenceDate = null)
    {
        return Task.Run(() =>
        {
            var db = ConfigDatabase.Instance;
            var now = DateTime.UtcNow;

            var task = GetTaskAsync(taskId).Result;
            if (task == null) return;

            if (task.TaskType == CalendarTaskType.Recurring && occurrenceDate.HasValue)
            {
                // Mark individual occurrence
                db.Execute(@"
                    INSERT OR REPLACE INTO CalendarTaskOccurrences (TaskId, OccurrenceDate, Status, CompletedAt)
                    VALUES (@TaskId, @OccurrenceDate, @Status, @CompletedAt)",
                    new SqliteParameter("@TaskId", taskId),
                    new SqliteParameter("@OccurrenceDate", occurrenceDate.Value.ToString("yyyy-MM-dd")),
                    new SqliteParameter("@Status", CalendarTaskStatus.Completed.ToString()),
                    new SqliteParameter("@CompletedAt", now.ToString("O")));
            }
            else
            {
                // Mark one-off task as completed
                db.Execute("UPDATE CalendarTasks SET Status = @Status, CompletedAt = @CompletedAt, UpdatedAt = @UpdatedAt WHERE Id = @Id",
                    new SqliteParameter("@Id", taskId),
                    new SqliteParameter("@Status", CalendarTaskStatus.Completed.ToString()),
                    new SqliteParameter("@CompletedAt", now.ToString("O")),
                    new SqliteParameter("@UpdatedAt", now.ToString("O")));
            }
        });
    }

    public Task CancelTaskAsync(string taskId)
    {
        return Task.Run(() =>
        {
            var db = ConfigDatabase.Instance;
            var now = DateTime.UtcNow;

            db.Execute("UPDATE CalendarTasks SET Status = @Status, UpdatedAt = @UpdatedAt WHERE Id = @Id",
                new SqliteParameter("@Id", taskId),
                new SqliteParameter("@Status", CalendarTaskStatus.Cancelled.ToString()),
                new SqliteParameter("@UpdatedAt", now.ToString("O")));
        });
    }

    public Task<List<CalendarTaskOccurrence>> GetOccurrencesAsync(string taskId)
    {
        return Task.Run(() =>
        {
            var db = ConfigDatabase.Instance;
            var rows = db.Query(
                "SELECT * FROM CalendarTaskOccurrences WHERE TaskId = @TaskId ORDER BY OccurrenceDate ASC",
                new SqliteParameter("@TaskId", taskId));

            return rows.Select(r => new CalendarTaskOccurrence
            {
                TaskId = r["TaskId"] as string ?? "",
                OccurrenceDate = DateTime.Parse(r["OccurrenceDate"] as string ?? ""),
                Status = Enum.TryParse<CalendarTaskStatus>(r["Status"] as string, out var s) ? s : CalendarTaskStatus.Pending,
                CompletedAt = r["CompletedAt"] is string ca ? DateTime.Parse(ca) : null
            }).ToList();
        });
    }

    // ── Recurrence Computation ────────────────────────────────────────

    public static List<DateTime> ComputeOccurrences(CalendarTask template, DateTime from, DateTime to)
    {
        var results = new List<DateTime>();
        if (!template.Recurrence.HasValue) return results;

        var current = template.DueDate.Date;
        int count = 0;

        while (current <= to && current <= (template.EndDate ?? DateTime.MaxValue))
        {
            if (template.EndAfter.HasValue && count >= template.EndAfter.Value)
                break;

            if (current >= from)
            {
                results.Add(current);
                count++;
            }

            current = template.Recurrence.Value switch
            {
                RecurrenceType.Daily => current.AddDays(1),
                RecurrenceType.Weekly => current.AddDays(7),
                RecurrenceType.Monthly => current.AddMonths(1),
                _ => current.AddDays(1)
            };
        }

        return results;
    }

    // ── Helpers ───────────────────────────────────────────────────────

    private static CalendarTask RowToTask(Dictionary<string, object?> row)
    {
        var task = new CalendarTask
        {
            Id = row["Id"] as string ?? "",
            TaskType = Enum.TryParse<CalendarTaskType>(row["TaskType"] as string, out var tt) ? tt : CalendarTaskType.OneOff,
            Title = row["Title"] as string ?? "",
            Description = row["Description"] as string,
            DueDate = DateTime.Parse(row["DueDate"] as string ?? DateTime.Today.ToString("yyyy-MM-dd")),
            DueTime = row["DueTime"] as string,
            Recurrence = Enum.TryParse<RecurrenceType>(row["Recurrence"] as string, out var rt) ? rt : null,
            EndAfter = row["EndAfter"] as long? is long ea ? (int)ea : null,
            EndDate = row["EndDate"] is string ed ? DateTime.Parse(ed) : null,
            Status = Enum.TryParse<CalendarTaskStatus>(row["Status"] as string, out var st) ? st : CalendarTaskStatus.Pending,
            CompletedAt = row["CompletedAt"] is string ca ? DateTime.Parse(ca) : null,
            CreatedAt = DateTime.Parse(row["CreatedAt"] as string ?? DateTime.UtcNow.ToString("O")),
            UpdatedAt = DateTime.Parse(row["UpdatedAt"] as string ?? DateTime.UtcNow.ToString("O"))
        };

        if (row["Tags"] is string tagsJson && !string.IsNullOrEmpty(tagsJson))
        {
            try { task.Tags = JsonSerializer.Deserialize<List<string>>(tagsJson) ?? new(); }
            catch { task.Tags = new(); }
        }

        return task;
    }

    private static string? NormalizeStatusFilter(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
            return null;

        return Enum.TryParse<CalendarTaskStatus>(status, ignoreCase: true, out var parsed)
            ? parsed.ToString()
            : status;
    }

    private static string? NormalizeTaskTypeFilter(string? taskType)
    {
        if (string.IsNullOrWhiteSpace(taskType))
            return null;

        return taskType.Trim().ToLowerInvariant() switch
        {
            "one_off" or "oneoff" => CalendarTaskType.OneOff.ToString(),
            "recurring" => CalendarTaskType.Recurring.ToString(),
            _ when Enum.TryParse<CalendarTaskType>(taskType, ignoreCase: true, out var parsed) => parsed.ToString(),
            _ => taskType
        };
    }

    private static CalendarTask CloneForOccurrence(CalendarTask template, DateTime date)
    {
        return new CalendarTask
        {
            Id = template.Id,
            TaskType = template.TaskType,
            Title = template.Title,
            Description = template.Description,
            DueDate = date,
            DueTime = template.DueTime,
            Recurrence = template.Recurrence,
            Status = template.Status,
            Tags = template.Tags,
            CreatedAt = template.CreatedAt,
            UpdatedAt = template.UpdatedAt
        };
    }
}
