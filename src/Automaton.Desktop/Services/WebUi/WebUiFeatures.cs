using System;
using System.Collections.Generic;
using Automaton.Core.Services;

namespace Automaton.Desktop.Services.WebUi;

/// <summary>
/// The master's services the browser's search panel and calendar answer from.
/// </summary>
/// <remarks>
/// <para>
/// Kept apart from the session service and the chat bridge because they are a
/// different kind of collaborator: the bridge is the one chat the desktop is
/// showing, while these reach the whole machine - every scheduled task, and the
/// transcript index behind Ctrl+Shift+F. Any of them may be absent (a build
/// without a scheduler, a test host with no search database), in which case the
/// matching route answers that the feature is unavailable rather than failing.
/// </para>
/// <para>
/// The search service is a factory rather than an instance because the shared
/// instance is rebuilt when the search database is replaced underneath it, which
/// happens once the master declares itself the writer. Resolving it per request
/// keeps the endpoint on the live one.
/// </para>
/// </remarks>
public sealed class WebUiFeatures
{
    /// <summary>The scheduled tasks, or <see langword="null"/> when the calendar is not served.</summary>
    public CalendarService? Calendar { get; init; }

    /// <summary>The scheduler that runs them, or <see langword="null"/> when nothing runs them here.</summary>
    public CalendarSchedulerService? Scheduler { get; init; }

    /// <summary>Resolves the transcript index, or <see langword="null"/> when search is not served.</summary>
    public Func<ConversationSearchService?>? Search { get; init; }

    /// <summary>
    /// Titles and projects for the conversations a search matched, by SessionId.
    /// Defaults to <see cref="ConversationHistoryReader.LoadSummaries"/>; a test host
    /// supplies its own so the shared config database is never touched.
    /// </summary>
    public Func<IReadOnlyCollection<string>, Dictionary<string, ConversationSummary>>? Summaries { get; init; }

    /// <summary>Nothing served: every feature route answers "unavailable".</summary>
    public static WebUiFeatures None { get; } = new();
}
