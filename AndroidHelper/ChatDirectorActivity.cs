using Android.App;
using Android.OS;
using Android.Views;
using Android.Widget;

namespace AndroidHelper;

[Activity(
    Label = "Chat Director",
    Theme = "@style/Theme.AppCompat.Light.NoActionBar",
    Exported = false)]
public class ChatDirectorActivity : Activity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        var layout = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new ViewGroup.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.MatchParent)
        };

        layout.AddView(new TextView(this)
        {
            Text = "Chat Director",
            TextSize = 24,
            Gravity = GravityFlags.Center
        });

        layout.AddView(new TextView(this)
        {
            Text = ChatDirectorHelper.GetStatusMessage(),
            Gravity = GravityFlags.Center
        });

        SetContentView(layout);
    }
}
