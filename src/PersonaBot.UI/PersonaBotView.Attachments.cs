using System.Diagnostics;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;

namespace PersonaBot;

/// <summary>
/// File attachments in the composer, after Automaton's chat (Automaton.UI ChatView and
/// MainWindowViewModel.Attachments): the paperclip opens a file picker, files can also be pasted
/// (Ctrl+V: image first, then files, then text) or dropped anywhere on the chat, and each staged file
/// shows as a chip (a thumbnail for images, a document glyph otherwise, its size, an × to remove it).
/// Files are prepared by Automaton.Core's <see cref="AttachmentPreparer"/> and delivered by
/// <see cref="GuestAttachments"/> (images and text to the AI, other files into the testing computer).
/// The frozen, annotated screenshot remains its own attachment (see SetAttachment).
/// </summary>
public sealed partial class PersonaBotView
{
    // A document outline for chips without a thumbnail.
    private static readonly Geometry DocumentIcon = Geometry.Parse("M6,2 H14 L20,8 V22 H6 Z M14,2 V8 H20 M9,13 H17 M9,17 H17");

    private readonly List<ChatAttachment> _files = [];
    private readonly WrapPanel _fileChips = new() { IsVisible = false, Margin = new Thickness(12, 0) };
    private readonly Button _attachFiles = UiKit.IconButton(UiIcons.Attach, Loc.Text("Attach files"));

    private void InitializeAttachments()
    {
        Trace.WriteLine("PersonaBotView.InitializeAttachments enter");
        ToolTip.SetTip(_attachFiles, Loc.Text("Attach files (or paste and drop them on the chat)"));
        _attachFiles.Click += async (_, _) => await PickFilesAsync();
        // Tunnel: TextBox handles Ctrl+V in a class handler that runs before any bubbling handler.
        _prompt.AddHandler(KeyDownEvent, OnPromptPreviewKeyDown, RoutingStrategies.Tunnel);
        Trace.WriteLine("PersonaBotView.InitializeAttachments exit");
    }

