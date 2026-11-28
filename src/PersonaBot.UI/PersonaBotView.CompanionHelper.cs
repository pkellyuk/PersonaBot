using System.Diagnostics;
using Automaton.Core.Interfaces;
using Avalonia.Threading;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private ObserverLook? _phoneLook;
    private IGuestScreen? _phoneLookScreen;
    private DateTimeOffset _phoneRemark;
    private bool _phoneLooking;
    private PhoneGuide? _companionGuide;

    public async Task<CompanionReply> SuggestCompanionHelpAsync(CompanionChatKey? key, bool requested, CancellationToken token)
    {
        if (_preview || _guiding || LiveChatRuns().Any() || _phoneLooking || string.IsNullOrWhiteSpace(_settings.Model) ||
            CompanionScreen(key) is not { } screen ||
            (!requested && LastAiActionAt != 0 && Environment.TickCount64 - LastAiActionAt < ObserverAfterBots.TotalMilliseconds) ||
            DateTimeOffset.UtcNow - _phoneRemark < (requested ? TimeSpan.FromSeconds(8) : Observer.RemarkGap))
            return new(Notice: requested ? Loc.Text("The helper is busy. Try again when the screen is idle.") : null);
        _phoneLooking = true;
        try
        {
            var png = await screen.CaptureAsync(token);
            var bounds = screen.ScreenBounds;
            var look = await Task.Run(() => ObserverEyes.Look(png, bounds.Width / 2, bounds.Height / 2, wholeDisplay: true), token);
            var previous = ReferenceEquals(_phoneLookScreen, screen) ? _phoneLook : null;
            if (!requested && (look == null || !Observer.WorthARemark(previous, look))) return new();
            _phoneLookScreen = screen;
            _phoneLook = look;
            _phoneRemark = DateTimeOffset.UtcNow;
            var result = await Observer.AskAsync(_settings, BotName, look ?? new("No readable text in this area.", null, []),
                [], [], [], token, requested ? png : null, wholeDisplay: true);
            if (result?.Say is not { Length: > 0 } say || _guiding || LiveChatRuns().Any() ||
                !ReferenceEquals(CompanionScreen(key), screen))
                return new(Notice: requested ? Loc.Text("The helper has no suggestion for this screen.") : null);
            return new(Suggestion: new(say, result.Question, result.Options));
        }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        {
            Trace.TraceWarning($"Phone helper could not inspect the screen ({error.GetType().Name}).");
            return new(Notice: requested ? Loc.Text("The helper couldn’t inspect this screen just now.") : null);
        }
        finally { _phoneLooking = false; }
    }

    public async Task<CompanionReply> StartCompanionGuideAsync(CompanionChatKey? source, string question, CancellationToken token)
    {
        if (!CanGuide || _guiding || _run != null || !ComposerReady || _vmChanging || _machine == null)
            return new(Error: Loc.Text("Guide Me needs a running, idle VM on the PC."));
        if (string.IsNullOrWhiteSpace(question)) return new(Error: Loc.Text("Enter what you’d like help with."));
        if (source != null) await OpenCompanionChatAsync(source, token);
        token.ThrowIfCancellationRequested();
        if (_guiding || _run != null || !CanGuide || _machine == null)
            return new(Error: Loc.Text("The VM became busy. Try Guide Me again when it’s idle."));
        var id = Guid.NewGuid();
        using var cancelled = token.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (_companionGuide is { } active && active.Id == id) EndGuide("phone guide start cancelled");
        }));
        var guide = new PhoneGuide(this, id);
        _companionGuide = guide;
        try
        {
            if (!await StartGuideAsync(question.Trim(), guide, useMainDisplay: true) || _chatStore == null)
                return new(Error: Loc.Text("The PC couldn’t start Guide Me."));
            token.ThrowIfCancellationRequested();
            guide.Attach(new(_machine.Id, _persona.Id, _chatStore.ActiveId));
            return new(Guide: guide.State);
        }
        finally
        {
            if (guide.Key == null)
            {
                if (_guiding) EndGuide("phone guide did not start");
                if (ReferenceEquals(_companionGuide, guide)) _companionGuide = null;
            }
        }
    }

    public CompanionReply UpdateCompanionGuide(Guid id, CompanionRequest request)
    {
        if (_companionGuide is not { Key: not null } guide || guide.Id != id || !_guiding)
            return new(Error: Loc.Text("This Guide Me session has ended."));
        if (request.Action == "guide-end")
        {
            EndGuide("closed on the phone");
            return new();
        }
        guide.RefreshLease();
        if (request.Action == "guide-reply")
        {
            if (request.Text is { Length: > 2_000 } || request.Choices is { Count: > 8 })
                return new(Error: Loc.Text("That guide reply is too long."));
            if (!guide.Respond(request))
                return new(Error: Loc.Text("That guide step is no longer waiting for this reply."), Guide: guide.State);
        }
        return new(Guide: guide.State);
    }

    private sealed class PhoneGuide(PersonaBotView view, Guid id) : IGuide
    {
        private readonly DispatcherTimer _lease = new() { Interval = TimeSpan.FromSeconds(25) };
        private CompanionGuideStep? _step;
        private TaskCompletionSource<CompanionRequest>? _answer;
        private string? _reply;
        public Guid Id { get; } = id;
        public CompanionChatKey? Key { get; private set; }
        public CompanionGuideState State => new(Id, Key!, view._run != null, _reply,
            _step is { } step ? step with { CanDelegate = view.BotMayAct } : null);

        public void Attach(CompanionChatKey key)
        {
            Key = key;
            view.GuideSaid += Said;
            view.GuideEnded += Ended;
            view.PersonClickedDesktop += Clicked;
            _lease.Tick += (_, _) => view.EndGuide("the phone stopped polling Guide Me");
            RefreshLease();
        }

        public void RefreshLease() { _lease.Stop(); _lease.Start(); }
        private void Said(string text) => _reply = text.Length > 2_000 ? text[..2_000] : text;
        private void Ended()
        {
            _lease.Stop();
            view.GuideSaid -= Said;
            view.GuideEnded -= Ended;
            view.PersonClickedDesktop -= Clicked;
            _answer?.TrySetCanceled();
            if (ReferenceEquals(view._companionGuide, this)) view._companionGuide = null;
        }
        private void Clicked(double x, double y)
        {
            if (_step is { Kind: "point-click" }) _answer?.TrySetResult(new("clicked"));
        }

        public bool Respond(CompanionRequest request)
        {
            if (_step == null && request.GuideStep == null && view._run == null && request.Text?.Trim() is { Length: > 0 } text)
            {
                _reply = null;
                view.ContinueGuide(text);
                return true;
            }
            if (_step is not { } step || step.Id != request.GuideStep || _answer == null) return false;
            var allowed = step.Kind switch
            {
                "question" => request.Value == "answer",
                "offer" => request.Value is "decline" or "do-step" or "complete",
                _ => request.Value is "answer" or "done" or "stuck" or "do-step" or "complete"
            };
            if (!allowed || (request.Value is "do-step" or "complete" && !view.BotMayAct)) return false;
            if (request.Choices?.Any(choice => !step.Options.Contains(choice)) == true ||
                (!step.Multiple && request.Choices is { Count: > 1 })) return false;
            return _answer.TrySetResult(request);
        }

        public async Task<GuideReply> PointAsync(GuidePointRequest request, CancellationToken token)
        {
            var bounds = await Dispatcher.UIThread.InvokeAsync(() => view._vm?.ScreenBounds);
            var x = bounds is { Width: > 1 } b ? Math.Clamp((request.X - b.X) / (b.Width - 1), 0, 1) : (double?)null;
            var y = bounds is { Height: > 1 } h ? Math.Clamp((request.Y - h.Y) / (h.Height - 1), 0, 1) : (double?)null;
            var answer = await WaitAsync(new(Guid.NewGuid(), request.WaitForClick ? "point-click" : "point",
                request.Say, request.Options ?? [], x, y), token);
            return answer?.Action == "clicked" ? new(GuideOutcome.Clicked) : answer?.Value switch
            {
                "done" => new(GuideOutcome.Done),
                "stuck" => new(GuideOutcome.Stuck),
                "do-step" => new(GuideOutcome.DoIt),
                "complete" => new(GuideOutcome.CompleteTask),
                "answer" => new(GuideOutcome.Said, answer.Text ?? answer.Choices?.FirstOrDefault()),
                _ => new(GuideOutcome.TimedOut)
            };
        }

        public async Task<QuestionResponse> AskAsync(QuestionRequest request, CancellationToken token)
        {
            var answer = await WaitAsync(new(Guid.NewGuid(), "question", request.Question,
                request.Options.Select(option => option.Label).ToArray(), Multiple: request.MultiSelect), token);
            return answer == null ? QuestionResponse.Unanswered() : new()
            {
                Answer = answer.Text ?? string.Join(", ", answer.Choices ?? []),
                SelectedOptions = [.. answer.Choices ?? []]
            };
        }

        public async Task<GuideOfferOutcome> OfferAsync(string step, CancellationToken token)
        {
            var answer = await WaitAsync(new(Guid.NewGuid(), "offer", Loc.Format("Shall I {0} for you?", step), []), token);
            return answer?.Value switch
            {
                "do-step" => GuideOfferOutcome.DoStep,
                "complete" => GuideOfferOutcome.CompleteTask,
                _ => GuideOfferOutcome.Declined
            };
        }

        private async Task<CompanionRequest?> WaitAsync(CompanionGuideStep step, CancellationToken token)
        {
            var answer = new TaskCompletionSource<CompanionRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!ReferenceEquals(view._companionGuide, this)) { answer.TrySetCanceled(); return; }
                _step = step;
                _answer = answer;
            });
            try { return await answer.Task.WaitAsync(TimeSpan.FromMinutes(5), token); }
            catch (TimeoutException) { return null; }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
            finally
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!ReferenceEquals(_answer, answer)) return;
                    _answer = null;
                    _step = null;
                });
            }
        }

        public void Failed() => _reply = Loc.Text("The bot couldn’t complete this guide turn. Check the guide chat on the PC for details.");
    }
}
