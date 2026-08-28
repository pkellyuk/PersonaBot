using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Android.AccessibilityServices;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Views.Accessibility;
using Automaton.Core.Services;

namespace Automaton.Android.Accessibility;

/// <summary>
/// Reads the screen as a node tree rather than as pixels.
///
/// On a phone there is no need for the desktop's screenshot-and-grid descent: the
/// accessibility tree already names every control, with its text, its id and its exact
/// bounds, and it costs one call instead of a vision round trip. It also works on screens
/// marked FLAG_SECURE, where a screenshot would come back black.
///
/// Android will only run this once the user enables it in Settings > Accessibility; it
/// cannot start itself. <see cref="Instance"/> is null until then, which is what the tools
/// report back to the model.
/// </summary>
[Service(
    Label = "Automaton screen control",
    Permission = "android.permission.BIND_ACCESSIBILITY_SERVICE",
    Exported = true)]
[IntentFilter(new[] { "android.accessibilityservice.AccessibilityService" })]
[MetaData("android.accessibilityservice", Resource = "@xml/accessibility_service_config")]
public sealed class AutomatonAccessibilityService : AccessibilityService
{
    /// <summary>
    /// A dump this long already costs more context than the screen is worth; past this the
    /// model is reading list rows it will never act on.
    /// </summary>
    private const int MaxNodes = 400;

    /// <summary>
    /// How far outside the display a node may sit and still be listed. A row being dragged
    /// into place, or a sheet mid-animation, is a few pixels out and is still the thing the
    /// user is looking at; a carousel item parked 3000px to the left is not.
    /// </summary>
    private const int ViewportSlopPixels = 8;

    /// <summary>
    /// What a walk left out, so the dump can say so rather than ending mid-screen and
    /// looking complete.
    ///
    /// A tree that stops without explanation is worse than a short one: the model cannot
    /// tell "there is nothing else" from "the rest was dropped", so it reads the screen
    /// again, gets the identical dump, and does it forever.
    /// </summary>
    private sealed class DumpTally
    {
        public int OffscreenSkipped { get; set; }

        public bool CapReached { get; set; }
    }

    private static readonly object Gate = new();
    private static AutomatonAccessibilityService? _instance;

    private readonly List<UiNode> _lastSnapshot = new();

    /// <summary>The running service, or null while the user has not enabled it.</summary>
    public static AutomatonAccessibilityService? Instance
    {
        get
        {
            lock (Gate)
            {
                return _instance;
            }
        }
    }

    protected override void OnServiceConnected()
    {
        base.OnServiceConnected();

        lock (Gate)
        {
            _instance = this;
        }

        AutomatonDebug.Log("[ANDROIDUI] AutomatonAccessibilityService.OnServiceConnected: screen control is available");
    }

    public override void OnDestroy()
    {
        lock (Gate)
        {
            if (ReferenceEquals(_instance, this))
            {
                _instance = null;
            }
        }

        AutomatonDebug.Log("[ANDROIDUI] AutomatonAccessibilityService.OnDestroy: screen control withdrawn");
        base.OnDestroy();
    }

    /// <summary>
    /// Required by the platform. Nothing is done per event: the tree is read on demand when
    /// a tool asks, so an idle phone does no work.
    /// </summary>
    public override void OnAccessibilityEvent(AccessibilityEvent? e)
    {
    }

    public override void OnInterrupt()
    {
        AutomatonDebug.LogWarning("[ANDROIDUI] AutomatonAccessibilityService.OnInterrupt");
    }

