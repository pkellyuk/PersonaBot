using System;

namespace Automaton.Core.Services;

/// <summary>
/// Thrown from a permission or question callback to say that the turn must stop because only
/// the human can go on - an unattended calendar run that needs permission, or a Director worker
/// that asked something. Not a tool failure.
///
/// Tools cannot be relied on to let it through: several catch every exception and rewrap it as
/// their own error, which turned "stop, a human is needed" into an ordinary failed tool call that
/// the model read and carried on past. So <c>ConversationTurnProcessor</c> watches the callbacks
/// themselves, records the halt when one is raised, and stops the turn after that tool call
/// whatever the tool did with the exception.
/// </summary>
public abstract class ConversationTurnHaltException : Exception
{
    protected ConversationTurnHaltException(string message)
        : base(message)
    {
    }
}
