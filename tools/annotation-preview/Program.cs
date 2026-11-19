using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using PersonaBot;
using System.Reflection;

AppBuilder.Configure<Application>().UsePlatformDetect().WithInterFont().SetupWithoutStarting();
// Render the production Avalonia overlay without starting a VM or reading user data.
var output = Path.GetFullPath(args.Length > 0 ? args[0] : "artifacts/annotation-preview");
Directory.CreateDirectory(output);
var draw = typeof(DesktopSurface).GetMethod("DrawMarks", BindingFlags.NonPublic | BindingFlags.Static)!;
ScreenMark Mark(ScreenMarkKind kind, double x, double y, double x2, double y2, string text, string colour = "red") =>
    new(kind, new[]{(x,y),(x2,y2)},text, ScreenMarkParser.Colours[colour]);
var marks = new[]{
    Mark(ScreenMarkKind.Box,80,100,480,150,"First name is required", "yellow"),
    Mark(ScreenMarkKind.Box,80,215,480,265,"Last name is required"),
    Mark(ScreenMarkKind.Box,890,410,1275,460,"Line £61.60, Product Total £73.92 (= 61.60 × 1.2)"),
    Mark(ScreenMarkKind.Label,1240,20,1240,20,"This long caption near the right edge must wrap and remain fully visible", "green"),
    Mark(ScreenMarkKind.Label,1200,775,1200,775,"Bottom edge caption", "purple"),
    Mark(ScreenMarkKind.Box,80,100,480,150,"Second caption on the same target", "blue"),
    Mark(ScreenMarkKind.Arrow,650,200,480,240,"Click here next", "orange"),
    Mark(ScreenMarkKind.Circle,700,610,850,660,"Check this total", "green"),
    Mark(ScreenMarkKind.Highlight,80,550,480,585,"A translucent highlight", "yellow"),
    Mark(ScreenMarkKind.Underline,80,650,480,680,"Underline caption", "blue"),
    new ScreenMark(ScreenMarkKind.Pen, new[]{(600d,500d),(650d,520d),(700d,490d)},"Pen stroke",ScreenMarkParser.Colours["purple"])
};
foreach(var scale in new[]{1d,0.5,1.5})
{
    using var bitmap = new RenderTargetBitmap(new PixelSize((int)(1280*scale),(int)(800*scale)),new Vector(96,96));
    using(var context=bitmap.CreateDrawingContext())
    {
        context.FillRectangle(Brushes.WhiteSmoke,new Rect(0,0,1280*scale,800*scale));
        using(context.PushTransform(Matrix.CreateScale(scale,scale)))
        {
            for(int y=80; y<750; y+=115)
            {
                context.DrawRectangle(Brushes.White,new Pen(Brushes.LightGray,1),new Rect(80,y,400,65));
                context.DrawText(new FormattedText("Example checkout field",System.Globalization.CultureInfo.InvariantCulture,FlowDirection.LeftToRight,new Typeface("Inter"),16,Brushes.DimGray),new Point(94,y+20));
            }
            draw.Invoke(null,new object[]{context,marks,scale,new Size(1280,800)});
        }
    }
    bitmap.Save(Path.Combine(output,$"preview-{scale.ToString(System.Globalization.CultureInfo.InvariantCulture)}.png"));
    Console.WriteLine($"Rendered scale {scale}");
}
