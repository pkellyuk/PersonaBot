using Avalonia.Media;

namespace Automaton.UI;

public static class UiIcons
{
    public static Geometry AppLogo { get; } = Geometry.Parse("M6,4 H18 A2,2 0 0 1 20,6 V16 A2,2 0 0 1 18,18 H14 L10,21 V18 H6 A2,2 0 0 1 4,16 V6 A2,2 0 0 1 6,4 Z M8,9 A1.5,1.5 0 1 0 8,12 A1.5,1.5 0 1 0 8,9 Z M16,9 A1.5,1.5 0 1 0 16,12 A1.5,1.5 0 1 0 16,9 Z M8,15 H16 V16.5 H8 Z");
    public static Geometry Device { get; } = Geometry.Parse("M4,5 H20 A2,2 0 0 1 22,7 V15 A2,2 0 0 1 20,17 H13 V19 H16 V21 H8 V19 H11 V17 H4 A2,2 0 0 1 2,15 V7 A2,2 0 0 1 4,5 Z M4,7 V15 H20 V7 H4 Z");
    public static Geometry Menu { get; } = Geometry.Parse("M3,5 H21 V7 H3 Z M3,11 H21 V13 H3 Z M3,17 H21 V19 H3 Z");
    public static Geometry Close { get; } = Geometry.Parse("M19,6.41 L17.59,5 L12,10.59 L6.41,5 L5,6.41 L10.59,12 L5,17.59 L6.41,19 L12,13.41 L17.59,19 L19,17.59 L13.41,12 L19,6.41 Z");
    public static Geometry Chat { get; } = Geometry.Parse("M4,5 H20 A2,2 0 0 1 22,7 V15 A2,2 0 0 1 20,17 H9 L4,21 V17 A2,2 0 0 1 2,15 V7 A2,2 0 0 1 4,5 Z");
    public static Geometry Files { get; } = Geometry.Parse("M4,5 H10 L12,7 H20 A2,2 0 0 1 22,9 V18 A2,2 0 0 1 20,20 H4 A2,2 0 0 1 2,18 V7 A2,2 0 0 1 4,5 Z");
    public static Geometry Tools { get; } = Geometry.Parse("M5,18 L10.5,12.5 L12.5,14.5 L7,20 H4 V17 Z M13.2,4.5 A4,4 0 0 1 19,9.8 L16.8,11 L13,7.2 Z");
    public static Geometry Settings { get; } = Geometry.Parse("M12,4 A2,2 0 1 0 12,8 A2,2 0 1 0 12,4 Z M11,1 H13 V4 H11 Z M11,20 H13 V23 H11 Z M1,11 H4 V13 H1 Z M20,11 H23 V13 H20 Z M4.2,4.2 L6.3,6.3 L4.9,7.7 L2.8,5.6 Z M17.7,17.7 L19.8,19.8 L18.4,21.2 L16.3,19.1 Z M17.7,6.3 L19.8,4.2 L21.2,5.6 L19.1,7.7 Z M4.2,19.8 L6.3,17.7 L7.7,19.1 L5.6,21.2 Z");
    public static Geometry MoveUp { get; } = Geometry.Parse("M12,5 L18,13 H6 Z");
    public static Geometry MoveDown { get; } = Geometry.Parse("M6,11 H18 L12,19 Z");
    public static Geometry Delete { get; } = Geometry.Parse("F1 M9,3 H15 V5 H20 V7 H4 V5 H9 V3 Z M6,8 H18 L17,21 H7 Z M9,10 V19 H11 V10 Z M13,10 V19 H15 V10 Z");
    public static Geometry Save { get; } = Geometry.Parse("M17,3 H5 C3.89,3 3,3.89 3,5 V19 A2,2 0 0 0 5,21 H19 A2,2 0 0 0 21,19 V7 Z M12,19 C9.79,19 8,17.21 8,15 C8,13.9 8.62,12.93 9.57,12.36 L12,14.79 L14.43,12.36 C15.38,12.93 16,13.9 16,15 C16,17.21 14.21,19 12,19 M12,5 L9.17,5 L12,7.83 L15,5 Z");
    public static Geometry Toggle { get; } = Geometry.Parse("M17,7 L17,5 L7,5 L7,7 L5,7 L5,5 A2,2 0 0 1 3,3 L3,19 A2,2 0 0 1 5,21 L19,21 A2,2 0 0 1 21,19 L21,7 Z");

