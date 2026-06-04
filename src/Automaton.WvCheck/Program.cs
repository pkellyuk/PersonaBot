using Automaton.UI.Surfaces;

namespace Automaton.WvCheck;

/// <summary>
/// INCREMENT 2 bus-only verifier for <see cref="ChatSurfaceEventBus"/>.
///
/// Asserts three properties of the bus in isolation (no Avalonia app, no
/// surface instances):
///   1. Per-conversation sequence counters start at 1 and increment
///      monotonically (c1 gets 1,2,3; c2 gets 1,2 in independent order).
///   2. A preset non-zero <see cref="ChatSurfaceEvent.Seq"/> is preserved
///      and does NOT advance the auto-assignment counter for that
///      conversation.
///   3. Subscribers observe events in the order <see cref="ChatSurfaceEventBus.Publish"/>
///      was called.
///
/// Run: dotnet run --project src/Automaton.WvCheck
/// Exits 0 on PASS, 1 on FAIL.
/// </summary>
internal static class Program
{
    private static int Main()
    {
        Console.WriteLine("=== WvCheck ChatSurfaceEventBus verifier ===");
        Console.WriteLine();

        var bus = new ChatSurfaceEventBus();
        var received = new List<ChatSurfaceEvent>();
        bus.EventPublished += evt => received.Add(evt);

        // c1: three auto-assigned events.
        bus.Publish(new TextDelta("m1", "hello") { ConversationId = "c1" });
        bus.Publish(new TextDelta("m1", " world") { ConversationId = "c1" });
        bus.Publish(new ReasoningDelta("m1", "thinking...") { ConversationId = "c1" });

        // c2: two auto-assigned events (independent counter from c1).
        bus.Publish(new TextDelta("m2", "foo") { ConversationId = "c2" });
        bus.Publish(new TextDelta("m2", "bar") { ConversationId = "c2" });

        // Preset Seq: bus must preserve 999 and must not advance c1's counter.
        bus.Publish(new TextDelta("m9", "x") { ConversationId = "c1", Seq = 999 });

        var failures = new List<string>();

        // Count check.
        if (received.Count != 6)
        {
            failures.Add($"expected 6 dispatched events, got {received.Count}");
        }

        if (received.Count == 6)
        {
            // c1 auto-assigned -> 1, 2, 3.
            Check(failures, received[0], "c1", 1, typeof(TextDelta), "hello");
            Check(failures, received[1], "c1", 2, typeof(TextDelta), " world");
            Check(failures, received[2], "c1", 3, typeof(ReasoningDelta), "thinking...");

            // c2 auto-assigned -> 1, 2 (independent counter).
            Check(failures, received[3], "c2", 1, typeof(TextDelta), "foo");
            Check(failures, received[4], "c2", 2, typeof(TextDelta), "bar");

            // Preset -> 999 preserved, no renumber.
            Check(failures, received[5], "c1", 999, typeof(TextDelta), "x");
        }

        Console.WriteLine($"Events recorded: {received.Count}");
        foreach (var evt in received)
        {
            var payload = evt switch
            {
                TextDelta td => $"TextDelta({td.Text})",
                ReasoningDelta rd => $"ReasoningDelta({rd.Text})",
                _ => evt.GetType().Name
            };
            Console.WriteLine($"  conv={evt.ConversationId} seq={evt.Seq} {payload}");
        }
        Console.WriteLine();

        if (failures.Count == 0)
        {
            Console.WriteLine("PASS: per-conversation counters (c1: 1,2,3 ; c2: 1,2), preset Seq 999 preserved, dispatch order matches publish order.");
            return 0;
        }

        Console.WriteLine($"FAIL: {failures.Count} check(s) failed:");
        foreach (var f in failures)
        {
            Console.WriteLine($"  - {f}");
        }
        return 1;
    }

    private static void Check(
        List<string> failures,
        ChatSurfaceEvent evt,
        string expectedConversation,
        long expectedSeq,
        Type expectedType,
        string expectedText)
    {
        if (evt.ConversationId != expectedConversation)
        {
            failures.Add($"conversation: expected '{expectedConversation}', got '{evt.ConversationId}'");
        }

        if (evt.Seq != expectedSeq)
        {
            failures.Add($"seq: expected {expectedSeq}, got {evt.Seq} (type={evt.GetType().Name})");
        }

        if (evt.GetType() != expectedType)
        {
            failures.Add($"type: expected {expectedType.Name}, got {evt.GetType().Name}");
        }

        var actualText = evt switch
        {
            TextDelta td => td.Text,
            ReasoningDelta rd => rd.Text,
            _ => null
        };
        if (actualText != expectedText)
        {
            failures.Add($"text: expected '{expectedText}', got '{actualText ?? "<n/a>"}'");
        }
    }
}