    /// <summary>Files dropped anywhere on the chat are attached: the composer box alone is a small target.</summary>
    private void EnableAttachmentDrop(Control chat)
    {
        ArgumentNullException.ThrowIfNull(chat);
        Trace.WriteLine($"PersonaBotView.EnableAttachmentDrop: drop enabled on {chat.GetType().Name}");
        DragDrop.SetAllowDrop(chat, true);
        chat.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
        chat.AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            e.Handled = true;
            if (!e.DataTransfer.Contains(DataFormat.File))
            {
                Trace.WriteLine("PersonaBotView.EnableAttachmentDrop: drop carried no files, ignored");
                return;
            }
            var paths = LocalPaths(e.DataTransfer.TryGetFiles());
            Trace.WriteLine($"PersonaBotView: {paths.Count} file(s) dropped on the chat");
            await AddFilesFromPathsAsync(paths);
        });
    }

    private async Task PickFilesAsync()
    {
        Trace.WriteLine("PersonaBotView.PickFilesAsync enter");
        var storage = (TopLevel.GetTopLevel(_attachFiles) ?? TopLevel.GetTopLevel(this))?.StorageProvider;
        if (storage == null)
        {
            Trace.TraceWarning("PersonaBotView.PickFilesAsync exit: no storage provider, files can't be picked");
            SetStatus(Loc.Text("Files can't be picked on this device."));
            return;
        }
        var picked = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.Text("Attach files"), AllowMultiple = true,
            FileTypeFilter =
            [
                new FilePickerFileType(Loc.Text("All files")) { Patterns = ["*"] },
                new FilePickerFileType(Loc.Text("Images")) { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.gif", "*.bmp", "*.webp"] },
                new FilePickerFileType(Loc.Text("Documents")) { Patterns = ["*.pdf", "*.doc", "*.docx", "*.xls", "*.xlsx", "*.ppt", "*.pptx", "*.txt", "*.md", "*.csv"] }
            ]
        });
        await AddFilesFromPathsAsync(LocalPaths(picked));
        Trace.WriteLine($"PersonaBotView.PickFilesAsync exit: {picked.Count} picked");
    }

    private async Task AddFilesFromPathsAsync(IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        Trace.WriteLine($"PersonaBotView.AddFilesFromPathsAsync enter: {paths.Count} path(s)");
        foreach (var path in paths.Where(p => !string.IsNullOrWhiteSpace(p)))
        {
            if (Directory.Exists(path))
            {
                Trace.WriteLine($"PersonaBotView.AddFilesFromPathsAsync: skipped folder '{Path.GetFileName(path)}'");
                SetStatus(Loc.Format("'{0}' is a folder; attach individual files instead.", Path.GetFileName(path)));
                continue;
            }
            AddFile(await AttachmentPreparer.PrepareFromFileAsync(path));
        }
        Trace.WriteLine($"PersonaBotView.AddFilesFromPathsAsync exit: {_files.Count} file(s) staged");
    }

    private void AddFile(ChatAttachment attachment)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        _files.Add(attachment);
        Trace.WriteLine($"PersonaBotView.AddFile: '{attachment.FileName}' kind={attachment.Kind} size={attachment.ByteSize} error={attachment.Error ?? "none"}");
        SetStatus(string.IsNullOrEmpty(attachment.Error) ? Loc.Format("Attached {0}.", attachment.FileName) : Loc.Format("Could not attach {0}: {1}", attachment.FileName, attachment.Error));
        RefreshFileChips();
    }

    private void RefreshFileChips()
    {
        foreach (var image in _fileChips.Children.SelectMany(chip => chip.GetLogicalDescendants().OfType<Image>()))
        {
            (image.Source as Bitmap)?.Dispose();
        }
        _fileChips.Children.Clear();
        foreach (var file in _files)
        {
            _fileChips.Children.Add(FileChip(file));
        }
        _fileChips.IsVisible = _files.Count > 0;
        Trace.WriteLine($"PersonaBotView.RefreshFileChips: {_files.Count} chip(s)");
    }

    private Control FileChip(ChatAttachment file)
    {
        var failed = !string.IsNullOrEmpty(file.Error);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        Bitmap? thumbnail = null;
        if (file.IsImage && !failed && !string.IsNullOrEmpty(file.Base64Data))
        {
            try { thumbnail = new Bitmap(new MemoryStream(Convert.FromBase64String(file.Base64Data))); }
            catch (Exception ex) { Trace.WriteLine($"PersonaBotView.FileChip: thumbnail failed: {ex.Message}"); }
        }
        row.Children.Add(thumbnail != null
            ? new Border { Width = 32, Height = 32, CornerRadius = new CornerRadius(4), ClipToBounds = true, Child = new Image { Source = thumbnail, Stretch = Stretch.UniformToFill } }
            : new PathIcon { Data = DocumentIcon, Width = 18, Height = 18, Foreground = Brush("#A9B5CC"), VerticalAlignment = VerticalAlignment.Center });
        var names = new StackPanel { MaxWidth = 180, VerticalAlignment = VerticalAlignment.Center };
        names.Children.Add(new TextBlock { Text = file.FileName, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Brush("#F3F7FF") });
        names.Children.Add(new TextBlock
        {
            Text = failed ? file.Error : $"{Describe(file)} · {AttachmentPreparer.FormatSize(file.ByteSize)}",
            FontSize = 10, Opacity = 0.7, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Brush(failed ? "#FCA5A5" : "#A9B5CC")
        });
        row.Children.Add(names);
        var remove = new Button
        {
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(2), VerticalAlignment = VerticalAlignment.Center,
            Content = new TextBlock { Text = "✕", FontSize = 11, Foreground = Brush("#A9B5CC") }
        };
        ToolTip.SetTip(remove, Loc.Text("Remove this attachment"));
        remove.Click += (_, _) =>
        {
            Trace.WriteLine($"PersonaBotView.FileChip: remove clicked for '{file.FileName}'");
            _files.Remove(file);
            RefreshFileChips();
        };
        row.Children.Add(remove);
        return new Border
        {
            Background = Brush("#1B263B"), BorderBrush = Brush(failed ? "#EF4444" : "#2A3853"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 6), Margin = new Thickness(0, 0, 8, 8), Child = row
        };
    }

    private static string Describe(ChatAttachment file) => file.Kind switch
    {
        ChatAttachmentKind.Image => Loc.Text("Image"),
        ChatAttachmentKind.Text => Loc.Text("Text"),
        _ => string.IsNullOrEmpty(Path.GetExtension(file.FileName)) ? Loc.Text("File") : Path.GetExtension(file.FileName).TrimStart('.').ToUpperInvariant()
    };

    /// <summary>Takes the staged files for sending and clears the chips.</summary>
    private List<ChatAttachment> TakeFiles()
    {
        var taken = _files.ToList();
        Trace.WriteLine($"PersonaBotView.TakeFiles: taking {taken.Count} file(s) for sending");
        _files.Clear();
        RefreshFileChips();
        return taken;
    }

    /// <summary>What the transcript shows for a sent message: the text plus a line naming its files.</summary>
    private static string WithFileNames(string text, IReadOnlyList<ChatAttachment>? files) =>
        files is not { Count: > 0 } ? text : text + "\n\n📎 " + string.Join(", ", files.Select(f => f.FileName));

    /// <summary>The first attached image, shown as the message's picture when there's no annotated screenshot.</summary>
    private static byte[]? FirstImage(IReadOnlyList<ChatAttachment>? files)
    {
        var image = files?.FirstOrDefault(f => f.IsImage && string.IsNullOrEmpty(f.Error) && !string.IsNullOrEmpty(f.Base64Data));
        return image == null ? null : Convert.FromBase64String(image.Base64Data!);
    }

    private void OnPromptPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.V || !e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
        // Handled now and finished asynchronously: deciding whether the clipboard holds an image needs an
        // await, and the TextBox's own paste must not run first.
        e.Handled = true;
        _ = PasteIntoComposerAsync();
    }

    /// <summary>Image first, then files, then text: a copied picture usually also carries an HTML or text flavour.</summary>
    private async Task PasteIntoComposerAsync()
    {
        var clipboard = (TopLevel.GetTopLevel(_prompt) ?? TopLevel.GetTopLevel(this))?.Clipboard;
        if (clipboard == null)
        {
            Trace.TraceWarning("PersonaBotView.PasteIntoComposerAsync: no clipboard, nothing pasted");
            return;
        }
        Trace.WriteLine("PersonaBotView.PasteIntoComposerAsync enter");
        try
        {
            using var transfer = await clipboard.TryGetDataAsync();
            if (transfer == null)
            {
                Trace.WriteLine("PersonaBotView.PasteIntoComposerAsync exit: clipboard is empty");
                return;
            }
            Trace.WriteLine($"PersonaBotView.PasteIntoComposerAsync: formats=[{string.Join(", ", transfer.Formats)}]");
            if (transfer.Contains(DataFormat.Bitmap) && await transfer.TryGetBitmapAsync() is { } bitmap)
            {
                using (bitmap)
                {
                    using var stream = new MemoryStream();
                    bitmap.Save(stream);
                    var bytes = stream.ToArray();
                    Trace.WriteLine($"PersonaBotView.PasteIntoComposerAsync: pasting an image, {bytes.Length} bytes");
                    AddFile(await Task.Run(() => AttachmentPreparer.Prepare($"pasted-{DateTime.Now:yyyyMMdd-HHmmss}.png", bytes)));
                }
                Trace.WriteLine("PersonaBotView.PasteIntoComposerAsync exit: image attached");
                return;
            }
            if (transfer.Contains(DataFormat.File))
            {
                var paths = LocalPaths(await transfer.TryGetFilesAsync());
                Trace.WriteLine($"PersonaBotView.PasteIntoComposerAsync: clipboard has {paths.Count} local file(s)");
                if (paths.Count > 0)
                {
                    await AddFilesFromPathsAsync(paths);
                    Trace.WriteLine("PersonaBotView.PasteIntoComposerAsync exit: files attached");
                    return;
                }
            }
            var text = await transfer.TryGetTextAsync();
            if (!string.IsNullOrEmpty(text)) InsertIntoPrompt(text);
            Trace.WriteLine($"PersonaBotView.PasteIntoComposerAsync exit: text pasted, {text?.Length ?? 0} chars");
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"PersonaBotView.PasteIntoComposerAsync: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>What the TextBox's own paste would have done, since it was suppressed.</summary>
    private void InsertIntoPrompt(string text)
    {
        var current = _prompt.Text ?? "";
        var start = Math.Clamp(Math.Min(_prompt.SelectionStart, _prompt.SelectionEnd), 0, current.Length);
        var end = Math.Clamp(Math.Max(_prompt.SelectionStart, _prompt.SelectionEnd), 0, current.Length);
        _prompt.Text = current[..start] + text + current[end..];
        _prompt.CaretIndex = start + text.Length;
        _prompt.SelectionStart = _prompt.SelectionEnd = _prompt.CaretIndex;
    }

    private static List<string> LocalPaths(IEnumerable<IStorageItem?>? items) =>
        (items ?? []).Where(item => item != null).Select(item => item!.TryGetLocalPath()).Where(path => !string.IsNullOrWhiteSpace(path)).Select(path => path!).ToList();
}