    public static Geometry Goals { get; } = Geometry.Parse("M19,3 H14.82 C14.4,1.84 13.3,1 12,1 C10.7,1 9.6,1.84 9.18,3 H5 A2,2 0 0 0 3,5 V19 A2,2 0 0 0 5,21 H19 A2,2 0 0 0 21,19 V5 A2,2 0 0 0 19,3 M12,3 A1,1 0 0 1 13,4 A1,1 0 0 1 12,5 A1,1 0 0 1 11,4 A1,1 0 0 1 12,3 M14,15 H7 V13 H14 V15 M17,11 H7 V9 H17 V11 M17,7 H7 V5 H17 V7 Z");
    public static Geometry Projects { get; } = Geometry.Parse("M20,6 H12 L10,4 H4 A2,2 0 0 0 2,6 V18 A2,2 0 0 0 4,20 H20 A2,2 0 0 0 22,18 V8 A2,2 0 0 0 20,6 M20,18 H4 V6 H9 L11,8 H20 V18 Z");
    public static Geometry Refresh { get; } = Geometry.Parse("M17.65,6.35 C16.2,4.9 14.21,4 12,4 A8,8 0 0 0 4,12 A8,8 0 0 0 12,20 C15.73,20 18.84,17.45 19.73,14 H17.65 C16.83,16.33 14.61,18 12,18 A6,6 0 0 1 6,12 A6,6 0 0 1 12,6 C13.66,6 15.14,6.69 16.22,7.78 L13,11 H20 V4 L17.65,6.35 Z");
    public static Geometry Check { get; } = Geometry.Parse("M9,16.17 L4.83,12 L3.41,13.41 L9,19 L21,7 L19.59,5.59 L9,16.17 Z");
    public static Geometry Flag { get; } = Geometry.Parse("M14.4,6 L14,4 H5 V21 H7 V14 L12.6,14 L13,16 H20 V6 H14.4 Z");
    public static Geometry Blocked { get; } = Geometry.Parse("M12,2 A10,10 0 0 0 2,12 A10,10 0 0 0 12,22 A10,10 0 0 0 22,12 A10,10 0 0 0 12,2 M4,12 A8,8 0 0 1 12,4 C14.09,4 15.99,4.83 17.39,6.2 L6.2,17.39 C4.83,15.99 4,14.09 4,12 M12,20 C9.91,20 8.01,19.17 6.61,17.8 L17.8,6.61 C19.17,8.01 20,9.91 20,12 A8,8 0 0 1 12,20 Z");
    public static Geometry Complete { get; } = Geometry.Parse("M12,2 A10,10 0 0 1 22,12 A10,10 0 0 1 12,22 A10,10 0 0 1 2,12 A10,10 0 0 1 12,2 M12,4 A8,8 0 0 0 4,12 A8,8 0 0 0 12,20 A8,8 0 0 0 20,12 A8,8 0 0 0 12,4 M11,16.5 L6.5,12 L7.91,10.59 L11,13.67 L16.59,8.09 L18,9.5 L11,16.5 Z");
    public static Geometry Active { get; } = Geometry.Parse("M12,2 A10,10 0 0 1 22,12 A10,10 0 0 1 12,22 A10,10 0 0 1 2,12 A10,10 0 0 1 12,2 M12,4 A8,8 0 0 0 4,12 A8,8 0 0 0 12,20 A8,8 0 0 0 20,12 A8,8 0 0 0 12,4 M10,17 L10,7 L16,12 L10,17 Z");
    public static Geometry Add { get; } = Geometry.Parse("M19,13 H13 V19 H11 V13 H5 V11 H11 V5 H13 V11 H19 V13 Z");
    public static Geometry Expand { get; } = Geometry.Parse("M7,10 L12,15 L17,10 H7 Z");
    public static Geometry Collapse { get; } = Geometry.Parse("M7,15 L12,10 L17,15 H7 Z");
    public static Geometry Microphone { get; } = Geometry.Parse("M12,2 C13.1,2 14,2.9 14,4 L14,12 C14,13.1 13.1,14 12,14 C10.9,14 10,13.1 10,12 L10,4 C10,2.9 10.9,2 12,2 M18.36,12 C18.36,15.54 15.54,18.36 12,18.36 C8.46,18.36 5.64,15.54 5.64,12 L3.64,12 C3.64,15.79 6.71,18.86 10.5,18.86 L13.5,18.86 C17.29,18.86 20.36,15.79 20.36,12 L18.36,12 M8,22 L16,22 L16,20 L8,20 L8,22 Z");
    public static Geometry Spinner { get; } = Geometry.Parse("M12,2 A2,2 0 1 0 12,6 A2,2 0 1 0 12,2 Z M19,10 A2,2 0 1 0 19,14 A2,2 0 1 0 19,10 Z M12,18.5 A1.5,1.5 0 1 0 12,21.5 A1.5,1.5 0 1 0 12,18.5 Z");
    public static Geometry Rename { get; } = Geometry.Parse("M3,17.25 V21 H6.75 L17.81,9.94 L14.06,6.19 L3,17.25 M20.71,7.04 C21.1,6.65 21.1,6.02 20.71,5.63 L18.37,3.29 C17.98,2.9 17.35,2.9 16.96,3.29 L15.13,5.12 L18.88,8.87 L20.71,7.04 Z");
    public static Geometry Clone { get; } = Geometry.Parse("M19,17 V15 A2,2 0 0 0 17,13 H13 V11 A2,2 0 0 0 11,9 H9 A2,2 0 0 0 7,11 V13 A2,2 0 0 0 9,15 H11 V17 H17 M5,21 A2,2 0 0 0 7,19 V15 H9 A2,2 0 0 0 11,13 V11 H13 A2,2 0 0 0 15,9 V7 H19 A2,2 0 0 0 21,5 V3 A2,2 0 0 0 19,1 H9 A2,2 0 0 0 7,3 V5 A2,2 0 0 0 9,7 H11 V9 A2,2 0 0 0 13,11 V13 A2,2 0 0 0 15,15 H17 V19 A2,2 0 0 0 19,21 Z");
    public static Geometry Copy { get; } = Geometry.Parse("M16,1 H4 A2,2 0 0 0 2,3 V15 H4 V3 H16 V1 M19,5 H8 A2,2 0 0 0 6,7 V21 A2,2 0 0 0 8,23 H19 A2,2 0 0 0 21,21 V7 A2,2 0 0 0 19,5 M19,21 H8 V7 H19 V21 Z");
    public static Geometry OpenLink { get; } = Geometry.Parse("M14,3 H21 V10 H19 V6.41 L11.41,14 L10,12.59 L17.59,5 H14 V3 M5,5 H12 V7 H5 V19 H17 V12 H19 V19 A2,2 0 0 1 17,21 H5 A2,2 0 0 1 3,19 V7 A2,2 0 0 1 5,5 Z");
    public static Geometry Speaker { get; } = Geometry.Parse("M3,9 V15 H7 L12,20 V4 L7,9 H3 M16.5,12 C16.5,10.23 15.48,8.71 14,7.97 V14.03 C15.48,13.29 16.5,11.77 16.5,12 M14,3.23 V5.29 C16.89,6.15 19,8.83 19,12 C19,15.17 16.89,17.85 14,18.71 V20.77 C18.25,19.86 21.5,16.14 21.5,12 C21.5,7.86 18.25,4.14 14,3.23 Z");
    public static Geometry SpeakerMuted { get; } = Geometry.Parse("M3,9 V15 H7 L12,20 V4 L7,9 H3 M16.5,12 C16.5,10.23 15.48,8.71 14,7.97 V14.03 C15.48,13.29 16.5,11.77 16.5,12 M14,3.23 V5.29 C16.89,6.15 19,8.83 19,12 C19,15.17 16.89,17.85 14,18.71 V20.77 C18.25,19.86 21.5,16.14 21.5,12 C21.5,7.86 18.25,4.14 14,3.23 Z M12.71,2 L12.29,1.58 L14.59,0.71 L15.01,1.13 L12.71,2 M16.79,3.79 L15.71,2.71 L17.59,1.84 L18.67,2.92 L16.79,3.79 Z");
    public static Geometry ToolCalls { get; } = Geometry.Parse("M19,13 H13 V19 H11 V13 H5 V11 H11 V5 H13 V11 H19 V13 Z");
    public static Geometry OpenFolder { get; } = Geometry.Parse("M19,20 H5 A2,2 0 0 1 3,18 V8 H5 V18 H19 V20 M20,6 H12 L10,4 H4 A2,2 0 0 0 2,6 V18 A2,2 0 0 0 4,20 H20 A2,2 0 0 0 22,18 V8 A2,2 0 0 0 20,6 Z");
    public static Geometry Back { get; } = Geometry.Parse("M20,11 H7.83 L13.42,5.41 L12,4 L4,12 L12,20 L13.41,18.59 L7.83,13 H20 V11 Z");
    public static Geometry Calendar { get; } = Geometry.Parse("M19,4 H18 V2 H16 V4 H8 V2 H6 V4 H5 A2,2 0 0 0 3,6 V20 A2,2 0 0 0 5,22 H19 A2,2 0 0 0 21,20 V6 A2,2 0 0 0 19,4 M19,20 H5 V10 H19 V20 M19,8 H5 V6 H19 V8 M12,13 A1,1 0 0 1 13,14 A1,1 0 0 1 12,15 A1,1 0 0 1 11,14 A1,1 0 0 1 12,13 M7,13 A1,1 0 0 1 8,14 A1,1 0 0 1 7,15 A1,1 0 0 1 6,14 A1,1 0 0 1 7,13 M17,13 A1,1 0 0 1 18,14 A1,1 0 0 1 17,15 A1,1 0 0 1 16,14 A1,1 0 0 1 17,13 M12,17 A1,1 0 0 1 13,18 A1,1 0 0 1 12,19 A1,1 0 0 1 11,18 A1,1 0 0 1 12,17 M7,17 A1,1 0 0 1 8,18 A1,1 0 0 1 7,19 A1,1 0 0 1 6,18 A1,1 0 0 1 7,17 M17,17 A1,1 0 0 1 18,18 A1,1 0 0 1 17,19 A1,1 0 0 1 16,18 A1,1 0 0 1 17,17 Z");
    public static Geometry Inbox { get; } = Geometry.Parse("M19,3 H5 A2,2 0 0 0 3,5 V19 A2,2 0 0 0 5,21 H19 A2,2 0 0 0 21,19 V5 A2,2 0 0 0 19,3 M19,5 V13 H16 L14,16 H10 L8,13 H5 V5 H19 Z");

