using Android.Content;

namespace AndroidHelper;

/// <summary>
/// Small helper that owns the entry point into the Chat Director activity.
/// Keep Director-specific Android plumbing here so the activity stays thin.
/// </summary>
public static class ChatDirectorHelper
{
    public const string FeatureName = "Chat Director";

    public static Intent CreateLaunchIntent(Context context)
    {
        return new Intent(context, typeof(ChatDirectorActivity));
    }

    public static void Launch(Context context)
    {
        context.StartActivity(CreateLaunchIntent(context));
    }

    public static string GetStatusMessage() =>
        "The Chat Director activity is ready. Wire this helper to the Automaton director session.";
}