    /// <summary>
    /// The current screen as indented text, one line per node, in the shape uiautomator
    /// dumps. Each line starts with the index a later action refers to, so the model names a
    /// node rather than a coordinate - the same rule the desktop grid follows.
    /// </summary>
    public string DumpTree(bool includeAll)
    {
        AutomatonDebug.Log($"[ANDROIDUI] Enter {nameof(DumpTree)} - includeAll={includeAll}");

        var root = RootInActiveWindow;
        if (root == null)
        {
            AutomatonDebug.LogWarning($"[ANDROIDUI] Exit {nameof(DumpTree)} - no active window");
            return "No active window. The screen may be off, or showing a system surface this service cannot read.";
        }

        var viewport = includeAll ? null : ResolveViewport(root);
        AutomatonDebug.Log($"[ANDROIDUI] {nameof(DumpTree)} - viewport={(viewport == null ? "none (unfiltered)" : viewport.ToShortString())}");

        var builder = new StringBuilder();
        var collected = new List<(UiNode Descriptor, AccessibilityNodeInfo Node)>();
        var tally = new DumpTally();
        Walk(root, depth: 0, includeAll, viewport, collected, tally, builder);

        lock (Gate)
        {
            _lastSnapshot.Clear();
            foreach (var item in collected)
            {
                _lastSnapshot.Add(item.Descriptor);
            }
        }

        AppendOmissions(builder, tally);

        var text = builder.ToString();
        AutomatonDebug.Log($"[ANDROIDUI] Exit {nameof(DumpTree)} - nodes={collected.Count}, offscreenSkipped={tally.OffscreenSkipped}, capReached={tally.CapReached}, chars={text.Length}");
        return text.Length == 0 ? "The active window exposed no readable nodes." : text;
    }

    /// <summary>
    /// The rectangle a node must touch to count as on screen, or null if it cannot be
    /// established and everything should therefore be listed.
    ///
    /// Never guesses a size. A wrong viewport would silently hide the whole screen, which
    /// fails far worse than the over-long dump this exists to prevent.
    /// </summary>
    private Rect? ResolveViewport(AccessibilityNodeInfo root)
    {
        if (root == null)
        {
            throw new ArgumentNullException(nameof(root));
        }

        var metrics = Resources?.DisplayMetrics;
        if (metrics != null && metrics.WidthPixels > 0 && metrics.HeightPixels > 0)
        {
            return new Rect(
                -ViewportSlopPixels,
                -ViewportSlopPixels,
                metrics.WidthPixels + ViewportSlopPixels,
                metrics.HeightPixels + ViewportSlopPixels);
        }

        // No metrics: fall back to the window's own bounds, which are at least real.
        var rootBounds = new Rect();
        root.GetBoundsInScreen(rootBounds);
        if (rootBounds.Width() > 0 && rootBounds.Height() > 0)
        {
            AutomatonDebug.LogWarning($"[ANDROIDUI] {nameof(ResolveViewport)} - no display metrics, falling back to root bounds {rootBounds.ToShortString()}");
            return new Rect(
                rootBounds.Left - ViewportSlopPixels,
                rootBounds.Top - ViewportSlopPixels,
                rootBounds.Right + ViewportSlopPixels,
                rootBounds.Bottom + ViewportSlopPixels);
        }

        AutomatonDebug.LogWarning($"[ANDROIDUI] {nameof(ResolveViewport)} - no display metrics and no root bounds, listing every node unfiltered");
        return null;
    }

    /// <summary>
    /// Whether this node occupies real space inside the viewport.
    ///
    /// Two separate faults are caught. Android clips the bottom of a node's bounds to the
    /// display while leaving the top alone, so a node scrolled far below the fold comes back
    /// inverted - top 2508, bottom 2496 - and its centre point, which is what a tap would
    /// use, lands somewhere meaningless. Everything else here is simply off screen: the
    /// unscrolled remainder of a carousel, which on a retail page runs to tens of thousands
    /// of pixels either side and dwarfs the part the user can actually see.
    /// </summary>
    private static bool IsOnScreen(AccessibilityNodeInfo node, Rect bounds, Rect? viewport)
    {
        if (node == null)
        {
            throw new ArgumentNullException(nameof(node));
        }

        if (bounds == null)
        {
            throw new ArgumentNullException(nameof(bounds));
        }

        if (bounds.Right <= bounds.Left || bounds.Bottom <= bounds.Top)
        {
            return false;
        }

        if (!node.VisibleToUser)
        {
            return false;
        }

        return viewport == null || Rect.Intersects(viewport, bounds);
    }