    /// <summary>A box with an arrow going in: archive a chat, and the list of archived chats.</summary>
    public static Geometry Archive { get; } = Geometry.Parse("M20.54,5.23 L19.15,3.55 C18.88,3.21 18.47,3 18,3 H6 C5.53,3 5.12,3.21 4.84,3.55 L3.46,5.23 C3.17,5.57 3,6 3,6.5 V19 A2,2 0 0 0 5,21 H19 A2,2 0 0 0 21,19 V6.5 C21,6 20.83,5.57 20.54,5.23 M12,17.5 L6.5,12 H10 V10 H14 V12 H17.5 L12,17.5 M5.12,5 L5.93,4 H17.93 L18.87,5 H5.12 Z");

    /// <summary>Stacked layers: a set of models to choose between, one of them loaded.</summary>
    /// <summary>A framed landscape: the Images page, where pictures are made.</summary>
    public static Geometry Image { get; } = Geometry.Parse("M21,19 L21,5 C21,3.9 20.1,3 19,3 L5,3 C3.9,3 3,3.9 3,5 L3,19 C3,20.1 3.9,21 5,21 L19,21 C20.1,21 21,20.1 21,19 Z M8.5,13.5 L11,16.51 L14.5,12 L19,18 L5,18 Z");

    /// <summary>A quaver: the Music page, where songs are made and played.</summary>
    public static Geometry Music { get; } = Geometry.Parse("M12,3 L12,13.55 C11.41,13.21 10.73,13 10,13 C7.79,13 6,14.79 6,17 C6,19.21 7.79,21 10,21 C12.21,21 14,19.21 14,17 L14,7 L18,7 L18,3 Z");

