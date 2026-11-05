using Automaton.Cli.Services;
using Automaton.Cli.Shell;
using Automaton.Cli.Widgets;
using Terminal.Gui;

namespace Automaton.Cli.Pages;

internal sealed partial class ChatPage
{
    private Dialog? _attachmentDialog;
    private Button? _filesButton;
    private Action? _refreshAttachmentDialog;
    internal bool CanManageAttachments => BackgroundControlsAllowed && _inputField?.Enabled == true;

    // Caller holds the composer lock. Adding a path never reads its contents.
    private void AddAttachmentPathUnsafe(string argument, string? baseDirectory = null)
    {
        if (argument.Length >= 2 && (argument[0] == '"' && argument[^1] == '"' || argument[0] == '\'' && argument[^1] == '\'')) argument = argument[1..^1];
        if (string.IsNullOrWhiteSpace(argument)) throw new ArgumentException("Choose a file path.");
        var path = Path.GetFullPath(argument, baseDirectory ?? _attachmentFolder);
        var file = new FileInfo(path);
        if (!file.Exists || (file.Attributes & (FileAttributes.Directory | FileAttributes.Device)) != 0)
            throw new ArgumentException("Choose an existing regular file.");
        if (_attachmentPaths.Contains(path, StringComparer.Ordinal)) return;
        if (_attachmentPaths.Count >= CliAttachments.MaxFiles) throw new ArgumentException($"Attach at most {CliAttachments.MaxFiles} files. Remove a draft file first.");
        _attachmentPaths.Add(path);
    }

    internal void ShowAttachmentManager()
    {
        if (_disposed || _top == null || !BackgroundControlsAllowed) return;
        Guid scope;
        string folder;
        lock (_lock)
        {
            if (_isConversationSwitching || _peerSelectionRequired || _inputField?.Enabled != true) return;
            scope = _inputScope;
            folder = _attachmentFolder;
        }
        InvalidateReplySuggestion();
        var dialog = new Dialog("Attachments")
        { Width = Dim.Percent(90), Height = Dim.Function(() => Math.Min(20, Math.Max(12, (_top?.Bounds.Height ?? 24) * 3 / 4))), ColorScheme = Colors.Dialog };
        var path = new CliTextField("") { X = 1, Y = 2, Width = Dim.Fill(14), ColorScheme = CliTheme.DialogTextScheme };
        var add = new Button("Add") { X = Pos.AnchorEnd(11), Y = 2, Width = 10, ColorScheme = Colors.Dialog };
        var files = new ListView() { X = 1, Y = 4, Width = Dim.Fill(2), Height = Dim.Fill(5), ColorScheme = Colors.Dialog };
        var status = new Label("Changes update this draft. Files are read when sent.")
        { X = 1, Y = Pos.AnchorEnd(4), Width = Dim.Fill(2), Height = 2, ColorScheme = Colors.Dialog };
        var remove = new Button("Remove"); var clear = new Button("Clear"); var close = new Button("Close");
        dialog.Add(new Label("Local file path:") { X = 1, Y = 0, Width = Dim.Fill(2), ColorScheme = Colors.Dialog },
            new Label("Local folder: " + SearchPage.Clean(folder, 512)) { X = 1, Y = 1, Width = Dim.Fill(2), ColorScheme = Colors.Dialog }, path, add, files, status);
        dialog.AddButton(remove); dialog.AddButton(clear); dialog.AddButton(close);
        remove.X = 1; remove.Y = Pos.AnchorEnd(1);
        clear.X = Pos.Right(remove) + 1; clear.Y = Pos.AnchorEnd(1);
        close.X = Pos.Right(clear) + 1; close.Y = Pos.AnchorEnd(1);

        bool OwnsDraft() => !_disposed && ReferenceEquals(_attachmentDialog, dialog) && _inputScope == scope && !_isConversationSwitching && !_peerSelectionRequired;
        string[]? displayedPaths = null;
        void Refresh()
        {
            lock (_lock)
            {
                if (!OwnsDraft() || displayedPaths != null && displayedPaths.SequenceEqual(_attachmentPaths, StringComparer.Ordinal)) return;
                displayedPaths = _attachmentPaths.ToArray();
                var selected = files.SelectedItem;
                files.SetSource(_attachmentPaths.Select((value, index) =>
                    $"{index + 1}. {SearchPage.Clean(Path.GetFileName(value), 160)} — {SearchPage.Clean(Path.GetDirectoryName(value), 512)}").ToList());
                if (_attachmentPaths.Count > 0) files.SelectedItem = Math.Clamp(selected, 0, _attachmentPaths.Count - 1);
                remove.Enabled = clear.Enabled = _attachmentPaths.Count > 0;
                files.CanFocus = _attachmentPaths.Count > 0;
                _filesButton!.Text = _attachmentPaths.Count == 0 ? "Files" : $"Files ({_attachmentPaths.Count})";
            }
        }
        void Add()
        {
            try
            {
                lock (_lock)
                {
                    if (!OwnsDraft()) return;
                    AddAttachmentPathUnsafe((path.Text?.ToString() ?? "").Trim(), folder);
                }
                path.Text = ""; status.Text = "Added to this draft. Files are read when sent."; Refresh(); UpdateUi(); path.SetFocus();
            }
            catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            { status.Text = SearchPage.Clean(error.Message, 512); path.SetFocus(); }
        }
        add.Clicked += Add;
        path.KeyPress += args => { if (args.KeyEvent.Key == Key.Enter) { args.Handled = true; Add(); } };
        remove.Clicked += () =>
        {
            lock (_lock)
            {
                if (!OwnsDraft() || files.SelectedItem < 0 || files.SelectedItem >= _attachmentPaths.Count) return;
                _attachmentPaths.RemoveAt(files.SelectedItem);
            }
            status.Text = "Removed from this draft."; Refresh(); UpdateUi();
        };
        clear.Clicked += () =>
        {
            lock (_lock) { if (!OwnsDraft()) return; _attachmentPaths.Clear(); }
            status.Text = "Draft files cleared."; Refresh(); UpdateUi();
        };
        close.Clicked += CloseAttachmentManager;
        _attachmentDialog = dialog;
        _refreshAttachmentDialog = Refresh;
        Refresh(); _top.Add(dialog); _top.BringSubviewToFront(dialog); dialog.LayoutSubviews(); path.SetFocus();
    }

    private void CloseAttachmentManager()
    {
        var dialog = _attachmentDialog;
        if (dialog == null) return;
        _attachmentDialog = null;
        _refreshAttachmentDialog = null;
        // Move focus while the old controls still belong to the top-level.
        _inputField?.SetFocus();
        FocusInput();
        dialog.SuperView?.Remove(dialog); dialog.Dispose(); _top?.SetNeedsDisplay();
    }
}
