using System;
using System.IO;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.Models;

/// <summary>
/// Display wrapper around a prepared <see cref="ChatAttachment"/>.
///
/// The chips in the composer and the ones on a sent message are the same control, so
/// this carries everything either needs: a thumbnail for images, a readable size, and
/// the failure text when preparation did not work out.
/// </summary>
public partial class ChatAttachmentViewModel : ObservableObject, IDisposable
{
    private Bitmap? _thumbnail;
    private bool _disposed;

    public ChatAttachmentViewModel(ChatAttachment attachment)
    {
        Attachment = attachment;
    }

    public ChatAttachment Attachment { get; }

    public string FileName => Attachment.FileName;

    public bool IsImage => Attachment.IsImage;

    public bool HasError => !string.IsNullOrEmpty(Attachment.Error);

    public string? Error => Attachment.Error;

    /// <summary>Second line of the chip: the failure reason if there is one, else type and size.</summary>
    public string Detail => HasError
        ? Attachment.Error!
        : $"{DescribeKind()} · {AttachmentPreparer.FormatSize(Attachment.ByteSize)}";

    /// <summary>
    /// Decoded lazily and cached. Null for non-images and for images that failed to
    /// prepare, which the chip renders as a generic file icon instead.
    /// </summary>
    public Bitmap? Thumbnail
    {
        get
        {
            if (_thumbnail != null || _disposed || !IsImage || string.IsNullOrEmpty(Attachment.Base64Data))
            {
                return _thumbnail;
            }

            try
            {
                using var stream = new MemoryStream(Convert.FromBase64String(Attachment.Base64Data));
                _thumbnail = new Bitmap(stream);
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"ChatAttachmentViewModel.Thumbnail: {ex.GetType().Name}: {ex.Message}");
            }

            return _thumbnail;
        }
    }

    public bool HasThumbnail => Thumbnail != null;

    private string DescribeKind() => Attachment.Kind switch
    {
        ChatAttachmentKind.Image => "Image",
        ChatAttachmentKind.Text => "Text",
        _ => DescribeExtension()
    };

    private string DescribeExtension()
    {
        var extension = Path.GetExtension(Attachment.FileName);
        return string.IsNullOrEmpty(extension) ? "File" : extension.TrimStart('.').ToUpperInvariant();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _thumbnail?.Dispose();
        _thumbnail = null;
    }
}
