using System.Reflection;
using Automaton.Cli.Pages;
using Automaton.Cli.Services;
using Automaton.Cli.Shell;
using Automaton.Cli.Widgets;
using Automaton.Core.Interfaces;
using Terminal.Gui;
using Xunit;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class ComposerAttachmentTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    private readonly AppShell _shell;
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "composer", Guid.NewGuid().ToString("N"))).FullName;
    private ChatPage Chat => _shell.Chat;
    private ComposerView Composer => (ComposerView)typeof(ChatPage).GetField("_inputField", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Chat)!;

    public ComposerAttachmentTests()
    {
        Tui.Init(new FakeDriver()); _shell = new AppShell(); _shell.InitializeUi(); Pump();
        SynchronizationContext.SetSynchronizationContext(_previous);
        Chat.SetAttachmentFolder(_folder);
    }

    public void Dispose() { _shell.Dispose(); Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous); }
    private static void Pump() { for (var i = 0; i < 8; i++) Tui.MainLoop.MainIteration(); }
    private void Submit(string text)
    {
        Composer.Text = text;
        typeof(ChatPage).GetMethod("SubmitInput", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Chat, null);
        Pump();
    }
    private string File(string name) { var path = Path.Combine(_folder, name); System.IO.File.WriteAllText(path, "α😀 file"); return path; }
    private async Task<CliComposerInput> Read() => Assert.IsType<CliComposerInput>(await Chat.ReadInputAsync(new CancellationTokenSource(TimeSpan.FromSeconds(2)).Token));
    private static IEnumerable<View> Descendants(View root) => root.Subviews.SelectMany(view => new[] { view }.Concat(Descendants(view)));
    private static void Click(View root, string caption)
    {
        var button = Descendants(root).OfType<Button>().Single(item => item.Text.ToString() == caption);
        button.SetFocus(); button.ProcessKey(new(Key.Enter, new())); Pump();
    }

    [Fact]
    public async Task Attachment_menu_and_path_Enter_add_a_file_without_sending_or_erasing_the_composer()
    {
        var path = File("notes α 😀.txt"); Composer.Text = "Unsent draft";
        UiActionTestDriver.ChooseShell("Chat attachments"); Pump();
        var dialog = Assert.IsType<Dialog>(Chat.ForegroundModalView);
        var field = Descendants(dialog).OfType<TextField>().Single(); field.Text = "notes α 😀.txt"; field.SetFocus();
        Tui.Top.ProcessKey(new(Key.Enter, new())); Pump();
        var row = Assert.Single(Descendants(dialog).OfType<ListView>().Single().Source.ToList().Cast<object>());
        Assert.StartsWith("1. notes α 😀.txt", row.ToString());
        Assert.Equal("Unsent draft", Composer.Text); Assert.True(Chat.HasModalUi);
        Click(dialog, "Close"); Assert.False(Chat.HasModalUi);
        Submit("Send with file"); var input = await Read();
        Assert.Equal("Send with file", input.Text); Assert.Equal(path, Assert.Single(input.AttachmentPaths));
    }

    [Theory]
    [InlineData(50)]
    [InlineData(80)]
    [InlineData(120)]
    public void Files_action_does_not_overlap_send_at_narrow_widths_and_remains_available_in_the_menu(int width)
    {
        Tui.Top.Width = width; Tui.Top.Height = 24;
        for (var i = 0; i < 8; i++) { Tui.Top.LayoutSubviews(); Pump(); }
        var files = Descendants(Chat.Root).OfType<Button>().Single(button => button.Text.ToString()!.StartsWith("Files"));
        var send = Descendants(Chat.Root).OfType<Button>().Single(button => button.Text.ToString() == "Send");
        Assert.True(!files.Visible || files.Frame.Right <= send.Frame.X);
        UiActionTestDriver.ChooseShell("Chat attachments"); Pump(); Assert.NotNull(Chat.ForegroundModalView);
    }

    [Fact]
    public async Task Attachment_buttons_remove_and_clear_only_the_current_draft()
    {
        File("one.txt"); File("two.txt"); Chat.ShowAttachmentManager(); Pump();
        var dialog = Chat.ForegroundModalView!;
        var path = Descendants(dialog).OfType<TextField>().Single();
        foreach (var name in new[] { "one.txt", "two.txt" }) { path.Text = name; Click(dialog, "Add"); }
        var list = Descendants(dialog).OfType<ListView>().Single(); list.SetFocus(); list.ProcessKey(new(Key.CursorDown, new()));
        Click(dialog, "Remove"); Assert.Contains("one.txt", Assert.Single(list.Source.ToList().Cast<object>()).ToString());
        Click(dialog, "Clear"); Assert.Empty(list.Source.ToList());
        Click(dialog, "Close"); Submit("Text only"); Assert.Empty((await Read()).AttachmentPaths);
    }

    [Fact]
    public void Attachment_dialog_validates_files_and_limits_without_reading_file_contents()
    {
        Chat.ShowAttachmentManager(); Pump(); var dialog = Chat.ForegroundModalView!;
        var path = Descendants(dialog).OfType<TextField>().Single(); var list = Descendants(dialog).OfType<ListView>().Single();
        path.Text = "missing.txt"; Click(dialog, "Add"); Assert.Empty(list.Source.ToList());
        Assert.Contains(Descendants(dialog).OfType<Label>(), label => label.Text.ToString().Contains("existing regular file"));
        for (var i = 0; i < CliAttachments.MaxFiles; i++) { File(i + ".txt"); path.Text = i + ".txt"; Click(dialog, "Add"); }
        path.Text = "0.txt"; Click(dialog, "Add"); Assert.Equal(CliAttachments.MaxFiles, list.Source.ToList().Count);
        File("extra.txt"); path.Text = "extra.txt"; Click(dialog, "Add"); Assert.Equal(CliAttachments.MaxFiles, list.Source.ToList().Count);
        Assert.Contains(Descendants(dialog).OfType<Label>(), label => label.Text.ToString().Contains("at most"));
    }

    [Fact]
    public async Task Chat_switch_closes_attachment_dialog_and_clears_its_old_owner_draft()
    {
        File("one.txt"); Chat.ShowAttachmentManager(); Pump(); var dialog = Chat.ForegroundModalView!;
        Descendants(dialog).OfType<TextField>().Single().Text = "one.txt"; Click(dialog, "Add");
        Chat.ClearConversation(); Pump(); Assert.False(Chat.HasModalUi); Assert.DoesNotContain(dialog, Tui.Top.Subviews);
        Submit("New owner"); Assert.Empty((await Read()).AttachmentPaths);
    }

    [Fact]
    public async Task Relative_attachment_paths_keep_the_local_folder_shown_when_the_dialog_opened()
    {
        var original = File("same-name.txt");
        var other = Directory.CreateDirectory(Path.Combine(_folder, "other")).FullName;
        System.IO.File.WriteAllText(Path.Combine(other, "same-name.txt"), "Other folder file");
        Chat.ShowAttachmentManager(); Pump(); var dialog = Chat.ForegroundModalView!;
        Assert.Contains(Descendants(dialog).OfType<Label>(), label => label.Text.ToString() == "Local folder: " + _folder);
        Chat.SetAttachmentFolder(other);
        Descendants(dialog).OfType<TextField>().Single().Text = "same-name.txt"; Click(dialog, "Add");
        Click(dialog, "Close"); Submit("Original folder attachment"); Assert.Equal(original, Assert.Single((await Read()).AttachmentPaths));
    }

    [Fact]
    public async Task Transcript_refresh_and_deferred_focus_preserve_attachment_dialog_selection_and_draft()
    {
        var file = File("one.txt"); Chat.ShowAttachmentManager(); Pump(); var dialog = Chat.ForegroundModalView!;
        Descendants(dialog).OfType<TextField>().Single().Text = "one.txt"; Click(dialog, "Add");
        var list = Descendants(dialog).OfType<ListView>().Single(); list.SetFocus();
        typeof(ChatPage).GetMethod("FocusInput", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Chat, null);
        Chat.ReloadConversationTranscript(); Pump(); Assert.Same(dialog, Chat.ForegroundModalView); Assert.True(list.HasFocus);
        Tui.Top.ProcessKey(new(Key.Esc, new())); Pump(); Assert.False(Chat.HasModalUi);
        Submit("Same owner"); Assert.Equal(file, Assert.Single((await Read()).AttachmentPaths));
    }

    [Fact]
    public async Task Failed_preflight_restores_files_into_an_already_open_attachment_manager()
    {
        var file = File("restored.txt"); Submit("/attach restored.txt"); Submit("Preflight input"); var failed = await Read();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var next = Chat.ReadInputAsync(stop.Token); Pump();
        try
        {
            Chat.ShowAttachmentManager(); Pump(); var dialog = Chat.ForegroundModalView!;
            var field = Descendants(dialog).OfType<TextField>().Single(); field.Text = "Unfinished path";
            Chat.RestoreAttachmentDraft(failed); Pump();
            Assert.Contains("restored.txt", Assert.Single(Descendants(dialog).OfType<ListView>().Single().Source.ToList().Cast<object>()).ToString());
            Assert.Equal("Unfinished path", field.Text.ToString());
            Click(dialog, "Close"); Submit("Retry input"); var sent = Assert.IsType<CliComposerInput>(await next);
            Assert.Equal(file, Assert.Single(sent.AttachmentPaths));
        }
        finally { stop.Cancel(); }
    }

    [Fact]
    public async Task Attach_list_detach_and_attachment_only_submission_use_the_selected_local_folder()
    {
        var first = File("notes with spaces.md"); var second = File("second.txt");
        Submit("/attach \"notes with spaces.md\""); Submit("/attach second.txt"); Submit("/attachments");
        Submit("/detach 2"); Submit("");
        var input = await Read();
        Assert.Empty(input.Text); Assert.Equal(first, Assert.Single(input.AttachmentPaths)); Assert.True(Chat.IsCurrentInput(input));
        Submit("Follow-up"); Assert.Empty((await Read()).AttachmentPaths);
        Assert.False(Directory.Exists(Path.Combine(_folder, ".automaton")));
    }

    [Fact]
    public async Task SameChatScheduledRefreshPreservesQueuedInputAttachmentDraftAndInputIdentity()
    {
        var first = File("queued.txt"); var second = File("draft.txt");
        Chat.SetAssistantBusy(true);
        Submit("/attach queued.txt"); Submit("Queued input");
        Submit("/attach draft.txt"); Composer.Text = "Unsent follow-up α 😀";
        Chat.ReloadConversationTranscript(); Pump();
        Assert.Equal("Unsent follow-up α 😀", Composer.Text);
        Assert.True(Chat.TryDequeueInput(out var queued));
        Assert.Equal("Queued input", queued!.Text); Assert.True(Chat.IsCurrentInput(queued));
        Assert.Equal(first, Assert.Single(queued.AttachmentPaths));
        Chat.SetAssistantBusy(false); Submit("Draft input");
        Assert.Equal(second, Assert.Single((await Read()).AttachmentPaths));
    }

    [Fact]
    public async Task Queued_submissions_keep_their_own_file_snapshot_and_transcript_refresh_keeps_the_draft()
    {
        var first = File("one.txt"); var second = File("two.txt");
        Chat.SetAssistantBusy(true);
        Submit("/attach one.txt"); Submit("First"); Submit("/attach two.txt"); Submit("Second");
        Submit("/attach one.txt"); Composer.Text = "Unsent text";
        Chat.ReplaceTranscript([new Message { Role = "assistant", Content = "Owner final reply" }]); Pump();
        Assert.Equal("Unsent text", Composer.Text.ToString());
        Assert.True(Chat.TryDequeueInput(out var queuedFirst)); Assert.True(Chat.TryDequeueInput(out var queuedSecond));
        Assert.Equal(first, Assert.Single(queuedFirst!.AttachmentPaths)); Assert.Equal(second, Assert.Single(queuedSecond!.AttachmentPaths));
        Assert.Equal("First", queuedFirst.Text); Assert.Equal("Second", queuedSecond.Text);
        Chat.SetAssistantBusy(false); Submit(""); Assert.Equal(first, Assert.Single((await Read()).AttachmentPaths));
    }

    [Fact]
    public async Task Navigation_commands_preserve_files_and_a_chat_switch_invalidates_already_submitted_work()
    {
        var path = File("one.txt"); Submit("/attach one.txt"); Submit("/settings");
        Assert.Empty((await Read()).AttachmentPaths);
        Submit("With file"); var submitted = await Read(); Assert.Equal(path, Assert.Single(submitted.AttachmentPaths));
        Chat.ClearConversation(); Pump(); Assert.False(Chat.IsCurrentInput(submitted));
        Chat.RestoreAttachmentDraft(submitted); Pump(); Submit("New chat"); Assert.Empty((await Read()).AttachmentPaths);
    }

    [Fact]
    public async Task Failed_preflight_restores_files_without_overwriting_new_text_or_pending_files()
    {
        var first = File("one.txt"); var second = File("two.txt"); Submit("/attach one.txt"); Submit("Read this");
        var failed = await Read(); Submit("/attach two.txt"); Composer.Text = "New draft";
        Chat.RestoreAttachmentDraft(failed); Pump(); Assert.Equal("New draft", Composer.Text.ToString());
        Submit("Retry"); var retry = await Read(); Assert.Equal(new[] { second, first }, retry.AttachmentPaths);
    }

    [Fact]
    public async Task Invalid_paths_and_detach_commands_never_become_model_input_and_all_clears_draft()
    {
        Submit("/attach missing.txt"); Submit("/attach \"\""); Submit("/detach 99");
        File("one.txt"); Submit("/attach one.txt"); Submit("/detach all"); Submit("Text only");
        var input = await Read(); Assert.Equal("Text only", input.Text); Assert.Empty(input.AttachmentPaths);
    }

    [Fact]
    public async Task Queue_cancel_drops_only_that_submissions_files_and_immediate_keeps_its_files()
    {
        var first = File("one.txt"); var second = File("two.txt"); Chat.SetAssistantBusy(true);
        Submit("/attach one.txt"); Submit("First"); Submit("/attach two.txt"); Submit("Second");
        var queue = (System.Collections.IList)typeof(ChatPage).GetField("_queuedInputs", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Chat)!;
        var secondId = (string)queue[1]!.GetType().GetProperty("Id")!.GetValue(queue[1])!;
        typeof(ChatPage).GetMethod("MakeQueuedInputImmediate", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Chat, [secondId]);
        Assert.True(Chat.TryDequeueInput(out var immediate)); Assert.Equal(second, Assert.Single(immediate!.AttachmentPaths));
        var firstId = (string)queue[0]!.GetType().GetProperty("Id")!.GetValue(queue[0])!;
        typeof(ChatPage).GetMethod("CancelQueuedInput", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Chat, [firstId]);
        Assert.False(Chat.TryDequeueInput(out _)); Chat.SetAssistantBusy(false); Submit("Next"); Assert.Empty((await Read()).AttachmentPaths);
    }
}
