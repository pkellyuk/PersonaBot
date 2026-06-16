using System;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels
{
    public partial class ProviderShareNotificationDialogViewModel : ObservableObject
    {
        [ObservableProperty]
        private string _title = "Provider Share";

        [ObservableProperty]
        private string _message = string.Empty;

        [ObservableProperty]
        private string _subtitle = "Provider Configuration";

        [ObservableProperty]
        private int _countdownSeconds = 3;

        [ObservableProperty]
        private bool _isCountingDown;

        public Action? OnClose { get; set; }

        private CancellationTokenSource? _countdownCts;

        public ProviderShareNotificationDialogViewModel()
        {
        }

        public void Show(string title, string message, int countdownSeconds = 3, string? subtitle = null)
        {
            Title = title;
            Message = message;
            Subtitle = string.IsNullOrWhiteSpace(subtitle) ? "Provider Configuration" : subtitle;
            CountdownSeconds = countdownSeconds;
            if (countdownSeconds <= 0)
            {
                IsCountingDown = false;
                return;
            }

            IsCountingDown = true;
            StartCountdown();
        }

        private void StartCountdown()
        {
            _countdownCts?.Cancel();
            _countdownCts?.Dispose();
            _countdownCts = new CancellationTokenSource();
            var token = _countdownCts.Token;

            _ = Task.Run(async () =>
            {
                try
                {
                    while (CountdownSeconds > 0 && !token.IsCancellationRequested)
                    {
                        await Task.Delay(1000, token);

                        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            CountdownSeconds--;

                            if (CountdownSeconds <= 0)
                            {
                                IsCountingDown = false;
                                OnClose?.Invoke();
                            }
                        });
                    }
                }
                catch (OperationCanceledException)
                {
                }
            }, token);
        }

        [RelayCommand]
        private void Dismiss()
        {
            _countdownCts?.Cancel();
            _countdownCts?.Dispose();
            _countdownCts = null;
            IsCountingDown = false;
            OnClose?.Invoke();
        }

        public void Dispose()
        {
            _countdownCts?.Cancel();
            _countdownCts?.Dispose();
        }
    }
}
