using System;
using System.Threading.Tasks;
using Automaton.Core.Services;
using Automaton.UI.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.ViewModels;

/// <summary>
/// Extension methods for Task handling
/// </summary>
static class TaskExtensions
{
    /// <summary>
    /// Fire-and-forget pattern for async methods that don't need to be awaited.
    /// Uses ContinueWith instead of async/await to avoid async void semantics.
    /// Properly handles exceptions and reports them without losing them.
    /// </summary>
    public static void FireAndForget(this Task task, Action<Exception>? errorHandler = null)
    {
        if (task == null)
            throw new ArgumentNullException(nameof(task));

        task.ContinueWith(t =>
        {
            if (t.IsFaulted)
            {
                var ex = t.Exception?.GetBaseException() ?? new Exception("Unknown error in FireAndForget task");
                AutomatonDebug.Log($"[TaskExtensions] FireAndForget task failed: {ex}");
                
                if (errorHandler != null)
                {
                    try
                    {
                        errorHandler(ex);
                    }
                    catch (Exception handlerEx)
                    {
                        AutomatonDebug.LogError($"[TaskExtensions] FireAndForget error handler failed: {handlerEx}");
                    }
                }
                else
                {
                    Automaton.UI.Services.AppErrorReporter.Report(
                        "Background Task Error",
                        ex,
                        "A background operation failed unexpectedly.");
                }
            }
            else if (t.IsCanceled)
            {
                AutomatonDebug.Log("[TaskExtensions] FireAndForget task was canceled");
            }
        }, TaskScheduler.Default);
    }

    /// <summary>
    /// Fire-and-forget with a friendly name for debugging.
    /// </summary>
    public static void FireAndForget(this Task task, string taskName, Action<Exception>? errorHandler = null)
    {
        if (task == null)
            throw new ArgumentNullException(nameof(task));

        task.ContinueWith(t =>
        {
            if (t.IsFaulted)
            {
                var ex = t.Exception?.GetBaseException() ?? new Exception($"Unknown error in FireAndForget: {taskName}");
                AutomatonDebug.Log($"[TaskExtensions] FireAndForget '{taskName}' failed: {ex}");
                
                if (errorHandler != null)
                {
                    try
                    {
                        errorHandler(ex);
                    }
                    catch (Exception handlerEx)
                    {
                        AutomatonDebug.LogError($"[TaskExtensions] FireAndForget '{taskName}' error handler failed: {handlerEx}");
                    }
                }
                else
                {
                    Automaton.UI.Services.AppErrorReporter.Report(
                        $"Background Task Error: {taskName}",
                        ex,
                        $"A background operation failed unexpectedly.");
                }
            }
            else if (t.IsCanceled)
            {
                AutomatonDebug.Log($"[TaskExtensions] FireAndForget '{taskName}' was canceled");
            }
        }, TaskScheduler.Default);
    }
}

/// <summary>
/// Represents a queued input item with observable properties for UI binding.
/// </summary>
public class QueuedInputItemViewModel : ObservableObject
{
    public string Id { get; }
    public string Text { get; }
    public DateTimeOffset CreatedAt { get; }
    public string Preview { get; }
    public int Index { get; }

    public QueuedInputItemViewModel(QueuedInputItem item, int index)
    {
        Id = item.Id;
        Text = item.Text;
        CreatedAt = item.CreatedAt;
        Index = index;
        
        // Create a preview of the text (truncated if too long)
        var cleaned = item.Text.Replace("\r\n", " ").Replace('\n', ' ').Trim();
        Preview = cleaned.Length > 50 ? cleaned[..50] + "..." : cleaned;
    }
}