    /// <summary>
    /// Says what the dump left out. Without this the model cannot distinguish a short screen
    /// from a truncated one, and re-reading is its only move.
    /// </summary>
    private static void AppendOmissions(StringBuilder builder, DumpTally tally)
    {
        if (builder == null)
        {
            throw new ArgumentNullException(nameof(builder));
        }

        if (tally == null)
        {
            throw new ArgumentNullException(nameof(tally));
        }

        if (tally.OffscreenSkipped > 0)
        {
            builder.AppendLine(
                $"... {tally.OffscreenSkipped} more node(s) exist but are off screen and are not listed. " +
                "Reading the screen again will return exactly this. To reach them, scroll the " +
                "container they are in and then read again, or pass includeAll to list them anyway.");
        }

        if (tally.CapReached)
        {
            builder.AppendLine(
                $"... the tree was cut at {MaxNodes} nodes, so this is the top of the screen and not all of it. " +
                "Reading again will return exactly this. Act on what is here, or scroll and read again.");
        }
    }

    /// <summary>
    /// The live node behind an index from the last dump.
    ///
    /// The tree is walked again rather than a handle being kept from the dump: between
    /// reading and acting the app may have redrawn, and acting on a stale handle is how an
    /// automation taps the row that used to be there.
    ///
    /// The match is by identity, not by position. An index is only a name the model was
    /// given for a control; on a page that re-lays itself out - an auto-advancing carousel,
    /// a banner rotating on a timer, a list finishing its load - the control is still there
    /// but has moved a place or two. Refusing on the position mismatch and telling the model
    /// to read again produces a livelock: it re-reads, the carousel turns again before the
    /// tap lands, and the same refusal comes back forever. Matching on what the node *is*
    /// makes an animating page a non-event, and still refuses when the control has genuinely
    /// gone.
    /// </summary>
    private (AccessibilityNodeInfo? Node, string? Refusal) ResolveLive(int index)
    {
        UiNode? expected;
        lock (Gate)
        {
            expected = _lastSnapshot.Find(node => node.Index == index);
        }

        if (expected == null)
        {
            return (null, $"No node #{index} in the last screen reading. Call ui_tree first.");
        }

        var root = RootInActiveWindow;
        if (root == null)
        {
            return (null, "No active window. The screen may be off.");
        }

        // The same filtering as the dump, so that a node listed to the model is a node that
        // can be found again here.
        var collected = new List<(UiNode Descriptor, AccessibilityNodeInfo Node)>();
        Walk(root, depth: 0, includeAll: false, ResolveViewport(root), collected, new DumpTally(), builder: null);

        // The named position first: it is right in the ordinary case, and preferring it
        // keeps the behaviour identical on a still screen.
        if (index < collected.Count && collected[index].Descriptor.LooksLike(expected))
        {
            return (collected[index].Node, null);
        }

        var moved = collected.FindIndex(item => item.Descriptor.LooksLike(expected));
        if (moved >= 0)
        {
            AutomatonDebug.LogWarning($"[ANDROIDUI] {nameof(ResolveLive)} - #{index} {expected.Describe()} moved to #{moved}, acting on it there");
            return (collected[moved].Node, null);
        }

        // Genuinely gone. Say so, rather than asking for a re-read that will race the same
        // way: what the model needs to know is that this control is no longer on screen.
        AutomatonDebug.LogWarning($"[ANDROIDUI] {nameof(ResolveLive)} - #{index} {expected.Describe()} is no longer on screen, nodes={collected.Count}");
        return (null,
            $"#{index} was {expected.Describe()} and is no longer on screen - the screen has " +
            $"changed and now has {collected.Count} node(s). Read the tree and pick from what is " +
            "there now; if the screen keeps changing on its own it is animating, so act on " +
            "something stable such as the toolbar or the address bar.");
    }

