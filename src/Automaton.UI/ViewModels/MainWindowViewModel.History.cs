using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Automaton.Core.Services;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    // ============================================================================
    // INPUT HISTORY NAVIGATION
    // ============================================================================

        /// <summary>
        /// Saves input history to SQLite database
        /// </summary>
        private void SaveInputHistoryToDatabase()
        {
            var historySnapshot = _inputHistory.ToList();

            Task.Run(() =>
            {
                try
                {
                    var db = Core.Services.ConfigDatabase.Instance;
                    db.SaveInputHistory(historySnapshot);
                }
                catch (Exception ex)
                {
                    AutomatonDebug.LogError($"[MainWindowViewModel] Error saving input history to database: {ex.Message}");
                }
            }).FireAndForget();
        }

        /// <summary>
        /// Navigates through input history (up/down)
        /// </summary>
        /// <param name="direction">-1 for up (older), 1 for down (newer)</param>
        public void NavigateInputHistory(int direction)
        {
            if (_inputHistory.Count == 0)
            {
                return;
            }

            // If not currently navigating, save the current input as draft
            if (_inputHistoryIndex < 0)
            {
                if (direction < 0) // Going up (into history)
                {
                    _inputHistoryDraft = InputText;
                    _inputHistoryIndex = _inputHistory.Count - 1;
                }
                else
                {
                    return; // Can't go down when not navigating
                }
            }
            else
            {
                // Adjust index based on direction
                if (direction > 0 && _inputHistoryIndex == _inputHistory.Count - 1)
                {
                    // Going down from the newest history item - restore the draft
                    _inputHistoryIndex = -1;
                }
                else
                {
                    _inputHistoryIndex = Math.Clamp(_inputHistoryIndex + direction, 0, _inputHistory.Count - 1);
                }
            }

            // Set the input text based on current index
            if (_inputHistoryIndex >= 0)
            {
                InputText = _inputHistory[_inputHistoryIndex];
            }
            else
            {
                // Index is -1, restore the draft
                InputText = _inputHistoryDraft;
            }
        }

        /// <summary>
        /// Records the current input to history (called after sending a message)
        /// </summary>
        /// <param name="text">The text to record</param>
        public void RecordInputHistory(string text)
        {
            var normalized = text.Trim();
            if (string.IsNullOrWhiteSpace(normalized))
            {
                return;
            }

            // Add to history if it's not a duplicate of the last entry
            if (_inputHistory.Count == 0 || _inputHistory[^1] != normalized)
            {
                _inputHistory.Add(normalized);

                // Trim history if it exceeds max entries
                if (_inputHistory.Count > _maxHistoryEntries)
                {
                    _inputHistory.RemoveRange(0, _inputHistory.Count - _maxHistoryEntries);
                }

                // Persist to SQLite
                SaveInputHistoryToDatabase();
            }

            // Reset navigation state
            _inputHistoryIndex = -1;
            _inputHistoryDraft = string.Empty;
        }

        /// <summary>
        /// Resets input history navigation state
        /// </summary>
        public void ResetInputHistoryNavigation()
        {
            _inputHistoryIndex = -1;
            _inputHistoryDraft = string.Empty;
        }

}
