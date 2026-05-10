using System;

namespace Automaton.UI.Models;

public sealed class ProjectThreadSelectionEventArgs(Project project, ChatThread thread) : EventArgs
{
    public Project Project { get; } = project;

    public ChatThread Thread { get; } = thread;
}
