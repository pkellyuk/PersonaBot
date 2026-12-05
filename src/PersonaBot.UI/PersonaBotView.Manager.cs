using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services.Goals;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using PersonaBot.Mascot;
using SkiaSharp;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private static readonly Lazy<Bitmap> ManagerPortrait = new(CreateManagerPortrait);
    private readonly DispatcherTimer _managerTimer = new();
    private Button? _managerModeButton;

    private static Bitmap CreateManagerPortrait()
    {
        var model = new MascotModel(MascotOutfit.Manager);
        var camera = new Renderer3D
        {
            CameraPosition = new Vector3(0, 1.98f, 2.45f),
            CameraTarget = new Vector3(0, 1.94f, 0),
            FieldOfViewDegrees = 37
        };
        using var surface = SKSurface.Create(new SKImageInfo(144, 144));
        surface.Canvas.Clear(SKColors.Transparent);
        camera.Render(surface.Canvas, 144, 144, model.Root, Matrix4x4.Identity);
        using var picture = surface.Snapshot();
        using var png = picture.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = png.AsStream();
        return new Bitmap(stream);
    }

    private Control BuildManagerShortcut()
    {
        var portrait = UiKit.Kind(new Button
        {
            Width = 52, Height = 48, Padding = new Thickness(1), CornerRadius = new CornerRadius(12),
            VerticalAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center, Cursor = new Cursor(StandardCursorType.Hand),
            Content = AvatarImage("manager", 44)
        }, ButtonKind.Secondary);
        AutomationProperties.SetName(portrait, Loc.Text("Open Manager chat"));
        ToolTip.SetTip(portrait, Loc.Text("Open Manager chat (Ctrl+Shift+M)"));
        portrait.Click += async (_, _) => await OpenManagerChatAsync();
        _managerModeButton = UiKit.TextButton(ManagerModeLabel(ManagerMode.Off), small: true);
        _managerModeButton.Click += (_, _) => ShowManagerSettings();
        RefreshManagerModeButton();
        return new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { portrait, _managerModeButton } };
    }

    private Task OpenManagerChatAsync() => _personas?.All.FirstOrDefault(persona => persona.Id == DefaultPersonas.ManagerId) is { } manager
        ? SwitchPersonaAsync(manager) : Task.CompletedTask;

    private void InitializeManagerSchedule(Grid root)
    {
        root.AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (e.Key != Key.M || e.KeyModifiers != (KeyModifiers.Control | KeyModifiers.Shift)) return;
            e.Handled = true;
            await OpenManagerChatAsync();
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        root.Loaded += (_, _) => ScheduleManagerCheck();
        root.DetachedFromVisualTree += (_, _) => _managerTimer.Stop();
        _managerTimer.Tick += async (_, _) =>
        {
            _managerTimer.Stop();
            try { await CheckOnActiveBotsAsync(); }
            finally { ScheduleManagerCheck(); }
        };
    }

    private void ScheduleManagerCheck()
    {
        _managerTimer.Stop();
        LoadManagerSupervision();
        RefreshManagerModeButton();
        if (_preview || _closing || _managerSupervision.Mode == ManagerMode.Off || !IsLoaded) return;
        _managerTimer.Interval = TimeSpan.FromMinutes(_managerSupervision.Minutes);
        _managerTimer.Start();
    }

    private void RefreshManagerModeButton()
    {
        if (_managerModeButton == null) return;
        _managerModeButton.IsVisible = _persona.Id == DefaultPersonas.ManagerId;
        _managerModeButton.Content = ManagerModeLabel(_managerSupervision.Mode);
    }

    private async Task<ToolResult> RunManagerToolAsync(string tool, string arguments, string? managerChatId, CancellationToken token) =>
        await Dispatcher.UIThread.InvokeAsync(() => RunManagerToolOnUiAsync(tool, arguments, managerChatId, token));

    private async Task<ToolResult> RunManagerToolOnUiAsync(string tool, string arguments, string? managerChatId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_closing || _machine == null || managerChatId == null)
            return ManagerResult("The Manager’s workspace is unavailable.");
        var manager = new CompanionChatKey(_machine.Id, DefaultPersonas.ManagerId, managerChatId);
        if (tool == ManagerConversation.Questions.Id)
        {
            using var question = JsonDocument.Parse(arguments);
            if (question.RootElement.TryGetProperty("broadcast", out var broadcast) && broadcast.ValueKind != JsonValueKind.False)
                return ManagerResult("Ask the person in this chat. Broadcasts are unavailable.");
            return await ManagerConversation.Questions.ExecuteAsync(arguments, new ToolContext
            {
                SessionId = managerChatId, CancellationToken = token,
                AskQuestionCallback = request => AskManagerQuestionAsync(manager, request, token)
            });
        }

        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments);
        var values = document.RootElement;
        string? Read(string name) => values.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()?.Trim() : null;
        var bots = CompanionChats().Where(chat => chat.Key.PersonaId != DefaultPersonas.ManagerId).ToArray();
        if (tool == ManagerConversation.ListWork)
        {
            var filter = Read("bot");
            var matches = string.IsNullOrWhiteSpace(filter) ? bots : bots.Where(chat => chat.Persona.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || chat.Key.PersonaId.Equals(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length == 0) return ManagerResult(Loc.Text("No saved worker chat matches that bot."));
            var rows = matches.Select(chat => (Chat: chat, State: ReadManagerBotState(chat, includeBacklog: true)))
                .OrderByDescending(row => row.State.Goals.Any(goal => goal.Goal.IsActive))
                .ThenByDescending(row => row.Chat.Updated).Take(30);
            return ManagerResult(JsonSerializer.Serialize(rows.Select(row => new
            {
                worker = row.Chat.Persona, chat_id = row.Chat.Key.ChatId, chat = row.Chat.Title, run = row.Chat.RunStatus,
                goals = row.State.Goals.Take(8).Select(item => new
                {
                    goal_id = item.Goal.Id, title = item.Goal.Title, status = item.Goal.Status.ToString(),
                    run = item.Run.State.ToString(), progress = item.Header.Progress.Describe()
                })
            })));
        }

        var chatId = Read("chat_id");
        var worker = bots.FirstOrDefault(bot => string.Equals(bot.Key.ChatId, chatId, StringComparison.Ordinal));
        if (worker == null) return ManagerResult(Loc.Text("Choose a worker chat returned by the list-work tool."));
        if (tool == ManagerConversation.ReadWorkerReply)
            return ReadWorkerReply(manager, worker);
        var goalId = Read("goal_id");
        if (tool == ManagerConversation.UpdateGoal)
            return UpdateWorkerGoal(worker, goalId, Read("description"), Read("position"));
        var message = Read("message");
        if (string.IsNullOrWhiteSpace(message) || message.Length > 4000)
            return ManagerResult(Loc.Text("A worker message must contain 1 to 4,000 characters."));
        var result = await SendManagerInstructionAsync(worker, goalId, message, manager, automatic: false, token);
        return ManagerResult(JsonSerializer.Serialize(new { worker = worker.Persona, sent = result.Sent, reply = result.Reply, status = result.Status }));
    }

    private ToolResult ReadWorkerReply(CompanionChatKey manager, CompanionChat worker)
    {
        var project = ExistingCompanionProject(worker.Key);
        if (CompanionRun(project, worker.Key.ChatId) != null)
            return ManagerResult(Loc.Format("{0} is still working.", worker.Persona));
        var store = OpenChatStore(CompanionPersona(worker.Key));
        var transcript = store.Load(worker.Key.ChatId).Transcript;
        var start = transcript.FindLastIndex(entry => entry.Role == "Manager");
        if (start < 0) return ManagerResult(Loc.Text("There is no Manager instruction in that chat."));
        var replies = transcript.Skip(start + 1)
            .TakeWhile(entry => entry.Role != "You")
            .Where(entry => entry.Role is "PersonaBot" or "Error")
            .ToArray();
        var reply = replies.LastOrDefault()?.Text;
        if (string.IsNullOrWhiteSpace(reply))
            return ManagerResult(Loc.Format("{0} has no saved reply to the instruction.", worker.Persona));
        AddManagerTranscript(manager, worker.Persona, reply);
        return ManagerResult(JsonSerializer.Serialize(new { worker = worker.Persona, reply }));
    }

    private ToolResult UpdateWorkerGoal(CompanionChat worker, string? goalId, string? description, string? position)
    {
        if (string.IsNullOrWhiteSpace(goalId) || (description == null && position == null))
            return ManagerResult(Loc.Text("Choose a goal and describe the change."));
        var (_, caller) = ManagerGoalScope(worker.Key);
        var service = ChatGoals.Open();
        var goal = service.GetGoal(caller, goalId);
        int? priority = position switch
        {
            "first" => checked(service.ListGoals(caller)[0].Goal.Priority - 1),
            "last" => checked(service.ListGoals(caller)[^1].Goal.Priority + 1),
            _ => null
        };
        var updated = service.UpdateGoalFields(caller, goal.Id, new GoalFieldChanges { Description = description, Priority = priority }, goal.Revision);
        return ManagerResult(Loc.Format("Updated “{0}” in {1}’s chat.", updated.Title, worker.Persona));
    }

    private static ToolResult ManagerResult(string output) => new() { Title = "Manager", Output = output };

    private void AddManagerTranscript(CompanionChatKey manager, string role, string text)
    {
        if (_closing || _machine?.Id != manager.MachineId) return;
        var managerProject = ExistingCompanionProject(manager);
        var run = CompanionRun(managerProject, manager.ChatId);
        if (run is { InBackground: true })
            run.Entries.Add(new TranscriptEntry(role, text, null, DateTimeOffset.Now));
        else if (IsCompanionChatOpen(managerProject, manager.ChatId))
            AppendMessage(role, text, fromRun: true);
        else
        {
            var store = OpenChatStore(CompanionPersona(manager));
            if (!store.Chats.Any(chat => chat.Id == manager.ChatId)) return;
            var state = store.Load(manager.ChatId);
            state.Transcript.Add(new TranscriptEntry(role, text, null, DateTimeOffset.Now));
            store.Save(manager.ChatId, state);
        }
    }

    private async Task<QuestionResponse> AskManagerQuestionAsync(CompanionChatKey manager, QuestionRequest request, CancellationToken token)
    {
        if (!IsCompanionChatOpen(ExistingCompanionProject(manager), manager.ChatId)) return QuestionResponse.Unanswered();
        var answered = new TaskCompletionSource<QuestionResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Answer(string text, IReadOnlyList<string> selected)
        {
            if (answered.TrySetResult(new QuestionResponse { Answer = text, SelectedOptions = [.. selected] }))
                AddManagerTranscript(manager, "You", text);
        }
        AppendMessage("PersonaBot", request.Question, fromRun: true);
        var options = new WrapPanel();
        var (choices, apply) = GuideOverlay.QuestionChoices(request, Answer);
        GuideOverlay.Fill(options, choices);
        var actions = new WrapPanel();
        GuideOverlay.Fill(actions, apply == null ? [] : [apply]);
        actions.IsVisible = true;
        var input = new TextBox { PlaceholderText = Loc.Text("Type your answer") };
        var send = UiKit.TextButton(Loc.Text("Send"), ButtonKind.Primary, small: true);
        void Send() { if (input.Text?.Trim() is { Length: > 0 } answer) Answer(answer, []); }
        send.Click += (_, _) => Send();
        input.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Send(); } };
        var skip = UiKit.TextButton(Loc.Text("Skip"), ButtonKind.Quiet, small: true);
        skip.Click += (_, _) => answered.TrySetResult(QuestionResponse.Unanswered());
        actions.Children.Add(send);
        actions.Children.Add(skip);
        var card = SpeechShape(new StackPanel { Spacing = 6, Children = { options, input, actions } }, "#22324A");
        _messages.Children.Add(card);
        Dispatcher.UIThread.Post(card.BringIntoView, DispatcherPriority.Loaded);
        try { return await answered.Task.WaitAsync(QuestionRequest.AnswerTimeout, token); }
        catch (TimeoutException) { return QuestionResponse.Unanswered(); }
        finally { _messages.Children.Remove(card); }
    }
}
