using Automaton.Core.Interfaces;
using PersonaBot;
using Xunit;

/// <summary>
/// The bots' calendar tool: bookings made through it are the Calendar window's own (PersonaCalendar), default to the
/// calling bot, obey the desktop rule with free times offered, and can be listed, moved and removed. Each test uses its
/// own far-future week (after CalendarTests' weeks) so tests can't collide.
/// </summary>
[Collection(SessionCollection.Name)]
public sealed class CalendarToolTests
{
    private static readonly PersonaStore Personas = new();

    private static DateTime Week(int n) => new DateTime(2031, 1, 6, 0, 0, 0, DateTimeKind.Local).AddDays(7 * n);

    private static string At(DateTime time) => time.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    private static (CalendarTool Tool, Func<int> Changes) Tool(string caller = "admin-helper")
    {
        var changes = 0;
        var tool = new CalendarTool(() => new PersonaCalendar(Personas), () => Personas, _ => caller, () => changes++);
        return (tool, () => changes);
    }

    private static Task<ToolResult> Run(CalendarTool tool, string args) => tool.ExecuteAsync(args, new ToolContext { SessionId = "chat-1" });

    [Fact]
    public async Task ABotBooksItsOwnTimeAndItShowsInTheCalendar()
    {
        var (tool, changes) = Tool();
        var nine = Week(20).AddHours(9);
        var made = await Run(tool, $$"""{ "operation": "create", "title": "Sort the inbox", "instructions": "Sort my email into folders.", "start": "{{At(nine)}}", "duration": 45 }""");
        Assert.Equal("Booked", made.Title);
        Assert.Contains("Admin Helper", made.Output);
        Assert.Equal(1, changes());
        // (Other tests' repeating bookings run on into this week too: only this one counts.)
        async Task<List<Booking>> Mine() => [.. (await new PersonaCalendar(Personas).ListAsync(Week(20), Week(21))).Where(b => b.Title == "Sort the inbox")];
        var booking = Assert.Single(await Mine());
        Assert.Equal(("admin-helper", "Sort the inbox", nine, 45), (booking.PersonaId, booking.Title, booking.Start, booking.DurationMinutes));

        var listed = await Run(tool, $$"""{ "operation": "list", "from": "{{Week(20):yyyy-MM-dd}}" }""");
        Assert.Contains($"[{booking.TaskId}]", listed.Output);
        Assert.Contains("09:00–09:45", listed.Output);

        var moved = await Run(tool, $$"""{ "operation": "update", "id": "{{booking.TaskId}}", "start": "{{At(nine.AddHours(2))}}" }""");
        Assert.Equal("Booking changed", moved.Title);
        var after = Assert.Single(await Mine());
        Assert.Equal((nine.AddHours(2), "Sort the inbox", 45), (after.Start, after.Title, after.DurationMinutes));

        await Run(tool, $$"""{ "operation": "delete", "id": "{{booking.TaskId}}" }""");
        Assert.Empty(await Mine());
        Assert.Equal(3, changes());
    }

    [Fact]
    public async Task ABotCanBookAnotherByNameAndAClashOffersFreeTimes()
    {
        var (tool, _) = Tool();
        var ten = Week(21).AddHours(10);
        var first = await Run(tool, $$"""{ "operation": "create", "persona": "researcher", "title": "Research", "instructions": "Find tyres.", "start": "{{At(ten)}}", "duration": 60 }""");
        Assert.Contains("Researcher", first.Output);
        var clash = await Run(tool, $$"""{ "operation": "create", "title": "Inbox", "instructions": "Sort mail.", "start": "{{At(ten.AddMinutes(30))}}" }""");
        Assert.Equal("Clash: not booked", clash.Title);
        Assert.Contains("Researcher has the desktop", clash.Output);
        Assert.Contains(ten.AddHours(1).ToString("ddd d MMM HH:mm", System.Globalization.CultureInfo.InvariantCulture), clash.Output);
        var free = await Run(tool, $$"""{ "operation": "free", "after": "{{At(ten)}}", "duration": 30 }""");
        Assert.Contains(ten.AddHours(1).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture), free.Output);
        // Only this test's own booking (others' repeating ones run through this week too).
        foreach (var id in (await new PersonaCalendar(Personas).ListAsync(Week(21), Week(22))).Where(b => b.Title == "Research").Select(b => b.TaskId).Distinct())
            await new PersonaCalendar(Personas).DeleteAsync(id);
    }

    [Theory]
    [InlineData("""{ "operation": "create", "title": "X", "instructions": "Y", "start": "tomorrow 9am" }""", "isn't \"yyyy-MM-dd HH:mm\"")]
    [InlineData("""{ "operation": "create", "title": "X", "instructions": "Y", "start": "2031-03-03 09:00", "persona": "Nobody" }""", "There's no bot called")]
    [InlineData("""{ "operation": "create", "title": "X", "instructions": "Y", "start": "2020-01-01 09:00" }""", "has passed")]
    [InlineData("""{ "operation": "create", "title": "X", "instructions": "Y", "start": "2031-03-03 09:00", "repeat": "hourly" }""", "isn't one of none")]
    [InlineData("""{ "operation": "fly" }""", "Unknown operation")]
    public async Task MistakesAreExplained(string args, string message)
    {
        var (tool, _) = Tool();
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Run(tool, args));
        Assert.Contains(message, error.Message);
    }

    [Fact]
    public async Task ItSaysWhoCanBeBooked()
    {
        var (tool, _) = Tool();
        var result = await Run(tool, """{ "operation": "personas" }""");
        Assert.Contains("Admin Helper (id admin-helper)", result.Output);
    }

    [Fact]
    public async Task WithoutACalendarItSaysSo()
    {
        var tool = new CalendarTool(() => null, () => Personas, _ => "admin-helper");
        Assert.Equal("No calendar", (await Run(tool, """{ "operation": "list" }""")).Title);
    }
}
