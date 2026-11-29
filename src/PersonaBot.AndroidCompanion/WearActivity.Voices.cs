using Android.Content;
using Android.Views;
using Android.Widget;

namespace PersonaBot;

public sealed partial class WearActivity
{
    private const string VoicePreferences = "wear-reply-voice";
    private const string ReplyVoiceKey = "voice";
    private const string VoiceSample = "Hi, I’m PersonaBot. This is how I’ll sound on your watch.";
    private string? _replyVoice;

    private async Task ShowVoicePickerAsync(CancellationToken token)
    {
        ReplyVoice[] installed;
        try { installed = await _speech.GetVoicesAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception error) when (error is OperationCanceledException or InvalidOperationException or Java.Lang.Exception)
        {
            Say("Couldn’t load the watch’s voices. Try again.");
            return;
        }

        var locale = Resources?.Configuration?.Locales.Get(0)?.ToLanguageTag() ?? "";
        var language = locale.Split('-')[0];
        var choices = new List<(string? Name, string Label)> { (null, "Watch default") };
        foreach (var group in installed.GroupBy(voice => voice.LanguageTag)
                     .OrderBy(group => group.Key == locale ? 0 : group.Key.Split('-')[0] == language ? 1 : 2)
                     .ThenBy(group => group.First().Language, StringComparer.CurrentCulture))
        {
            var variants = group.OrderBy(voice => voice.Online).ThenBy(voice => voice.Name, StringComparer.Ordinal).ToArray();
            for (var index = 0; index < variants.Length; index++)
            {
                var voice = variants[index];
                var label = variants.Length > 1 ? $"{voice.Language} {index + 1}" : voice.Language;
                choices.Add((voice.Name, voice.Online ? $"{label} · Online" : label));
            }
        }

        var selected = Math.Max(0, choices.FindIndex(choice => choice.Name == _replyVoice));
        using var previewLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var playback = Task.CompletedTask;
        var page = new LinearLayout(this) { Orientation = Orientation.Vertical };
        page.SetPadding(Dp(24), Dp(19), Dp(24), Dp(21));
        var heading = new TextView(this) { Text = "Reply voice", TextSize = 14, Gravity = GravityFlags.Center };
        heading.SetTextColor(Ink);
        page.AddView(heading, new LinearLayout.LayoutParams(-1, -2));
        using var labels = new ArrayAdapter<string>(this, global::Android.Resource.Layout.SimpleListItemSingleChoice,
            choices.Select(choice => choice.Label).ToArray());
        var list = new ListView(this) { Adapter = labels, ChoiceMode = ChoiceMode.Single, VerticalScrollBarEnabled = false };
        list.SetItemChecked(selected, true);
        list.SetSelection(Math.Max(0, selected - 1));
        page.AddView(list, new LinearLayout.LayoutParams(-1, 0, 1) { TopMargin = Dp(3) });

        var status = new TextView(this)
        {
            TextSize = 10, Gravity = GravityFlags.Center, AccessibilityLiveRegion = AccessibilityLiveRegion.Polite
        };
        status.SetTextColor(Muted);
        status.SetSingleLine(true);
        page.AddView(status, new LinearLayout.LayoutParams(-1, Dp(15)));
        var actions = new LinearLayout(this);
        actions.SetPadding(Dp(10), 0, Dp(10), 0);
        var back = Control("Back", "Back without changing voice");
        var preview = Control("Preview", "Play voice preview");
        var use = Control("Use", "Use selected voice");
        actions.AddView(back, new LinearLayout.LayoutParams(0, Dp(44), 1) { RightMargin = Dp(3) });
        actions.AddView(preview, new LinearLayout.LayoutParams(0, Dp(44), 1) { RightMargin = Dp(3) });
        actions.AddView(use, new LinearLayout.LayoutParams(0, Dp(44), 1));
        page.AddView(actions, new LinearLayout.LayoutParams(-1, -2));

        list.ItemClick += (_, args) =>
        {
            selected = args.Position;
            if (playback.IsCompleted) status.Text = "";
        };
        back.Click += (_, _) => closed.TrySetResult();
        preview.Click += (_, _) => playback = PlayPreviewAsync(choices[selected].Name);
        use.Click += (_, _) =>
        {
            _replyVoice = choices[selected].Name;
            using var preferences = GetSharedPreferences(VoicePreferences, FileCreationMode.Private)!;
            using var edit = preferences.Edit()!;
            edit.PutString(ReplyVoiceKey, _replyVoice);
            edit.Apply();
            closed.TrySetResult();
        };

        _home.Visibility = ViewStates.Gone;
        _root.AddView(page);
        try { await closed.Task.WaitAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            previewLifetime.Cancel();
            await playback;
            _root.RemoveView(page);
            _home.Visibility = ViewStates.Visible;
        }

        async Task PlayPreviewAsync(string? voice)
        {
            preview.Enabled = false;
            status.Text = "Playing sample…";
            try
            {
                await _speech.SpeakAsync(VoiceSample, previewLifetime.Token, voice, preview: true);
                status.Text = choices[selected].Name == voice ? "Preview played" : "";
            }
            catch (OperationCanceledException) when (previewLifetime.IsCancellationRequested) { }
            catch (Exception error) when (error is OperationCanceledException or InvalidOperationException or Java.Lang.Exception)
            {
                status.Text = "Couldn’t play preview";
            }
            finally { preview.Enabled = true; }
        }
    }
}
