using System;

namespace Automaton.Core.Services;

/// <summary>
/// Thrown to unwind a worker's turn when it asks a question only the human can answer.
///
/// A blocked worker must not sit waiting: its turn holds a worker slot, and the human
/// is not watching that session - they are being spoken to by the Director. So the
/// question is recorded on the goal, the turn is abandoned, and the goal is picked up
/// again once an answer arrives.
///
/// Not a failure. <c>VoiceDirectorService</c> catches this specifically and leaves the
/// goal <see cref="Automaton.Core.Models.DirectorGoalStatus.Blocked"/> rather than
/// marking it failed or cancelled.
/// </summary>
public sealed class DirectorWorkerBlockedException : ConversationTurnHaltException
{
    public DirectorWorkerBlockedException(string goalId, string question)
        : base($"Worker for goal {goalId} is waiting on an answer: {question}")
    {
        GoalId = goalId;
        Question = question;
    }

    /// <summary>The goal whose worker stopped.</summary>
    public string GoalId { get; }

    /// <summary>What the worker asked, in its own words.</summary>
    public string Question { get; }
}
