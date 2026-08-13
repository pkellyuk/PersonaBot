using Android.App;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;

namespace AndroidHelper;

[Application]
public class AvaloniaApplication : AvaloniaAndroidApplication<App>
{
    public AvaloniaApplication(nint javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        return base.CustomizeAppBuilder(builder)
            .WithInterFont();
    }
}