    /// <summary>
    /// Taps a node. A node that is not itself clickable is acted on through its nearest
    /// clickable ancestor, because apps routinely put the text in a child of the button; only
    /// when nothing in that chain is clickable does this fall back to a gesture at the
    /// node's centre.
    /// </summary>
    public UiActionOutcome Tap(int index, bool longPress)
    {
        AutomatonDebug.Log($"[ANDROIDUI] Enter {nameof(Tap)} - index={index}, longPress={longPress}");

        var (node, refusal) = ResolveLive(index);
        if (node == null)
        {
            return UiActionOutcome.Failed(refusal ?? "Could not resolve that node.");
        }

        var action = longPress
            ? global::Android.Views.Accessibility.Action.LongClick
            : global::Android.Views.Accessibility.Action.Click;

        var before = CaptureScreenSignature();
        var verb = longPress ? "Long-pressed" : "Tapped";

        var target = FindActionable(node, longPress);
        if (target != null && target.PerformAction(action))
        {
            var changed = ScreenChangedAfter(before);
            AutomatonDebug.Log($"[ANDROIDUI] Exit {nameof(Tap)} - performed via node action, screenChanged={changed}");
            return UiActionOutcome.Ok($"{verb} #{index}.{DescribeNoChange(changed, index)}");
        }

        var bounds = new Rect();
        node.GetBoundsInScreen(bounds);
        if (bounds.Width() <= 0 || bounds.Height() <= 0)
        {
            return UiActionOutcome.Failed($"#{index} has no on-screen area to tap.");
        }

        var duration = longPress ? 600 : 60;
        if (!DispatchTap(bounds.CenterX(), bounds.CenterY(), duration))
        {
            return UiActionOutcome.Failed($"The gesture for #{index} was refused by the system.");
        }

        var changedByGesture = ScreenChangedAfter(before);
        AutomatonDebug.Log($"[ANDROIDUI] Exit {nameof(Tap)} - performed via gesture, screenChanged={changedByGesture}");
        return UiActionOutcome.Ok($"{verb} #{index} by gesture.{DescribeNoChange(changedByGesture, index)}");
    }

    /// <summary>
    /// The sentence appended to an action that the system accepted but that moved nothing.
    /// Phrased as an instruction because the model's next move is the whole point: without
    /// it, "Tapped #4." reads as progress and the same tap gets repeated.
    /// </summary>
    private static string DescribeNoChange(bool changed, int index)
    {
        if (changed)
        {
            return string.Empty;
        }

        return $" The screen did not change, so #{index} does nothing - it may already be " +
               "selected, or be decoration rather than a control. Do not tap it again. Read " +
               "the tree and choose a different node, scroll, or press back.";
    }

    /// <summary>
    /// What is on screen right now, as the text a dump would produce, or null if it cannot
    /// be read. Used only to compare before and after an action.
    /// </summary>
    private string? CaptureScreenSignature()
    {
        var root = RootInActiveWindow;
        if (root == null)
        {
            return null;
        }

        var builder = new StringBuilder();
        var collected = new List<(UiNode Descriptor, AccessibilityNodeInfo Node)>();
        Walk(root, depth: 0, includeAll: false, ResolveViewport(root), collected, new DumpTally(), builder);
        return builder.ToString();
    }

    /// <summary>
    /// Whether the screen actually moved after an action, waiting a little for it to settle.
    ///
    /// PerformAction returning true means only that the node accepted the action, not that
    /// anything happened: an already-selected tab, a decorative container, a control disabled
    /// without being marked disabled, all accept a click and do nothing. Reporting those as
    /// plain success is how the model ends up alternating between two dead nodes forever -
    /// it is told the tap worked, sees an identical screen, and concludes it must try the
    /// neighbour. Returns true when the outcome is unknown, because a false "that did
    /// nothing" is worse than no claim at all.
    /// </summary>
    private bool ScreenChangedAfter(string? before)
    {
        if (before == null)
        {
            return true;
        }

        // Polled rather than one fixed wait: most taps settle in well under a second, and
        // this returns the moment it sees a difference.
        const int Attempts = 8;
        const int DelayMilliseconds = 150;

        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            Thread.Sleep(DelayMilliseconds);

            var after = CaptureScreenSignature();
            if (after == null)
            {
                return true;
            }

            if (!string.Equals(after, before, StringComparison.Ordinal))
            {
                AutomatonDebug.Log($"[ANDROIDUI] {nameof(ScreenChangedAfter)} - changed after {(attempt + 1) * DelayMilliseconds}ms");
                return true;
            }
        }

