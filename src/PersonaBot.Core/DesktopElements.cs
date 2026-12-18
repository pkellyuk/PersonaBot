using Automaton.Core.Services.ComputerUse;
using SkiaSharp;
using System.Text.RegularExpressions;

namespace PersonaBot;

internal enum DesktopApp { Other, Terminal, Calculator, Writer, Spreadsheet }

internal sealed record DesktopElements(DesktopApp App, ScreenRect[] Buttons, ScreenRect[] Fields, ScreenRect[] Cells)
{
    internal static DesktopApp Identify(string properties)
    {
        var line = properties.Split('\n').FirstOrDefault(s => s.StartsWith("WM_CLASS"))?.ToLowerInvariant() ?? "";
        if (line.Contains("libreoffice-writer")) return DesktopApp.Writer;
        if (line.Contains("libreoffice-calc")) return DesktopApp.Spreadsheet;
        if (line.Contains("xcalc")) return DesktopApp.Calculator;
        if (line.Contains("xterm")) return DesktopApp.Terminal;
        return DesktopApp.Other;
    }

    // Track bounded neutral horizontal spans. A repeated row of equal rectangles
    // distinguishes a sheet grid from toolbar controls and wide input fields.
    internal static DesktopElements Detect(DesktopApp app, SKBitmap frame)
    {
        var spans = new Dictionary<(int Left, int Right), (int First, int Last)>();
        var rectangles = new List<ScreenRect>();
        void Finish((int Left, int Right) x, (int First, int Last) y)
        {
            int height = y.Last-y.First+1;
            if (height is >= 10 and <= 90)
                rectangles.Add(new(x.Left, y.First, x.Right-x.Left, height));
        }
        using var converted = frame.ColorType == SKColorType.Bgra8888 ? null : SkiaImages.Normalise(frame);
        var pixels = converted ?? frame;
        var data = pixels.GetPixelSpan();
        for (int y=0; y<frame.Height; y++)
        {
            int left = -1;
            for (int x=0; x<=frame.Width; x++)
            {
                int offset = y*pixels.RowBytes + 4*x;
                if (x < frame.Width && data[offset] >= 234 && data[offset+1] >= 234 && data[offset+2] >= 234)
                {
                    if (left < 0) left=x;
                    continue;
                }
                if (left > 0 && x < frame.Width && x-left >= 28)
                {
                    var key = (left,x);
                    if (spans.TryGetValue(key, out var prev))
                    {
                        if (prev.Last == y-1) spans[key]=(prev.First,y);
                        else { Finish(key,prev); spans[key]=(y,y); }
                    }
                    else spans.Add(key,(y,y));
                }
                left=-1;
            }
        }
        foreach (var span in spans) Finish(span.Key, span.Value);
        var cells = app == DesktopApp.Spreadsheet
            ? rectangles.GroupBy(r => (r.Y,r.Height,r.Width)).Where(g => g.Count()>=4)
                .SelectMany(g=>g).OrderBy(r=>r.Y).ThenBy(r=>r.X).ToArray()
            : Array.Empty<ScreenRect>();
        var controls = rectangles.Except(cells).ToArray();
        return new(app, controls.Where(r=>r.Width<=180).ToArray(), controls.Where(r=>r.Width>180).ToArray(), cells);
    }

    internal string Describe() => $"{App}: {Buttons.Length} button candidates, {Fields.Length} field candidates, {Cells.Length} grid cells";

    internal ScreenRect[] Controls(ScreenRect active) =>
        Buttons.Concat(Fields).Where(r => r.X>=active.X && r.Y>=active.Y && r.Right<=active.Right && r.Bottom<=active.Bottom)
            .OrderBy(r=>r.Y).ThenBy(r=>r.X).Take(24).ToArray();

    internal static string Prompt(DesktopApp app) => app switch
    {
        DesktopApp.Writer => """
            Edit the active LibreOffice Writer document. Use only the following operations, then DONE.
            LINE n | replacement text   replaces the specified 1-based line without changing the other lines.
            APPEND text   adds a new paragraph at the end. Never include instructions in the literal text.
            Specify only the changes requested. Do not rewrite lines to be preserved.
            """,
        DesktopApp.Spreadsheet => """
            You are in LibreOffice Calc. Write one CELL address | value action per requested cell, then DONE.
            Example syntax: CELL C7 | 42
            Addresses use column letters and row numbers. Formulas must begin with = and reference the correct cells.
            """,
        DesktopApp.Calculator => """
            Use the active calculator. Output CALC followed by a single arithmetic expression with digits and operators (+ - * /).
            Use the operands in the goal. Do not include an equals sign. End with DONE on the next line.
            """,
        _ => ""
    };

    internal static string Grammar(DesktopApp app)
    {
        var action = app switch
        {
            DesktopApp.Writer => """("LINE " [1-9] [0-9]? " | " text | "APPEND " text)""",
            DesktopApp.Spreadsheet => """("CELL " [A-Z] [1-9] [0-9]? " | " text)""",
            DesktopApp.Calculator => """("CALC " [0-9] [0-9.+*/-]{0,63})""",
            _ => throw new ArgumentOutOfRangeException(nameof(app))
        };
        return "root ::= \"DONE\" | (" + action + " \"\\n\"){1,12} \"DONE\"" +
            "\ntext ::= [!-~] [ -~]{0,120}";
    }

    internal static bool Valid(DesktopApp app, string action) => app switch
    {
        DesktopApp.Writer => Regex.IsMatch(action, @"\A(?:LINE [1-9][0-9]? \| |APPEND )[!-~][ -~]{0,120}\z"),
        DesktopApp.Spreadsheet => Regex.IsMatch(action, @"\ACELL [A-Z][1-9][0-9]? \| (?:[^=+\-@ ][ -~]{0,120}|-?[0-9]+(?:\.[0-9]+)?|=(?:(?:SUM|AVERAGE|MIN|MAX|COUNT)\(|[A-Z][1-9]|[0-9])[A-Z0-9:(),.+*/-]{0,100})\z") &&
            !Regex.IsMatch(action, @"(?:WEBSERVICE|DDE|HYPERLINK|FILTERXML)\("),
        DesktopApp.Calculator => Regex.IsMatch(action, @"\ACALC [0-9][0-9.+*/-]{0,63}\z"),
        DesktopApp.Other when Regex.IsMatch(action, @"\APRESS [1-9][0-9]?\z") => true,
        _ => DesktopHistory.ValidAction(action)
    };
}
