using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Automaton.Core.Services;
using Automaton.UI.Models;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    // ============================================================================
    // INPUT HISTORY NAVIGATION (per-chat)
    // ============================================================================

    /// <summary>
    /// Per-chat up-arrow input history: the recorded entries (oldest first) plus the
    /// transient navigation state (cursor and the draft saved when navigation started).
    /// </summary>
    private sealed class InputHistoryStore
    {
        public List<string> Entries { get; } = [];
        public int Index { get; set; } = -1;
        public string Draft { get; set; } = string.Empty;
        public bool Loaded { get; set; }
    }

    /// <summary>
    /// True while the user is stepping through the current chat's input history.
    /// Read by the composer key handler to decide whether Up/Down navigate history
    /// or move the caret. Deliberately does not load anything from the database.
    /// </summary>
    public bool IsNavigatingInputHistory
    {
        get
        {
            var session = _currentChatSession;
            return session != null
                && _inputHistoryBySession.TryGetValue(session.Key, out var store)
                && store.Index >= 0;
        }
    }

    /// <summary>
    /// Gets the history store for a chat, loading it from the database on first use.
    /// The load is a small indexed read and runs synchronously so the very first
    /// up-press (or send) can never record into - and thereby overwrite - an
    /// unloaded history.
    /// </summary>
    private InputHistoryStore GetInputHistoryStore(string sessionKey)
    {
        if (!_inputHistoryBySession.TryGetValue(sessionKey, out var store))
        {
            store = new InputHistoryStore();
            _inputHistoryBySession[sessionKey] = store;
        }

        if (!store.Loaded)
        {
            store.Entries.Clear();
            store.Entries.AddRange(LoadInputHistoryFromDatabase(sessionKey));
            store.Loaded = true;
        }

        return store;
    }

    private static List<string> LoadInputHistoryFromDatabase(string sessionKey)
    {
        try
        {
            return ConfigDatabase.Instance.GetInputHistory(sessionKey);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[MainWindowViewModel] Error loading input history for {sessionKey}: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Saves one chat's input history to the SQLite database. Only that chat's rows
    /// are replaced, so saving one chat can never clobber another chat's history.
    /// </summary>
    private void SaveInputHistoryToDatabase(string sessionKey, InputHistoryStore store)
    {
        var historySnapshot = store.Entries.ToList();

        Task.Run(() =>
        {
            try
            {
                ConfigDatabase.Instance.SaveInputHistory(sessionKey, historySnapshot);
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[MainWindowViewModel] Error saving input history for {sessionKey}: {ex.Message}");
            }
        }).FireAndForget();
    }

    /// <summary>
    /// Navigates through the current chat's input history (up/down).
    /// </summary>
    /// <param name="direction">-1 for up (older), 1 for down (newer)</param>
    public void NavigateInputHistory(int direction)
    {
        var session = _currentChatSession;
        if (session == null)
        {
            return;
        }

        var store = GetInputHistoryStore(session.Key);
        if (store.Entries.Count == 0)
        {
            return;
        }

        // If not currently navigating, save the current input as draft
        if (store.Index < 0)
        {
            if (direction < 0) // Going up (into history)
            {
                store.Draft = InputText;
                store.Index = store.Entries.Count - 1;
            }
            else
            {
                return; // Can't go down when not navigating
            }
        }
        else
        {
            // Adjust index based on direction
            if (direction > 0 && store.Index == store.Entries.Count - 1)
            {
                // Going down from the newest history item - restore the draft
                store.Index = -1;
            }
            else
            {
                store.Index = Math.Clamp(store.Index + direction, 0, store.Entries.Count - 1);
            }
        }

        // Set the input text based on current index
        _settingInputTextFromHistory = true;
        try
        {
            InputText = store.Index >= 0 ? store.Entries[store.Index] : store.Draft;
        }
        finally
        {
            _settingInputTextFromHistory = false;
        }
    }

    /// <summary>
    /// Records the user's input into the history of the chat it was sent to
    /// (called after sending a message).
    /// </summary>
    /// <param name="session">The chat the message was sent to</param>
    /// <param name="text">The text to record</param>
    public void RecordInputHistory(ChatSessionState session, string text)
    {
        if (session == null)
        {
            return;
        }

        var normalized = text.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return;
        }

        var store = GetInputHistoryStore(session.Key);

        // Add to history if it's not a duplicate of the last entry
        if (store.Entries.Count == 0 || store.Entries[^1] != normalized)
        {
            store.Entries.Add(normalized);

            // Trim history if it exceeds max entries
            if (store.Entries.Count > _maxHistoryEntries)
            {
                store.Entries.RemoveRange(0, store.Entries.Count - _maxHistoryEntries);
            }

            // Persist to SQLite
            SaveInputHistoryToDatabase(session.Key, store);
        }

        // Reset navigation state
        store.Index = -1;
        store.Draft = string.Empty;
    }

    /// <summary>
    /// Resets input history navigation state for one chat (called when the user
    /// switches away, so a half-stepped draft never leaks into another chat).
    /// </summary>
    public void ResetInputHistoryNavigation(string sessionKey)
    {
        if (_inputHistoryBySession.TryGetValue(sessionKey, out var store))
        {
            store.Index = -1;
            store.Draft = string.Empty;
        }
    }

    /// <summary>
    /// Drops a chat's input history from memory and the database (called when the
    /// thread is deleted).
    /// </summary>
    public void DiscardInputHistory(string sessionKey)
    {
        _inputHistoryBySession.Remove(sessionKey);

        Task.Run(() =>
        {
            try
            {
                ConfigDatabase.Instance.DeleteInputHistory(sessionKey);
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[MainWindowViewModel] Error deleting input history for {sessionKey}: {ex.Message}");
            }
        }).FireAndForget();
    }

    /// <summary>
    /// When the user edits the composer by hand while stepping through history,
    /// leave navigation: the next up-press re-saves the current text as the draft
    /// instead of silently discarding the edit.
    /// </summary>
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(InputText) || _settingInputTextFromHistory)
        {
            return;
        }

        var session = _currentChatSession;
        if (session == null)
        {
            return;
        }

        if (_inputHistoryBySession.TryGetValue(session.Key, out var store) && store.Index >= 0)
        {
            store.Index = -1;
            store.Draft = string.Empty;
        }
    }

}
