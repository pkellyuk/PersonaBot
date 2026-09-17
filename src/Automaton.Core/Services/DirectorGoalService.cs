using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Automaton.Core.Models;
using Microsoft.Data.Sqlite;

namespace Automaton.Core.Services;

/// <summary>
/// Storage for the Voice Director's goal queue. Pure persistence and ordering - it
/// does not dispatch anything or talk to a model. <c>VoiceDirectorService</c> sits on
/// top of this and does the running.
///
/// Backed by the DirectorGoals table in config.db, so the queue survives a restart:
/// goals left Running when the app died are recovered by
/// <see cref="ReconcileInterruptedAsync"/> at startup rather than being trusted.
/// </summary>
public class DirectorGoalService
{
    /// <summary>
    /// Raised after any change that alters the queue or a goal's state. Fired from a
    /// background thread - subscribers must marshal to their UI thread.
    /// </summary>
    public event Action<DirectorGoal>? GoalChanged;

    private readonly ConfigDatabase? _database;

    // Resolved on use, not at construction: this is a DI singleton, and config.db must not be
    // opened merely because the container built it.
    private ConfigDatabase _db => _database ?? ConfigDatabase.Instance;

    public DirectorGoalService()
    {
    }

    public DirectorGoalService(ConfigDatabase database)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
    }

    /// <summary>
    /// Adds a goal to the back of the queue. Assigns an id and a position if the
    /// caller has not.
    /// </summary>
    public Task<DirectorGoal> QueueAsync(DirectorGoal goal)
    {
        if (goal == null)
        {
            throw new ArgumentNullException(nameof(goal));
        }

        if (string.IsNullOrWhiteSpace(goal.Title))
        {
            throw new ArgumentException("A goal needs a title", nameof(goal));
        }

        return Task.Run(() =>
        {
            AutomatonDebug.Log($"DirectorGoalService.QueueAsync: Entry - title={goal.Title}, dir={goal.WorkingDirectory}");

            var db = _db;

            if (string.IsNullOrWhiteSpace(goal.Id))
            {
                goal.Id = Guid.NewGuid().ToString();
            }

            if (goal.CreatedAt == default)
            {
                goal.CreatedAt = DateTime.UtcNow;
            }

            // Back of the queue. Computed from the whole table rather than the queued
            // subset so positions stay unique even as goals move to terminal states.
            goal.Position = (int)db.ExecuteScalar<long>("SELECT COALESCE(MAX(Position), 0) + 1 FROM DirectorGoals");

            db.Execute(@"
                INSERT INTO DirectorGoals
                    (Id, Title, Detail, WorkingDirectory, ProjectId, OriginatingThreadId, OriginatingSessionKey, Position, Status,
                     WorkerStateId, LastStatus, Outcome, BlockedQuestion, PendingAnswer, CreatedAt, StartedAt, FinishedAt, ProjectGoalId, GoalTaskId, ChainProjectGoal)
                VALUES
                    (@Id, @Title, @Detail, @WorkingDirectory, @ProjectId, @OriginatingThreadId, @OriginatingSessionKey, @Position, @Status,
                     @WorkerStateId, @LastStatus, @Outcome, @BlockedQuestion, @PendingAnswer, @CreatedAt, @StartedAt, @FinishedAt, @ProjectGoalId, @GoalTaskId, @ChainProjectGoal)",
                new SqliteParameter("@Id", goal.Id),
                new SqliteParameter("@Title", goal.Title),
                new SqliteParameter("@Detail", (object?)goal.Detail ?? DBNull.Value),
                new SqliteParameter("@WorkingDirectory", goal.WorkingDirectory ?? string.Empty),
                new SqliteParameter("@ProjectId", (object?)goal.ProjectId ?? DBNull.Value),
                new SqliteParameter("@OriginatingThreadId", (object?)goal.OriginatingThreadId ?? DBNull.Value),
                new SqliteParameter("@OriginatingSessionKey", (object?)goal.OriginatingSessionKey ?? DBNull.Value),
                new SqliteParameter("@Position", goal.Position),
                new SqliteParameter("@Status", goal.Status.ToString()),
                new SqliteParameter("@WorkerStateId", (object?)goal.WorkerStateId ?? DBNull.Value),
                new SqliteParameter("@LastStatus", (object?)goal.LastStatus ?? DBNull.Value),
                new SqliteParameter("@Outcome", (object?)goal.Outcome ?? DBNull.Value),
                new SqliteParameter("@BlockedQuestion", (object?)goal.BlockedQuestion ?? DBNull.Value),
                new SqliteParameter("@PendingAnswer", (object?)goal.PendingAnswer ?? DBNull.Value),
                new SqliteParameter("@CreatedAt", goal.CreatedAt.ToString("O")),
                new SqliteParameter("@StartedAt", (object?)goal.StartedAt?.ToString("O") ?? DBNull.Value),
                new SqliteParameter("@FinishedAt", (object?)goal.FinishedAt?.ToString("O") ?? DBNull.Value),
                new SqliteParameter("@ProjectGoalId", (object?)goal.ProjectGoalId ?? DBNull.Value),
                new SqliteParameter("@GoalTaskId", (object?)goal.GoalTaskId ?? DBNull.Value),
                new SqliteParameter("@ChainProjectGoal", goal.ChainProjectGoal ? 1 : 0));

            GoalChanged?.Invoke(goal);

            AutomatonDebug.Log($"DirectorGoalService.QueueAsync: Exit - id={goal.Id}, position={goal.Position}");
            return goal;
        });
    }

    /// <summary>
    /// Adds a goal unless an equivalent active goal already exists. Equivalence is
    /// scoped to the same chat/project/folder and compares normalized title and
    /// detail. The lookup and insert share one SQLite transaction so concurrent
    /// Director calls cannot both pass the check.
    /// </summary>
    public Task<(DirectorGoal Goal, bool Created)> QueueUniqueActiveAsync(DirectorGoal goal)
    {
        if (goal == null)
        {
            throw new ArgumentNullException(nameof(goal));
        }

        if (string.IsNullOrWhiteSpace(goal.Title))
        {
            throw new ArgumentException("A goal needs a title", nameof(goal));
        }

        return Task.Run(() =>
        {
            AutomatonDebug.Log($"DirectorGoalService.QueueUniqueActiveAsync: Entry - title={goal.Title}, dir={goal.WorkingDirectory}");

            var db = _db;
            DirectorGoal? stored = null;
            var created = false;

            db.ExecuteInTransaction((connection, transaction) =>
            {
                var existingRows = ConfigDatabase.QueryOnConnection(connection, transaction, @"
                    SELECT * FROM DirectorGoals
                    WHERE Status IN ('Queued', 'Running', 'Blocked')
                      AND TRIM(Title) = TRIM(@Title) COLLATE NOCASE
                      AND TRIM(COALESCE(Detail, '')) = TRIM(COALESCE(@Detail, '')) COLLATE NOCASE
                      AND TRIM(WorkingDirectory) = TRIM(@WorkingDirectory) COLLATE NOCASE
                      AND COALESCE(ProjectId, '') = COALESCE(@ProjectId, '') COLLATE NOCASE
                      AND COALESCE(OriginatingThreadId, '') = COALESCE(@OriginatingThreadId, '') COLLATE NOCASE
                      AND COALESCE(OriginatingSessionKey, '') = COALESCE(@OriginatingSessionKey, '') COLLATE NOCASE
                      AND COALESCE(ProjectGoalId, '') = COALESCE(@ProjectGoalId, '') COLLATE NOCASE
                      AND COALESCE(GoalTaskId, '') = COALESCE(@GoalTaskId, '') COLLATE NOCASE
                    ORDER BY Position ASC
                    LIMIT 1",
                    new SqliteParameter("@Title", goal.Title),
                    new SqliteParameter("@Detail", (object?)goal.Detail ?? DBNull.Value),
                    new SqliteParameter("@WorkingDirectory", goal.WorkingDirectory ?? string.Empty),
                    new SqliteParameter("@ProjectId", (object?)goal.ProjectId ?? DBNull.Value),
                    new SqliteParameter("@OriginatingThreadId", (object?)goal.OriginatingThreadId ?? DBNull.Value),
                    new SqliteParameter("@OriginatingSessionKey", (object?)goal.OriginatingSessionKey ?? DBNull.Value),
                    new SqliteParameter("@ProjectGoalId", (object?)goal.ProjectGoalId ?? DBNull.Value),
                    new SqliteParameter("@GoalTaskId", (object?)goal.GoalTaskId ?? DBNull.Value));

                if (existingRows.Count > 0)
                {
                    stored = RowToGoal(existingRows[0]);
                    return;
                }

                goal.Id = string.IsNullOrWhiteSpace(goal.Id) ? Guid.NewGuid().ToString() : goal.Id;
                goal.CreatedAt = goal.CreatedAt == default ? DateTime.UtcNow : goal.CreatedAt;

                var positionRows = ConfigDatabase.QueryOnConnection(connection, transaction,
                    "SELECT COALESCE(MAX(Position), 0) + 1 AS NextPosition FROM DirectorGoals");
                goal.Position = positionRows.Count == 0
                    ? 1
                    : Convert.ToInt32(positionRows[0]["NextPosition"] ?? 1);

                ConfigDatabase.ExecuteOnConnection(connection, transaction, @"
                    INSERT INTO DirectorGoals
                        (Id, Title, Detail, WorkingDirectory, ProjectId, OriginatingThreadId, OriginatingSessionKey, Position, Status,
                         WorkerStateId, LastStatus, Outcome, BlockedQuestion, PendingAnswer, CreatedAt, StartedAt, FinishedAt, ProjectGoalId, GoalTaskId, ChainProjectGoal)
                    VALUES
                        (@Id, @Title, @Detail, @WorkingDirectory, @ProjectId, @OriginatingThreadId, @OriginatingSessionKey, @Position, @Status,
                         @WorkerStateId, @LastStatus, @Outcome, @BlockedQuestion, @PendingAnswer, @CreatedAt, @StartedAt, @FinishedAt, @ProjectGoalId, @GoalTaskId, @ChainProjectGoal)",
                    new SqliteParameter("@Id", goal.Id),
                    new SqliteParameter("@Title", goal.Title),
                    new SqliteParameter("@Detail", (object?)goal.Detail ?? DBNull.Value),
                    new SqliteParameter("@WorkingDirectory", goal.WorkingDirectory ?? string.Empty),
                    new SqliteParameter("@ProjectId", (object?)goal.ProjectId ?? DBNull.Value),
                    new SqliteParameter("@OriginatingThreadId", (object?)goal.OriginatingThreadId ?? DBNull.Value),
                    new SqliteParameter("@OriginatingSessionKey", (object?)goal.OriginatingSessionKey ?? DBNull.Value),
                    new SqliteParameter("@Position", goal.Position),
                    new SqliteParameter("@Status", goal.Status.ToString()),
                    new SqliteParameter("@WorkerStateId", (object?)goal.WorkerStateId ?? DBNull.Value),
                    new SqliteParameter("@LastStatus", (object?)goal.LastStatus ?? DBNull.Value),
                    new SqliteParameter("@Outcome", (object?)goal.Outcome ?? DBNull.Value),
                    new SqliteParameter("@BlockedQuestion", (object?)goal.BlockedQuestion ?? DBNull.Value),
                    new SqliteParameter("@PendingAnswer", (object?)goal.PendingAnswer ?? DBNull.Value),
                    new SqliteParameter("@CreatedAt", goal.CreatedAt.ToString("O")),
                    new SqliteParameter("@StartedAt", (object?)goal.StartedAt?.ToString("O") ?? DBNull.Value),
                    new SqliteParameter("@FinishedAt", (object?)goal.FinishedAt?.ToString("O") ?? DBNull.Value),
                new SqliteParameter("@ProjectGoalId", (object?)goal.ProjectGoalId ?? DBNull.Value),
                new SqliteParameter("@GoalTaskId", (object?)goal.GoalTaskId ?? DBNull.Value),
                new SqliteParameter("@ChainProjectGoal", goal.ChainProjectGoal ? 1 : 0));

                stored = goal;
                created = true;
            });

            var result = stored ?? throw new InvalidOperationException("The goal transaction produced no result.");
            if (created)
            {
                GoalChanged?.Invoke(result);
            }

            AutomatonDebug.Log($"DirectorGoalService.QueueUniqueActiveAsync: Exit - id={result.Id}, created={created}");
            return (result, created);
        });
    }

    /// <summary>
    /// Lists goals in queue order, optionally filtered to one status.
    /// </summary>
    public Task<List<DirectorGoal>> ListAsync(DirectorGoalStatus? status = null)
    {
        return Task.Run(() =>
        {
            var db = _db;
            var sql = "SELECT * FROM DirectorGoals";
            var parameters = new List<SqliteParameter>();

            if (status.HasValue)
            {
                sql += " WHERE Status = @Status COLLATE NOCASE";
                parameters.Add(new SqliteParameter("@Status", status.Value.ToString()));
            }

            sql += " ORDER BY Position ASC";

            var rows = db.Query(sql, parameters.ToArray());
            var goals = rows.Select(RowToGoal).ToList();

            AutomatonDebug.Log($"DirectorGoalService.ListAsync: {goals.Count} goal(s), filter={status?.ToString() ?? "none"}");
            return goals;
        });
    }

    /// <summary>
    /// The goals that are not finished - what the Director means by "the roster".
    /// Running and Blocked first, then the queue in order.
    /// </summary>
    public Task<List<DirectorGoal>> ListActiveAsync()
    {
        return Task.Run(() =>
        {
            var db = _db;
            var rows = db.Query(@"
                SELECT * FROM DirectorGoals
                WHERE Status IN ('Running', 'Blocked', 'Queued')
                ORDER BY
                    CASE Status
                        WHEN 'Running' THEN 0
                        WHEN 'Blocked' THEN 1
                        ELSE 2
                    END,
                    Position ASC");

            return rows.Select(RowToGoal).ToList();
        });
    }

    public Task<DirectorGoal?> GetAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("id is required", nameof(id));
        }

        return Task.Run(() =>
        {
            var db = _db;
            var rows = db.Query("SELECT * FROM DirectorGoals WHERE Id = @Id", new SqliteParameter("@Id", id));
            return rows.Count == 0 ? null : RowToGoal(rows[0]);
        });
    }

    /// <summary>
    /// The next goal due for dispatch: lowest position among the queued. Null when the
    /// queue is empty.
    /// </summary>
    public Task<DirectorGoal?> NextQueuedAsync()
    {
        return Task.Run(() =>
        {
            var db = _db;
            var rows = db.Query(
                "SELECT * FROM DirectorGoals WHERE Status = @Status COLLATE NOCASE ORDER BY Position ASC LIMIT 1",
                new SqliteParameter("@Status", DirectorGoalStatus.Queued.ToString()));

            return rows.Count == 0 ? null : RowToGoal(rows[0]);
        });
    }

    /// <summary>
    /// Every queued goal, in dispatch order. Dispatch walks this, not just the front, because
    /// a goal whose project task is being worked on by someone else cannot start yet and must
    /// not hold up the goals behind it.
    /// </summary>
    public Task<List<DirectorGoal>> ListQueuedInOrderAsync()
    {
        return ListAsync(DirectorGoalStatus.Queued);
    }

    public Task<int> CountAsync(DirectorGoalStatus status)
    {
        return Task.Run(() =>
        {
            var db = _db;
            return (int)db.ExecuteScalar<long>(
                "SELECT COUNT(*) FROM DirectorGoals WHERE Status = @Status COLLATE NOCASE",
                new SqliteParameter("@Status", status.ToString()));
        });
    }

    /// <summary>
    /// Marks a goal as dispatched to <paramref name="workerStateId"/>. Sets StartedAt
    /// on the first dispatch only, so a resumed goal still reports when the work began.
    /// </summary>
    public Task<DirectorGoal?> MarkRunningAsync(string id, string workerStateId)
    {
        return MarkRunningAsync(id, workerStateId, Guid.NewGuid().ToString("N"), null);
    }

    /// <summary>
    /// Marks a goal as dispatched for one attempt. <paramref name="runId"/> identifies the
    /// attempt, and anything reported by an earlier attempt stops counting.
    /// </summary>
    public Task<DirectorGoal?> MarkRunningAsync(string id, string workerStateId, string runId, string? workerSessionId)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("id is required", nameof(id));
        }

        if (string.IsNullOrWhiteSpace(workerStateId))
        {
            throw new ArgumentException("workerStateId is required", nameof(workerStateId));
        }

        return Task.Run(async () =>
        {
            AutomatonDebug.Log($"DirectorGoalService.MarkRunningAsync: Entry - id={id}, worker={workerStateId}");

            var db = _db;
            db.Execute(@"
                UPDATE DirectorGoals
                SET Status = @Status,
                    WorkerStateId = @WorkerStateId,
                    RunId = @RunId,
                    WorkerSessionId = COALESCE(@WorkerSessionId, WorkerSessionId),
                    StartedAt = COALESCE(StartedAt, @StartedAt),
                    FinishedAt = NULL,
                    BlockedQuestion = NULL
                WHERE Id = @Id",
                new SqliteParameter("@Id", id),
                new SqliteParameter("@Status", DirectorGoalStatus.Running.ToString()),
                new SqliteParameter("@WorkerStateId", workerStateId),
                new SqliteParameter("@RunId", runId),
                new SqliteParameter("@WorkerSessionId", (object?)workerSessionId ?? DBNull.Value),
                new SqliteParameter("@StartedAt", DateTime.UtcNow.ToString("O")));

            return await NotifyChangedAsync(id).ConfigureAwait(false);
        });
    }

    /// <summary>
    /// Records the worker's latest one-line progress. Called very often (once per
    /// stream event), so it writes a single column and nothing else.
    /// </summary>
    public Task UpdateStatusLineAsync(string id, string? statusLine)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("id is required", nameof(id));
        }

        return Task.Run(() =>
        {
            var db = _db;
            db.Execute("UPDATE DirectorGoals SET LastStatus = @LastStatus WHERE Id = @Id",
                new SqliteParameter("@Id", id),
                new SqliteParameter("@LastStatus", (object?)statusLine ?? DBNull.Value));
        });
    }

    /// <summary>Parks a goal until the human answers <paramref name="question"/>.</summary>
    public Task<DirectorGoal?> MarkBlockedAsync(string id, string question)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("id is required", nameof(id));
        }

        return Task.Run(async () =>
        {
            AutomatonDebug.Log($"DirectorGoalService.MarkBlockedAsync: Entry - id={id}");

            var db = _db;
            db.Execute("UPDATE DirectorGoals SET Status = @Status, BlockedQuestion = @Question WHERE Id = @Id",
                new SqliteParameter("@Id", id),
                new SqliteParameter("@Status", DirectorGoalStatus.Blocked.ToString()),
                new SqliteParameter("@Question", (object?)question ?? DBNull.Value));

            return await NotifyChangedAsync(id).ConfigureAwait(false);
        });
    }

    /// <summary>
    /// Moves a goal to a terminal state with a closing line. <paramref name="outcome"/>
    /// is what the Director reads back when asked what happened.
    /// </summary>
    public Task<DirectorGoal?> MarkFinishedAsync(string id, DirectorGoalStatus status, string? outcome)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("id is required", nameof(id));
        }

        if (status != DirectorGoalStatus.Done &&
            status != DirectorGoalStatus.Failed &&
            status != DirectorGoalStatus.Cancelled)
        {
            throw new ArgumentException($"{status} is not a terminal status", nameof(status));
        }

        return Task.Run(async () =>
        {
            AutomatonDebug.Log($"DirectorGoalService.MarkFinishedAsync: Entry - id={id}, status={status}");

            var db = _db;
            db.Execute(@"
                UPDATE DirectorGoals
                SET Status = @Status,
                    Outcome = COALESCE(@Outcome, Outcome),
                    FinishedAt = @FinishedAt,
                    BlockedQuestion = NULL
                WHERE Id = @Id",
                new SqliteParameter("@Id", id),
                new SqliteParameter("@Status", status.ToString()),
                new SqliteParameter("@Outcome", (object?)outcome ?? DBNull.Value),
                new SqliteParameter("@FinishedAt", DateTime.UtcNow.ToString("O")));

            return await NotifyChangedAsync(id).ConfigureAwait(false);
        });
    }

    /// <summary>
    /// Puts a blocked or running goal back in the queue, e.g. after the human answers
    /// the question that blocked it.
    /// </summary>
    public Task<DirectorGoal?> RequeueAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("id is required", nameof(id));
        }

        return Task.Run(async () =>
        {
            AutomatonDebug.Log($"DirectorGoalService.RequeueAsync: Entry - id={id}");

            var db = _db;
            db.Execute(@"
                UPDATE DirectorGoals
                SET Status = @Status, BlockedQuestion = NULL, FinishedAt = NULL
                WHERE Id = @Id",
                new SqliteParameter("@Id", id),
                new SqliteParameter("@Status", DirectorGoalStatus.Queued.ToString()));

            return await NotifyChangedAsync(id).ConfigureAwait(false);
        });
    }

    /// <summary>
    /// Stores the human's answer to a blocked goal's question and puts it back in the
    /// queue. The answer rides on the goal until the next dispatch hands it to the
    /// worker, which is what actually unblocks it.
    /// </summary>
    public Task<DirectorGoal?> RecordAnswerAsync(string id, string answer)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("id is required", nameof(id));
        }

        if (string.IsNullOrWhiteSpace(answer))
        {
            throw new ArgumentException("answer is required", nameof(answer));
        }

        return Task.Run(async () =>
        {
            AutomatonDebug.Log($"DirectorGoalService.RecordAnswerAsync: Entry - id={id}");

            var db = _db;
            db.Execute(@"
                UPDATE DirectorGoals
                SET Status = @Status,
                    PendingAnswer = @Answer,
                    BlockedQuestion = NULL,
                    FinishedAt = NULL
                WHERE Id = @Id",
                new SqliteParameter("@Id", id),
                new SqliteParameter("@Status", DirectorGoalStatus.Queued.ToString()),
                new SqliteParameter("@Answer", answer));

            return await NotifyChangedAsync(id).ConfigureAwait(false);
        });
    }

    /// <summary>
    /// Clears a delivered answer. Called once the worker has actually been told, so a
    /// later restart does not repeat it as though it were new.
    /// </summary>
    public Task ClearPendingAnswerAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("id is required", nameof(id));
        }

        return Task.Run(() =>
        {
            var db = _db;
            db.Execute("UPDATE DirectorGoals SET PendingAnswer = NULL WHERE Id = @Id",
                new SqliteParameter("@Id", id));
        });
    }

    /// <summary>
    /// Moves a goal to <paramref name="newIndex"/> in the queue (0 = next to run) and
    /// renumbers the queued set so positions stay contiguous. Out-of-range indices
    /// clamp to the ends rather than erroring - "put it first" and "put it last" are
    /// the two things anyone actually says.
    /// </summary>
    public Task<DirectorGoal?> ReprioritiseAsync(string id, int newIndex)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("id is required", nameof(id));
        }

        return Task.Run(async () =>
        {
            AutomatonDebug.Log($"DirectorGoalService.ReprioritiseAsync: Entry - id={id}, newIndex={newIndex}");

            var db = _db;

            var queued = db.Query(
                "SELECT Id FROM DirectorGoals WHERE Status = @Status COLLATE NOCASE ORDER BY Position ASC",
                new SqliteParameter("@Status", DirectorGoalStatus.Queued.ToString()))
                .Select(row => row["Id"] as string ?? string.Empty)
                .ToList();

            var currentIndex = queued.IndexOf(id);
            if (currentIndex < 0)
            {
                AutomatonDebug.LogWarning($"DirectorGoalService.ReprioritiseAsync: Exit - {id} is not queued");
                return await GetAsync(id).ConfigureAwait(false);
            }

            queued.RemoveAt(currentIndex);
            var target = Math.Clamp(newIndex, 0, queued.Count);
            queued.Insert(target, id);

            // Renumbered from 1 so a later QueueAsync (MAX(Position) + 1) always lands
            // behind the queue rather than colliding with it.
            for (int i = 0; i < queued.Count; i++)
            {
                db.Execute("UPDATE DirectorGoals SET Position = @Position WHERE Id = @Id",
                    new SqliteParameter("@Id", queued[i]),
                    new SqliteParameter("@Position", i + 1));
            }

            AutomatonDebug.Log($"DirectorGoalService.ReprioritiseAsync: Exit - {id} now at index {target} of {queued.Count}");
            return await NotifyChangedAsync(id).ConfigureAwait(false);
        });
    }

    public Task DeleteAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("id is required", nameof(id));
        }

        return Task.Run(() =>
        {
            AutomatonDebug.Log($"DirectorGoalService.DeleteAsync: Entry - id={id}");

            var db = _db;
            db.Execute("DELETE FROM DirectorGoals WHERE Id = @Id", new SqliteParameter("@Id", id));

            AutomatonDebug.Log($"DirectorGoalService.DeleteAsync: Exit - id={id}");
        });
    }

    /// <summary>
    /// Fixes up goals left mid-flight by a crash or a force-quit. Nothing is running
    /// at startup, so a stored Running is a lie; those go back in the queue to be
    /// picked up again. Blocked is left alone - its question is still unanswered.
    /// Returns how many were recovered.
    /// </summary>
    public Task<int> ReconcileInterruptedAsync()
    {
        return Task.Run(() =>
        {
            AutomatonDebug.Log("DirectorGoalService.ReconcileInterruptedAsync: Entry");

            var db = _db;

            // A run that had already said how it ended, when the process died before the worker
            // unwound, ends that way. Its task was updated in the same transaction as the report.
            var finishedByReport = 0;
            foreach (var row in db.Query("SELECT * FROM DirectorGoals WHERE Status = @Running COLLATE NOCASE AND ReportedOutcome IS NOT NULL AND ReportedRunId = RunId",
                         new SqliteParameter("@Running", DirectorGoalStatus.Running.ToString())))
            {
                var interrupted = RowToGoal(row);
                var status = interrupted.ReportedOutcome?.ToLowerInvariant() switch
                {
                    "done" => DirectorGoalStatus.Done,
                    "failed" => DirectorGoalStatus.Failed,
                    "blocked" => DirectorGoalStatus.Blocked,
                    _ => (DirectorGoalStatus?)null
                };

                if (status == null)
                {
                    continue;
                }

                db.Execute("UPDATE DirectorGoals SET Status = @Status, Outcome = COALESCE(@Outcome, Outcome), FinishedAt = @FinishedAt, LastStatus = 'Finished from its report after a restart' WHERE Id = @Id",
                    new SqliteParameter("@Status", status.Value.ToString()),
                    new SqliteParameter("@Outcome", (object?)interrupted.ReportedSummary ?? DBNull.Value),
                    new SqliteParameter("@FinishedAt", status == DirectorGoalStatus.Blocked ? DBNull.Value : DateTime.UtcNow.ToString("O")),
                    new SqliteParameter("@Id", interrupted.Id));
                finishedByReport++;
            }

            var recovered = db.Execute(@"
                UPDATE DirectorGoals
                SET Status = @Queued,
                    RunId = NULL,
                    LastStatus = 'Interrupted - requeued after restart'
                WHERE Status = @Running COLLATE NOCASE",
                new SqliteParameter("@Queued", DirectorGoalStatus.Queued.ToString()),
                new SqliteParameter("@Running", DirectorGoalStatus.Running.ToString()));

            // Tasks those runs had claimed are claimed by nobody now.
            var released = 0;
            try
            {
                released = new Goals.GoalTrackingService(db).ReleaseOrphanedWorkerClaims();
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"DirectorGoalService.ReconcileInterruptedAsync: could not release worker claims - {ex.Message}");
            }

            AutomatonDebug.Log($"DirectorGoalService.ReconcileInterruptedAsync: finished {finishedByReport} from their reports, released {released} task claim(s)");

            AutomatonDebug.Log($"DirectorGoalService.ReconcileInterruptedAsync: Exit - requeued {recovered} interrupted goal(s)");
            return recovered;
        });
    }

    /// <summary>
    /// Re-reads a goal and announces the change. Reading it back rather than mutating
    /// a caller's copy keeps the event payload consistent with what is actually stored.
    /// </summary>
    private async Task<DirectorGoal?> NotifyChangedAsync(string id)
    {
        var goal = await GetAsync(id).ConfigureAwait(false);
        if (goal == null)
        {
            AutomatonDebug.LogWarning($"DirectorGoalService.NotifyChangedAsync: {id} no longer exists");
            return null;
        }

        GoalChanged?.Invoke(goal);
        return goal;
    }

    private static DirectorGoal RowToGoal(Dictionary<string, object?> row)
    {
        return new DirectorGoal
        {
            Id = row["Id"] as string ?? string.Empty,
            Title = row["Title"] as string ?? string.Empty,
            Detail = row.TryGetValue("Detail", out var detail) ? detail as string : null,
            WorkingDirectory = row["WorkingDirectory"] as string ?? string.Empty,
            ProjectId = row.TryGetValue("ProjectId", out var projectId) ? projectId as string : null,
            OriginatingThreadId = row.TryGetValue("OriginatingThreadId", out var originThread) ? originThread as string : null,
            OriginatingSessionKey = row.TryGetValue("OriginatingSessionKey", out var originSession) ? originSession as string : null,
            Position = row.TryGetValue("Position", out var position) ? Convert.ToInt32(position ?? 0) : 0,
            Status = Enum.TryParse<DirectorGoalStatus>(row["Status"] as string, ignoreCase: true, out var status)
                ? status
                : DirectorGoalStatus.Queued,
            WorkerStateId = row.TryGetValue("WorkerStateId", out var worker) ? worker as string : null,
            LastStatus = row.TryGetValue("LastStatus", out var lastStatus) ? lastStatus as string : null,
            Outcome = row.TryGetValue("Outcome", out var outcome) ? outcome as string : null,
            BlockedQuestion = row.TryGetValue("BlockedQuestion", out var question) ? question as string : null,
            PendingAnswer = row.TryGetValue("PendingAnswer", out var answer) ? answer as string : null,
            ProjectGoalId = row.TryGetValue("ProjectGoalId", out var projectGoalId) ? projectGoalId as string : null,
            GoalTaskId = row.TryGetValue("GoalTaskId", out var goalTaskId) ? goalTaskId as string : null,
            ChainProjectGoal = row.TryGetValue("ChainProjectGoal", out var chain) && Convert.ToInt64(chain ?? 0L) != 0,
            RunId = row.TryGetValue("RunId", out var runId) ? runId as string : null,
            WorkerSessionId = row.TryGetValue("WorkerSessionId", out var workerSession) ? workerSession as string : null,
            ReportedOutcome = row.TryGetValue("ReportedOutcome", out var reportedOutcome) ? reportedOutcome as string : null,
            ReportedSummary = row.TryGetValue("ReportedSummary", out var reportedSummary) ? reportedSummary as string : null,
            ReportedRunId = row.TryGetValue("ReportedRunId", out var reportedRunId) ? reportedRunId as string : null,
            ReportedAt = row.TryGetValue("ReportedAt", out var reportedAt) ? ParseTimestamp(reportedAt as string) : null,
            CreatedAt = ParseTimestamp(row["CreatedAt"] as string) ?? DateTime.UtcNow,
            StartedAt = row.TryGetValue("StartedAt", out var started) ? ParseTimestamp(started as string) : null,
            FinishedAt = row.TryGetValue("FinishedAt", out var finished) ? ParseTimestamp(finished as string) : null
        };
    }

    /// <summary>
    /// Parses an ISO-8601 timestamp back to UTC, preserving the encoded kind. Plain
    /// DateTime.Parse shifts a 'Z' value by the local UTC offset - see
    /// CalendarService.ParseTimestamp for the same problem.
    /// </summary>
    private static DateTime? ParseTimestamp(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            return null;
        }

        return parsed.Kind == DateTimeKind.Local ? parsed.ToUniversalTime() : parsed;
    }
}