        AutomatonDebug.LogWarning($"[ANDROIDUI] {nameof(ScreenChangedAfter)} - screen unchanged after {Attempts * DelayMilliseconds}ms");
        return false;
    }

    /// <summary>
    /// Replaces the text of an editable node. Focus is taken first, because a field that has
    /// never been focused often ignores the set outright.
    /// </summary>
    public UiActionOutcome TypeInto(int index, string text)
    {
        AutomatonDebug.Log($"[ANDROIDUI] Enter {nameof(TypeInto)} - index={index}, chars={text?.Length ?? 0}");

        if (text == null)
        {
            return UiActionOutcome.Failed("No text was given.");
        }

        var (node, refusal) = ResolveLive(index);
        if (node == null)
        {
            return UiActionOutcome.Failed(refusal ?? "Could not resolve that node.");
        }

        if (!node.Editable)
        {
            return UiActionOutcome.Failed($"#{index} is not a text field. Tap the field first, then read the tree again.");
        }

        node.PerformAction(global::Android.Views.Accessibility.Action.Focus);

        var arguments = new Bundle();
        arguments.PutCharSequence(
            AccessibilityNodeInfo.ActionArgumentSetTextCharsequence,
            new Java.Lang.String(text));

        if (node.PerformAction(global::Android.Views.Accessibility.Action.SetText, arguments))
        {
            AutomatonDebug.Log($"[ANDROIDUI] Exit {nameof(TypeInto)} - set text directly");
            return UiActionOutcome.Ok($"Typed {text.Length} character(s) into #{index}.");
        }

        // Some fields refuse SetText but accept a paste, so the clipboard is the fallback
        // rather than the first move: it clobbers whatever the user had copied.
        var clipboard = (ClipboardManager?)GetSystemService(ClipboardService);
        if (clipboard == null)
        {
            return UiActionOutcome.Failed($"#{index} refused the text and the clipboard is unavailable.");
        }

        clipboard.PrimaryClip = ClipData.NewPlainText("automaton", text);
        if (node.PerformAction(global::Android.Views.Accessibility.Action.Paste))
        {
            AutomatonDebug.LogWarning($"[ANDROIDUI] Exit {nameof(TypeInto)} - fell back to clipboard paste, clipboard overwritten");
            return UiActionOutcome.Ok($"Typed into #{index} by paste. The clipboard now holds that text.");
        }

        return UiActionOutcome.Failed($"#{index} refused both set-text and paste.");
    }

    /// <summary>
    /// Scrolls a list. As with tapping, the nearest scrollable ancestor is used, because the
    /// row the model names is rarely the scrollable itself.
    /// </summary>
    public UiActionOutcome Scroll(int index, bool forward)
    {
        AutomatonDebug.Log($"[ANDROIDUI] Enter {nameof(Scroll)} - index={index}, forward={forward}");

        var (node, refusal) = ResolveLive(index);
        if (node == null)
        {
            return UiActionOutcome.Failed(refusal ?? "Could not resolve that node.");
        }

        var scrollable = node;
        while (scrollable != null && !scrollable.Scrollable)
        {
            scrollable = scrollable.Parent;
        }

        if (scrollable == null)
        {
            return UiActionOutcome.Failed($"Neither #{index} nor anything containing it can scroll.");
        }

        var action = forward
            ? global::Android.Views.Accessibility.Action.ScrollForward
            : global::Android.Views.Accessibility.Action.ScrollBackward;

        var before = CaptureScreenSignature();
        if (!scrollable.PerformAction(action))
        {
            return UiActionOutcome.Failed(forward
                ? "Already at the end of the list."
                : "Already at the start of the list.");
        }

        // A scroll that reports success and moves nothing is the same trap as a dead tap,
        // and on a page of nested carousels it is common: the container accepts the action
        // and the row it holds is already at its stop.
        var changed = ScreenChangedAfter(before);
        AutomatonDebug.Log($"[ANDROIDUI] Exit {nameof(Scroll)} - scrolled, screenChanged={changed}");

        var scrolled = forward ? "Scrolled forward." : "Scrolled back.";
        if (changed)
        {
            return UiActionOutcome.Ok(scrolled);
        }

        return UiActionOutcome.Ok(
            $"{scrolled} The screen did not change, so this container is already at its " +
            "end - scrolling it again will do nothing. Scroll a different container, or act " +
            "on what is already listed.");
    }

    /// <summary>
    /// The system buttons, which belong to no node: back, home, recent apps, notifications,
    /// quick settings.
    /// </summary>
    public UiActionOutcome Global(string? action)
    {
        AutomatonDebug.Log($"[ANDROIDUI] Enter {nameof(Global)} - action={action}");

        var globalAction = (action ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "back" => GlobalAction.Back,
            "home" => GlobalAction.Home,
            "recents" => GlobalAction.Recents,
            "notifications" => GlobalAction.Notifications,
            "quicksettings" => GlobalAction.QuickSettings,
            _ => (GlobalAction?)null
        };

        if (globalAction == null)
        {
            return UiActionOutcome.Failed(
                $"Unknown action '{action}'. Use back, home, recents, notifications or quicksettings.");
        }

        if (!PerformGlobalAction(globalAction.Value))
        {
            return UiActionOutcome.Failed($"The system refused '{action}'.");
        }

        AutomatonDebug.Log($"[ANDROIDUI] Exit {nameof(Global)} - performed {globalAction}");
        return UiActionOutcome.Ok($"Pressed {action}.");
    }

    /// <summary>
    /// The node itself if it takes the action, otherwise the nearest ancestor that does.
    /// </summary>
    private static AccessibilityNodeInfo? FindActionable(AccessibilityNodeInfo node, bool longPress)
    {
        var candidate = node;
        while (candidate != null)
        {
            if (longPress ? candidate.LongClickable : candidate.Clickable)
            {
                return candidate;
            }

            candidate = candidate.Parent;
        }

        return null;
    }

    private bool DispatchTap(int x, int y, int durationMs)
    {
        var path = new Path();
        path.MoveTo(x, y);

        var stroke = new GestureDescription.StrokeDescription(path, 0, durationMs);
        var gesture = new GestureDescription.Builder().AddStroke(stroke).Build();

        return DispatchGesture(gesture, null, null);
    }

    private void Walk(
        AccessibilityNodeInfo? node,
        int depth,
        bool includeAll,
        Rect? viewport,
        List<(UiNode Descriptor, AccessibilityNodeInfo Node)> collected,
        DumpTally tally,
        StringBuilder? builder)
    {
        if (collected == null)
        {
            throw new ArgumentNullException(nameof(collected));
        }

        if (tally == null)
        {
            throw new ArgumentNullException(nameof(tally));
        }

        if (node == null)
        {
            return;
        }

        if (collected.Count >= MaxNodes)
        {
            tally.CapReached = true;
            return;
        }

        var text = node.Text ?? string.Empty;
        var description = node.ContentDescription ?? string.Empty;
        var resourceId = node.ViewIdResourceName ?? string.Empty;
        var className = node.ClassName ?? string.Empty;
        var childCount = node.ChildCount;

        // Layout wrappers with nothing to say and nothing to do are skipped: they triple the
        // length of the dump and the model can act on none of them. Their children are still
        // walked, so nothing reachable is lost.
        var isInteresting = includeAll
            || node.Clickable
            || node.LongClickable
            || node.Scrollable
            || node.Checkable
            || node.Editable
            || !string.IsNullOrWhiteSpace(text)
            || !string.IsNullOrWhiteSpace(description);

        // Off-screen nodes are counted and dropped rather than listed. A scrolling page holds
        // far more nodes than it shows - the unscrolled remainder of every carousel, every
        // product past the second - and listing them buries the handful the model can act on,
        // while their bounds are clipped to nonsense that a tap cannot use anyway. The
        // children are still walked: a container can sit outside the viewport while the row
        // it holds has been scrolled into it.
        var listed = false;
        if (isInteresting)
        {
            var bounds = new Rect();
            node.GetBoundsInScreen(bounds);

            if (!IsOnScreen(node, bounds, viewport))
            {
                tally.OffscreenSkipped++;
            }
            else
            {
                var entry = new UiNode(
                    collected.Count,
                    className,
                    text,
                    description,
                    resourceId,
                    bounds.Left,
                    bounds.Top,
                    bounds.Right,
                    bounds.Bottom,
                    node.Clickable,
                    node.Scrollable,
                    node.Editable,
                    node.Enabled);

                collected.Add((entry, node));
                listed = true;

                if (builder != null)
                {
                    builder.Append(' ', depth * 2);
                    builder.AppendLine(entry.ToLine());
                }
            }
        }

        for (var i = 0; i < childCount; i++)
        {
            Walk(node.GetChild(i), listed ? depth + 1 : depth, includeAll, viewport, collected, tally, builder);
        }
    }
}

