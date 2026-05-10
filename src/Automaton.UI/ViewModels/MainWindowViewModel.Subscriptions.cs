using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    // ============================================================================
    // PROJECT SUBSCRIPTION METHODS
    // ============================================================================



    private void UnsubscribeFromThread(ChatThread thread)
    {
        thread.PropertyChanged -= OnThreadPropertyChanged;
    }



    private void SubscribeToThread(ChatThread thread)
    {
        thread.PropertyChanged += OnThreadPropertyChanged;
    }



    private void UnsubscribeFromProject(Project project)
    {
        project.PropertyChanged -= OnProjectPropertyChanged;
        project.Threads.CollectionChanged -= OnProjectThreadsCollectionChanged;
        foreach (var thread in project.Threads)
        {
            UnsubscribeFromThread(thread);
        }
    }



    private void SubscribeToProject(Project project)
    {
        project.PropertyChanged += OnProjectPropertyChanged;
        project.Threads.CollectionChanged += OnProjectThreadsCollectionChanged;
        foreach (var thread in project.Threads)
        {
            SubscribeToThread(thread);
        }
    }









    private void HookProjectsViewModel(ProjectsViewModel projectsViewModel)
    {
        projectsViewModel.Projects.CollectionChanged += OnProjectsCollectionChanged;
        foreach (var project in projectsViewModel.Projects)
        {
            SubscribeToProject(project);
        }

        RebuildProjectsMenu();
    }

}
