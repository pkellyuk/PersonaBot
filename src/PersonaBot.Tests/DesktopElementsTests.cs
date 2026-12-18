using PersonaBot;
using SkiaSharp;
using Xunit;

public class DesktopElementsTests
{
    [Theory]
    [InlineData("libreoffice-writer", "Writer")]
    [InlineData("libreoffice-calc", "Spreadsheet")]
    [InlineData("XCalc", "Calculator")]
    [InlineData("XTerm", "Terminal")]
    [InlineData("notepad", "Other")]
    public void IdentifiesActiveClass(string name, string expected)
    {
        Assert.Equal(expected, DesktopElements.Identify($"WINDOW=19\nWM_CLASS(STRING) = \"shim\", \"{name}\"\n").ToString());
    }

    [Fact]
    public void DetectsAlignedCellsAndSeparateControls()
    {
        using var frame = new SKBitmap(480, 200);
        using var canvas = new SKCanvas(frame);
        using var white = new SKPaint { Color = SKColors.White };
        canvas.Clear(SKColors.Gray);
        for (int r = 0; r < 3; r++)
        for (int c = 0; c < 5; c++)
            canvas.DrawRect(10+c*82, 100+r*18, 81, 17, white);
        canvas.DrawRect(10, 10, 50, 25, white);
        canvas.DrawRect(70, 10, 260, 25, white);
        var ui = DesktopElements.Detect(DesktopApp.Spreadsheet, frame);
        Assert.Equal(15, ui.Cells.Length);
        Assert.Single(ui.Buttons);
        Assert.Single(ui.Fields);
    }

    [Fact]
    public void AppActionsRequireValidAddressesAndStayWithinTheirApp()
    {
        Assert.True(DesktopElements.Valid(DesktopApp.Writer, "LINE 3 | Review"));
        Assert.True(DesktopElements.Valid(DesktopApp.Writer, "APPEND Done"));
        Assert.False(DesktopElements.Valid(DesktopApp.Writer, "LINE 0 | Test"));
        Assert.False(DesktopElements.Valid(DesktopApp.Writer, "SEND document | 500,500 | text"));
        Assert.True(DesktopElements.Valid(DesktopApp.Spreadsheet, "CELL C5 | =SUM(C1:C4)"));
        Assert.False(DesktopElements.Valid(DesktopApp.Spreadsheet, "CELL B0 | 9"));
        Assert.False(DesktopElements.Valid(DesktopApp.Spreadsheet, "CELL B1 | =WEBSERVICE(A2)"));
        Assert.True(DesktopElements.Valid(DesktopApp.Calculator, "CALC 2*12-4"));
        Assert.False(DesktopElements.Valid(DesktopApp.Calculator, "CALC 2+4\nKEY enter"));
    }

    [Fact]
    public void VisibleSpreadsheetValuesMustMatchTheirCellsAndFormula()
    {
        var cells = new DesktopElements(DesktopApp.Spreadsheet, [], [],
            [new(31,100,79,20),new(111,100,79,20)]);
        var proof = new DesktopEvidence();
        proof.Edits.AddRange(["CELL A1 | 3","CELL A2 | 4","CELL A3 | =SUM(A1:A2)"]);
        DesktopEvidence.Line[] lines = [new(55,105,"3"),new(55,125,"4"),new(55,148,"7")];
        Assert.True(proof.Check(cells,lines,default,default));
        Assert.True(proof.CheckSelection(DesktopApp.Spreadsheet,"3\n4\n7"));
        Assert.False(proof.CheckSelection(DesktopApp.Spreadsheet,"3\n4\n8"));
        lines[2] = new(130,148,"7");
        Assert.False(proof.Check(cells,lines,default,default));
        lines[2] = new(55,148,"8");
        Assert.False(proof.Check(cells,lines,default,default));
    }

    [Fact]
    public void CalculatorCheckDoesNotExecuteArbitraryExpressions()
    {
        Assert.Equal("31", DesktopEvidence.Calculation("6*5+1"));
        Assert.Null(DesktopEvidence.Calculation("SUM(a)"));
        Assert.Null(DesktopEvidence.Calculation("1/0"));
    }

    [Fact]
    public void OfficeSelectionChecksPositionsAndAppendOrder()
    {
        var proof = new DesktopEvidence();
        proof.Edits.AddRange(["LINE 2 | Changed", "APPEND Last"]);
        Assert.True(proof.CheckSelection(DesktopApp.Writer, "Title\nChanged\nLast\n"));
        Assert.False(proof.CheckSelection(DesktopApp.Writer, "Changed\nTitle\nLast"));
        Assert.False(proof.CheckSelection(DesktopApp.Writer, "Title\nChanged\nLast\nExtra"));
        Assert.Null(proof.CheckSelection(DesktopApp.Writer, ""));
    }
}
