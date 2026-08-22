using Automaton.Core.ModelStudio;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.ViewModels;

/// <summary>
/// One row of the model list: a discovered model plus the two roles it can hold.
///
/// The roles are deliberately not on <see cref="ModelEntry"/>. That type describes what
/// was found on disk and is shared with the scanner; which model answers chat and which
/// one speaks is a choice recorded in config.json, and it changes while the files do not.
///
/// Both roles are exclusive across the list, but nothing here enforces that - the list
/// owner does, in response to these properties changing, because exclusivity is a property
/// of the list rather than of a row.
/// </summary>
public sealed partial class ModelListItem : ObservableObject
{
    public ModelListItem(ModelEntry entry)
    {
        Entry = entry ?? throw new ArgumentNullException(nameof(entry));
    }

    public ModelEntry Entry { get; }

    /// <summary>Ticked on the model llama-server runs for chat - the "Infer" column.</summary>
    [ObservableProperty] private bool isInference;

    /// <summary>Ticked on the model the Director speaks with - the "Voice" column.</summary>
    [ObservableProperty] private bool isVoice;

    // Pass-throughs so the row template and the view model read the entry without
    // reaching through it, and so the bindings stay as short as they were before rows
    // gained state of their own.
    public string Key => Entry.Key;
    public string Display => Entry.Display;
    public string Provider => Entry.Provider;
    public string Dir => Entry.Dir;
    public string PrimaryPath => Entry.PrimaryPath;
    public int FilesCount => Entry.FilesCount;
    public string SizeDisplay => Entry.SizeDisplay;
}