/// <summary>
/// One node of a dump: what it says, where it is, and what can be done to it.
/// </summary>
/// <param name="Index">The handle the model uses to act on this node.</param>
public sealed record UiNode(
    int Index,
    string ClassName,
    string Text,
    string Description,
    string ResourceId,
    int Left,
    int Top,
    int Right,
    int Bottom,
    bool Clickable,
    bool Scrollable,
    bool Editable,
    bool Enabled)
{
    public int CenterX => Left + ((Right - Left) / 2);

    public int CenterY => Top + ((Bottom - Top) / 2);

    /// <summary>
    /// The short class name only - "android.widget.Button" says nothing "Button" does not,
    /// and the package prefix repeated four hundred times is pure cost.
    /// </summary>
    public string ShortClassName
    {
        get
        {
            var lastDot = ClassName.LastIndexOf('.');
            return lastDot >= 0 && lastDot < ClassName.Length - 1
                ? ClassName[(lastDot + 1)..]
                : ClassName;
        }
    }

    /// <summary>
    /// Whether this is recognisably the same control as one read earlier. Bounds are
    /// deliberately excluded: a list that scrolled by a pixel is still the same row, while a
    /// different id or a different label is a different control.
    /// </summary>
    public bool LooksLike(UiNode other)
    {
        if (other == null)
        {
            return false;
        }

        return string.Equals(ResourceId, other.ResourceId, StringComparison.Ordinal)
            && string.Equals(Text, other.Text, StringComparison.Ordinal)
            && string.Equals(Description, other.Description, StringComparison.Ordinal)
            && string.Equals(ClassName, other.ClassName, StringComparison.Ordinal);
    }

    /// <summary>A short name for this node, for telling the model what changed under it.</summary>
    public string Describe()
    {
        if (!string.IsNullOrWhiteSpace(Text))
        {
            return $"\"{Text}\"";
        }

        if (!string.IsNullOrWhiteSpace(Description))
        {
            return $"\"{Description}\"";
        }

        return !string.IsNullOrWhiteSpace(ResourceId) ? ResourceId : ShortClassName;
    }

    public string ToLine()
    {
        var builder = new StringBuilder();
        builder.Append('#').Append(Index).Append(' ').Append(ShortClassName);

        if (!string.IsNullOrWhiteSpace(Text))
        {
            builder.Append(" \"").Append(Text).Append('"');
        }

        if (!string.IsNullOrWhiteSpace(Description) && Description != Text)
        {
            builder.Append(" desc=\"").Append(Description).Append('"');
        }

        if (!string.IsNullOrWhiteSpace(ResourceId))
        {
            var shortId = ResourceId.Contains(":id/", StringComparison.Ordinal)
                ? ResourceId[(ResourceId.IndexOf(":id/", StringComparison.Ordinal) + 4)..]
                : ResourceId;
            builder.Append(" id=").Append(shortId);
        }

        if (Clickable)
        {
            builder.Append(" [tap]");
        }

        if (Scrollable)
        {
            builder.Append(" [scroll]");
        }

        if (Editable)
        {
            builder.Append(" [type]");
        }

        if (!Enabled)
        {
            builder.Append(" [disabled]");
        }

        builder.Append(" @").Append(Left).Append(',').Append(Top)
               .Append('-').Append(Right).Append(',').Append(Bottom);

        return builder.ToString();
    }
}

/// <summary>
/// What happened when an action was attempted. A refusal carries the reason, because the
/// model's next move depends on whether the screen moved, the node was wrong, or the system
/// said no.
/// </summary>
public sealed record UiActionOutcome(bool Success, string Message)
{
    public static UiActionOutcome Ok(string message) => new(true, message);

    public static UiActionOutcome Failed(string message) => new(false, message);
}
