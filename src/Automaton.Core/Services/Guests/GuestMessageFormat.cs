using System;
using System.Text;
using System.Text.RegularExpressions;

namespace Automaton.Core.Services.Guests;

/// <summary>
/// The <c>[Guest Name]</c> tag a guest's message is saved with.
/// </summary>
/// <remarks>
/// The tag is part of the saved message on purpose: it is what lets the model, the
/// owner's transcript and every later turn tell a guest from the owner, and it
/// survives compaction because the text it is in does. A guest typing a tag of their
/// own cannot pass as someone else - their text always goes after their real tag.
/// </remarks>
public static class GuestMessageFormat
{
    /// <summary>Longest guest name kept.</summary>
    public const int MaxNameLength = 40;

    private const string Prefix = "[Guest ";

    private static readonly Regex Tag = new(
        @"^\[Guest (?<name>[^\]\r\n]{1," + MaxNameLength + @"})\][ ]?(?<text>.*)$",
        RegexOptions.Singleline | RegexOptions.CultureInvariant);

    /// <summary>
    /// A display name made safe for the tag, or null when nothing usable is left.
    /// Whitespace is collapsed, control characters and brackets are dropped, and the
    /// result is cut to <see cref="MaxNameLength"/>.
    /// </summary>
    public static string? NormalizeName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            AutomatonDebug.Log("GuestMessageFormat.NormalizeName: empty name");
            return null;
        }

        var builder = new StringBuilder(raw.Length);
        var lastWasSpace = false;
        foreach (var character in raw.Trim())
        {
            // Whitespace first: a line break is a control character too, and should part
            // two words rather than run them together.
            if (char.IsWhiteSpace(character))
            {
                if (!lastWasSpace && builder.Length > 0)
                {
                    builder.Append(' ');
                }

                lastWasSpace = true;
                continue;
            }

            if (char.IsControl(character) || character is '[' or ']')
            {
                continue;
            }

            builder.Append(character);
            lastWasSpace = false;
        }

        var name = builder.ToString().Trim();
        if (name.Length > MaxNameLength)
        {
            name = name[..MaxNameLength].TrimEnd();
        }

        if (name.Length == 0)
        {
            AutomatonDebug.Log($"GuestMessageFormat.NormalizeName: '{raw}' has no usable characters");
            return null;
        }

        return name;
    }

    /// <summary>The message as saved: the guest's tag, then what they typed.</summary>
    public static string Wrap(string guestName, string text)
    {
        if (string.IsNullOrWhiteSpace(guestName))
        {
            throw new ArgumentException("A guest name is required.", nameof(guestName));
        }

        if (text == null)
        {
            throw new ArgumentNullException(nameof(text));
        }

        return Prefix + guestName + "] " + text;
    }

    /// <summary>
    /// Reads a saved message's tag back. False for a message with no tag, which is
    /// the owner's (or the system's).
    /// </summary>
    public static bool TryUnwrap(string? content, out string guestName, out string text)
    {
        guestName = string.Empty;
        text = content ?? string.Empty;
        if (string.IsNullOrEmpty(content) || !content.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var match = Tag.Match(content);
        if (!match.Success)
        {
            return false;
        }

        guestName = match.Groups["name"].Value;
        text = match.Groups["text"].Value;
        return true;
    }

    /// <summary>True when <paramref name="content"/> carries a guest tag.</summary>
    public static bool IsGuestMessage(string? content) => TryUnwrap(content, out _, out _);
}
