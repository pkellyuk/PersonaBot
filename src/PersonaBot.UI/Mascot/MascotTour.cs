using System.Diagnostics;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace PersonaBot.Mascot;

/// <summary>
/// The mascot's first show: it flies in, says hello, shows off a few of the window's buttons (the ones with tips, so it
/// can say what they do), dances on top of one, falls off it, and flies away. The start of the guided tutorial.
/// </summary>
public static class MascotTour
{
    private static MascotActor? _guide;
    private static int _run;

    private static string Goodbye => Loc.Text("Press F1 whenever you want me. You can pick me up and throw me, too.");

    /// <summary>
    /// Runs the tour on <paramref name="layer"/> over the controls under <paramref name="root"/>, guided by
    /// <paramref name="guidePersona"/>'s bot (the Accountant without one); at the end the rest of
    /// <paramref name="team"/> flies in to say hello. Starting it again while it runs starts over with the same guide;
    /// the earlier run stops at its next step.
    /// </summary>
    public static async Task RunAsync(MascotLayer layer, Visual root, Persona? guidePersona = null, IReadOnlyList<Persona>? team = null)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(root);
        var run = ++_run;
        Trace.WriteLine($"MascotTour.RunAsync enter: run {run}, layer {layer.Bounds.Size}");
        var width = (float)layer.Bounds.Width;
        var height = (float)layer.Bounds.Height;
        if (layer.Broken)
        {
            Trace.WriteLine("MascotTour.RunAsync exit: the bots were taken away after errors this run");
            return;
        }
        if (width < 200 || height < 200)
        {
            Trace.WriteLine("MascotTour.RunAsync exit: the window is too small for a tour");
            return;
        }
        var guide = _guide is { } g && layer.Actors.Contains(g)
            ? g
            : layer.Add(guidePersona?.Name ?? "Accountant", ModelFor(guidePersona), new Vector2(width + 120, height * 0.45f));
        _guide = guide;
        guide.Clear();
        var targets = Targets(layer, root).Take(4).ToList();
        Trace.WriteLine($"MascotTour.RunAsync: {targets.Count} button(s) to show");
        // Each step waits for the one before; a newer run makes the rest of this one stop.
        async Task<bool> Do(Task step)
        {
            await step;
            return run == _run;
        }
        try
        {
            if (!await Do(guide.FlyTo(new Vector2(width * 0.62f, height * 0.42f)))) return;
            var hello = guidePersona == null ? Loc.Text("Hi! I'm your PersonaBot.") : Loc.Format("Hi! I'm {0}.", guidePersona.Name);
            if (!await Do(guide.Say(Loc.Format("{0} I've had an upgrade: I'm 3D now, and I've got a jetpack.", hello)))) return;
            foreach (var (_, tip, bounds) in targets)
            {
                var centre = new Vector2((float)bounds.Center.X, (float)bounds.Center.Y);
                Trace.WriteLine($"MascotTour.RunAsync: showing \"{tip}\" at {centre}");
                if (!await Do(guide.PointAt(centre, 2.4f, tip))) return;
            }
            // A little show on a button low enough to stand on: a tap, a dance, a stroll off its end, and a fall.
            if (targets.Select(t => t.Bounds).FirstOrDefault(b => b.Top - guide.Height > 0 && b.Width >= guide.Scale) is { Width: > 0 } stage)
            {
                var feet = new Vector2((float)stage.Center.X, (float)stage.Top);
                if (!await Do(guide.Tap(new Vector2((float)stage.Center.X, (float)stage.Center.Y)))) return;
                if (!await Do(guide.DanceOn(feet, 3.5f))) return;
                if (!await Do(guide.FallOff(feet, (float)stage.Right))) return;
                if (!await Do(guide.Say(Loc.Text("I meant to do that."), 2))) return;
            }
            if (!await Do(MeetTheTeamAsync(layer, guide, guidePersona, team ?? [], () => run == _run))) return;
            if (!await Do(guide.Say(Goodbye))) return;
            if (!await Do(guide.Celebrate())) return;
            if (!await Do(guide.FlyTo(new Vector2(width + 150, height * 0.3f)))) return;
            layer.Remove(guide);
            _guide = null;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"MascotTour.RunAsync: failed: {ex}");
        }
        finally
        {
            Trace.WriteLine($"MascotTour.RunAsync exit: run {run}{(run == _run ? "" : " (superseded)")}");
        }
    }

    /// <summary>The bot for a persona: its outfit, and its own colour if it's a made-up one.</summary>
    public static MascotModel ModelFor(Persona? persona) =>
        new(MascotModel.OutfitFor(persona?.Avatar ?? "accountant"), MascotModel.ParseColour(persona?.Colour));

    /// <summary>
    /// The finale: the other personas' bots fly in from the edges into a row beside the guide, everyone does a loop,
    /// the guide introduces them, and they all fly off.
    /// </summary>
    private static async Task MeetTheTeamAsync(MascotLayer layer, MascotActor guide, Persona? guidePersona, IReadOnlyList<Persona> team, Func<bool> current)
    {
        var others = team.Where(p => p.Id != guidePersona?.Id).Take(5).ToList();
        Trace.WriteLine($"MascotTour.MeetTheTeamAsync enter: {others.Count} other bot(s)");
        if (others.Count == 0) return;
        var width = (float)layer.Bounds.Width;
        var height = (float)layer.Bounds.Height;
        var row = height * 0.5f;
        var gap = Math.Min(guide.Height * 1.05f, width * 0.8f / (others.Count + 1));
        var left = width / 2 - gap * others.Count / 2;
        await guide.FlyTo(new Vector2(left, row));
        if (!current()) return;
        // In from the edges, one after another.
        var bots = new List<MascotActor>();
        var arrivals = new List<Task>();
        for (var i = 0; i < others.Count; i++)
        {
            var from = (i % 3) switch
            {
                0 => new Vector2(width + 120, row - 120),
                1 => new Vector2(width * (0.3f + 0.15f * i), -150),
                _ => new Vector2(-120, row + 80)
            };
            var bot = layer.Add(others[i].Name, ModelFor(others[i]), from);
            bots.Add(bot);
            var spot = new Vector2(left + gap * (i + 1), row);
            arrivals.Add(bot.Hover(0.25f * i).ContinueWith(_ => bot.FlyTo(spot), TaskScheduler.FromCurrentSynchronizationContext()).Unwrap());
        }
        await Task.WhenAll(arrivals);
        if (!current()) { foreach (var bot in bots) layer.Remove(bot); return; }
        await guide.Say(Loc.Format("Meet the team: {0}. One bot for each job.", string.Join(", ", others.Select(p => p.Name))));
        // A loop each, the guide too, slightly out of step.
        var loops = new List<Task> { guide.Celebrate() };
        foreach (var (bot, i) in bots.Select((b, n) => (b, n))) loops.Add(bot.Hover(0.12f * (i + 1)).ContinueWith(_ => bot.Celebrate(), TaskScheduler.FromCurrentSynchronizationContext()).Unwrap());
        await Task.WhenAll(loops);
        // Off they go, every which way.
        var leaving = bots.Select((bot, i) => bot.FlyTo(new Vector2(i % 2 == 0 ? width + 160 : -160, row - 200 + i * 60))).ToList();
        await Task.WhenAll(leaving);
        foreach (var bot in bots) layer.Remove(bot);
        Trace.WriteLine("MascotTour.MeetTheTeamAsync exit");
    }

    /// <summary>
    /// Buttons worth showing: visible, enabled, with a tip saying what they do, wholly inside the layer, left to right
    /// and top to bottom.
    /// </summary>
    private static IEnumerable<(Control Control, string Tip, Rect Bounds)> Targets(MascotLayer layer, Visual root)
    {
        var found = new List<(Control, string, Rect)>();
        var area = new Rect(layer.Bounds.Size);
        foreach (var visual in root.GetVisualDescendants())
        {
            if (visual is not Button button || !button.IsEffectivelyVisible || !button.IsEffectivelyEnabled) continue;
            if (ToolTip.GetTip(button) is not string { Length: > 0 } tip) continue;
            if (layer.BoundsOf(button) is not { } bounds || bounds.Width < 12 || !area.Contains(bounds)) continue;
            found.Add((button, tip, bounds));
        }
        Trace.WriteLine($"MascotTour.Targets: {found.Count} button(s) with tips");
        // Spread them out: the first from each part of the window, by distance from what's already chosen.
        var chosen = new List<(Control, string, Rect)>();
        while (found.Count > 0 && chosen.Count < 6)
        {
            var next = chosen.Count == 0
                ? found.OrderBy(f => f.Item3.Top).ThenBy(f => f.Item3.Left).First()
                : found.OrderByDescending(f => chosen.Min(c => Distance(c.Item3, f.Item3))).First();
            chosen.Add(next);
            found.Remove(next);
        }
        return chosen;
    }

    private static double Distance(Rect a, Rect b) => Point.Distance(a.Center, b.Center);
}
