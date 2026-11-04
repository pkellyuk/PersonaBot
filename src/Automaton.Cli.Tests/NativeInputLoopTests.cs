using Terminal.Gui;
using Xunit;
using InputLoop = Automaton.Cli.Testing.NativeInputLoopHarness;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class NativeInputLoopTests
{
    [Fact]
    public async Task Timer_fires_while_console_reader_is_waiting()
    {
        InputLoop? loop = null;
        loop = new InputLoop(() => { loop!.Token.WaitHandle.WaitOne(); loop.Token.ThrowIfCancellationRequested(); return null; }, _ => Assert.Fail("No input expected"));
        try
        {
            var fired = false;
            loop.Main.AddTimeout(TimeSpan.FromMilliseconds(10), _ => { fired = true; return false; });
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (!fired && DateTime.UtcNow < deadline)
                if (loop.Driver.EventsPending(true)) loop.Main.MainIteration();
            Assert.True(fired);
        }
        finally { loop.Dispose(); await loop.Worker.WaitAsync(TimeSpan.FromSeconds(2)); }
    }

    [Fact]
    public async Task Cross_thread_invoke_wakes_the_loop_without_console_input()
    {
        using var reading = new ManualResetEventSlim();
        InputLoop? loop = null;
        loop = new InputLoop(() => { reading.Set(); loop!.Token.WaitHandle.WaitOne(); loop.Token.ThrowIfCancellationRequested(); return null; }, _ => Assert.Fail("No input expected"));
        Task<bool>? waiting = null;
        try
        {
            waiting = Task.Run(() => loop.Driver.EventsPending(true));
            Assert.True(reading.Wait(TimeSpan.FromSeconds(2)));
            var invoked = false;
            loop.Main.Invoke(() => invoked = true);
            Assert.True(await waiting.WaitAsync(TimeSpan.FromSeconds(2)));
            loop.Main.MainIteration();
            Assert.True(invoked);
        }
        finally
        {
            loop.Dispose();
            await loop.Worker.WaitAsync(TimeSpan.FromSeconds(2));
            if (waiting is not null) await waiting.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public void Concurrent_input_delivery_preserves_every_key_and_keeps_the_reader_alive()
    {
        const int count = 25_000;
        var packets = Enumerable.Range(0, 26).Select(index => InputLoop.Packet((char)('a' + index))).ToArray();
        var read = 0; var received = 0;
        using var loop = new InputLoop(() =>
        {
            Thread.Yield();
            var index = read++;
            return index < count ? packets[index % packets.Length] : null;
        }, packet =>
        {
            Assert.Equal((char)('a' + received % 26), InputLoop.Character(packet));
            received++;
        });
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (received < count && DateTime.UtcNow < deadline)
        {
            if (loop.Driver.EventsPending(false)) loop.Main.MainIteration();
            else Thread.Yield();
            Assert.False(loop.Worker.IsFaulted, loop.Worker.Exception?.ToString());
        }
        Assert.Equal(count, received);
        // A source may wake without an input event. It must never dispatch null.
        for (var i = 0; i < 2_000; i++)
            if (loop.Driver.EventsPending(false)) loop.Main.MainIteration();
        Assert.Equal(count, received);
        Assert.False(loop.Worker.IsFaulted, loop.Worker.Exception?.ToString());
    }

    [Fact]
    public void A_failed_input_reader_surfaces_its_error_in_the_main_loop()
    {
        using var started = new ManualResetEventSlim();
        using var loop = new InputLoop(() => { started.Set(); throw new IOException("Synthetic input failure"); }, _ => Assert.Fail("No event should be dispatched"));
        loop.Driver.EventsPending(false); Assert.True(started.Wait(TimeSpan.FromSeconds(2)));
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (!loop.Worker.IsCompleted && DateTime.UtcNow < deadline) Thread.Yield();
        var failure = Assert.Throws<IOException>(() => loop.Main.MainIteration());
        Assert.Equal("Synthetic input failure", failure.Message);
    }

    [Fact]
    public async Task Disposing_the_loop_releases_a_waiting_reader_without_a_faulted_task()
    {
        using var started = new ManualResetEventSlim();
        InputLoop? loop = null;
        loop = new InputLoop(() => { started.Set(); loop!.Token.WaitHandle.WaitOne(); loop.Token.ThrowIfCancellationRequested(); return null; }, _ => { });
        try
        {
            loop.Driver.EventsPending(false); Assert.True(started.Wait(TimeSpan.FromSeconds(2)));
            loop.Dispose();
            await loop.Worker.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(loop.Worker.IsFaulted);
        }
        finally { loop.Dispose(); }
    }

}