    public static Geometry Models { get; } = Geometry.Parse("M12,2 L22,7 L12,12 L2,7 Z M12,4.24 L5.87,7 L12,9.76 L18.13,7 Z M2,12 L4.24,10.88 L12,14.76 L19.76,10.88 L22,12 L12,17 Z M2,17 L4.24,15.88 L12,19.76 L19.76,15.88 L22,17 L12,22 Z");

    /// <summary>Paperclip: attach a file to the message being composed.</summary>
    public static Geometry Attach { get; } = Geometry.Parse("M16.5,6 V17.5 A4.5,4.5 0 0 1 12,22 A4.5,4.5 0 0 1 7.5,17.5 V5 A3,3 0 0 1 10.5,2 A3,3 0 0 1 13.5,5 V15.5 A1.5,1.5 0 0 1 12,17 A1.5,1.5 0 0 1 10.5,15.5 V6 H12 V15.5 A0.5,0.5 0 0 0 12.5,16 A0.5,0.5 0 0 0 13,15.5 V5 A1.75,1.75 0 0 0 11.25,3.25 A1.75,1.75 0 0 0 9.5,5 V17.5 A3,3 0 0 0 12.5,20.5 A3,3 0 0 0 15.5,17.5 V6 H16.5 Z");

    /// <summary>A page with a folded corner: a generic, non-image file attachment.</summary>
    public static Geometry Document { get; } = Geometry.Parse("M14,2 H6 A2,2 0 0 0 4,4 V20 A2,2 0 0 0 6,22 H18 A2,2 0 0 0 20,20 V8 L14,2 M18,20 H6 V4 H13 V9 H18 V20 Z");
}
