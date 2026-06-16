using System;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels
{
    public partial class CompactionNotificationDialogViewModel : ObservableObject
    {
        [ObservableProperty]
        private bool _isCompacting = true;

        [ObservableProperty]
        private string _title = "Compacting Context";

        [ObservableProperty]
        private string _message = "Compressing conversation history to save tokens...";

        [ObservableProperty]
        private int _estimatedTokens;

        [ObservableProperty]
        private int _finalTokens;

        [ObservableProperty]
        private int _triggerTokens;

        [ObservableProperty]
        private int _limitTokens;

        [ObservableProperty]
        private int _countdownSeconds = 4;

        public Action? OnClose { get; set; }

        private CancellationTokenSource? _countdownCts;

        public CompactionNotificationDialogViewModel()
        {
            // Start in compacting state, countdown will start when completed
        }

        /// <summary>
        /// Cancels the auto-dismiss countdown (if running) and asks the host
        /// to close the dialog. The underlying compaction continues in the
        /// background — this only dismisses the overlay so the user can read
        /// the chat again.
        /// </summary>
        [RelayCommand]
        private void Dismiss()
        {
            _countdownCts?.Cancel();
            _countdownCts?.Dispose();
            _countdownCts = null;
            OnClose?.Invoke();
        }

        public void SetCompleted(int estimatedTokens, int finalTokens, int triggerTokens, int limitTokens)
        {
            IsCompacting = false;
            EstimatedTokens = estimatedTokens;
            FinalTokens = finalTokens;
            TriggerTokens = triggerTokens;
            LimitTokens = limitTokens;
            Title = "Context Compacted";
            Message = "Your conversation context has been compressed to save tokens.";
            CountdownSeconds = 4;

            // Start the countdown timer when compaction completes
            StartCountdown();
        }

        private void StartCountdown()
        {
            _countdownCts = new CancellationTokenSource();
            var token = _countdownCts.Token;

            _ = Task.Run(async () =>
            {
                try
                {
                    while (CountdownSeconds > 0 && !token.IsCancellationRequested)
                    {
                        await Task.Delay(1000, token);
                        
                        // Update countdown on UI thread
                        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            CountdownSeconds--;
                            
                            // Auto-dismiss when countdown reaches 0
                            if (CountdownSeconds <= 0)
                            {
                                OnClose?.Invoke();
                            }
                        });
                    }
                }
                catch (OperationCanceledException)
                {
                    // Countdown was cancelled, ignore
                }
            }, token);
        }

        public void Dispose()
        {
            _countdownCts?.Cancel();
            _countdownCts?.Dispose();
        }
    }
}
