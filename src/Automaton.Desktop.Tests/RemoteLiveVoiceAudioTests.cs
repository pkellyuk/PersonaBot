using System.Collections.Concurrent;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Voice;
using Automaton.UI.Services.LiveVoice;
using Xunit;

namespace Automaton.Desktop.Tests;

/// <summary>A phone's microphone and speaker over the Director socket (LIVEVOICE.md §10i).</summary>
public sealed class RemoteLiveVoiceAudioTests
{
    private long _now;

    private RemoteLiveVoiceAudio Audio(FakeTransport transport)
    {
        var audio = new RemoteLiveVoiceAudio(transport, "phone-1", "the phone", EchoCancellationMode.Device, () => _now);
        audio.Start();
        return audio;
    }

    [Fact]
    public async Task Sentences_AreQueuedEndToEnd_AndSentInOrder()
    {
        var transport = new FakeTransport();
        using var audio = Audio(transport);

        var first = audio.Play(new float[2400], 24000);
        var second = audio.Play(new float[4800], 24000);
        await transport.WaitForAsync(2);

        Assert.Equal((0L, 2400L), first);
        Assert.Equal((2400L, 4800L), second);
        var sent = transport.Sent.ToArray();
        Assert.All(sent, message => Assert.Equal(ConnectionMessageTypes.DirectorLiveSpeech, message.Type));
        Assert.Equal(0, ((DirectorLiveSpeechBody)sent[0].Body).StartSample);
        Assert.Equal(2400, ((DirectorLiveSpeechBody)sent[1].Body).StartSample);
        Assert.Equal(4800 * 2, sent[1].Payload!.Length);
        Assert.All(sent, message => Assert.Equal("phone-1", message.Target));
    }

    [Fact]
    public async Task Playing_FollowsThePhonesReports_AndStopsCountingWhenItGoesQuiet()
    {
        var transport = new FakeTransport();
        using var audio = Audio(transport);
        audio.Play(new float[2400], 24000);

        Assert.True(audio.IsPlaying);
        audio.OnPlayed(0, 1200);
        Assert.Equal(1200, audio.PlayedSamples);
        audio.OnPlayed(0, 900);
        Assert.Equal(1200, audio.PlayedSamples);
        audio.OnPlayed(0, 99999);
        Assert.Equal(2400, audio.PlayedSamples);
        Assert.False(audio.IsPlaying);

        audio.Play(new float[2400], 24000);
        Assert.True(audio.IsPlaying);
        _now += DirectorLiveAudioFormats.PlayedReportTimeoutMs;
        Assert.False(audio.IsPlaying);
        await transport.WaitForAsync(2);
    }

    [Fact]
    public async Task AFlush_StartsANewGeneration_AfterTheSpeechBeforeIt_AndOldReportsAreIgnored()
    {
        var transport = new FakeTransport();
        using var audio = Audio(transport);
        audio.Play(new float[2400], 24000);
        audio.OnPlayed(0, 600);

        audio.FlushPlayback();
        audio.OnPlayed(0, 2000);
        var next = audio.Play(new float[1200], 24000);
        await transport.WaitForAsync(3);

        Assert.Equal(1, audio.Generation);
        Assert.Equal(0, audio.PlayedSamples);
        Assert.Equal((0L, 1200L), next);
        var types = transport.Sent.Select(message => message.Type).ToArray();
        Assert.Equal(new[] { ConnectionMessageTypes.DirectorLiveSpeech, ConnectionMessageTypes.DirectorLiveFlush, ConnectionMessageTypes.DirectorLiveSpeech }, types);
        Assert.Equal(1, ((DirectorLiveFlushBody)transport.Sent.ElementAt(1).Body).Generation);
        Assert.Equal(1, ((DirectorLiveSpeechBody)transport.Sent.ElementAt(2).Body).Generation);
    }

    [Fact]
    public void MicrophoneFrames_ArriveAsFloats_In10MsFrames()
    {
        using var audio = Audio(new FakeTransport());
        var frames = new List<float[]>();
        audio.FrameCaptured += frame => frames.Add(frame);
        var pcm = new byte[DirectorLiveAudioFormats.CaptureFrameSamples * 2];
        pcm[0] = 0x00;
        pcm[1] = 0x40; // 16384 = 0.5

        audio.OnAudioFrame(0, pcm);

        Assert.Equal(4, frames.Count);
        Assert.All(frames, frame => Assert.Equal(160, frame.Length));
        Assert.Equal(0.5f, frames[0][0]);
    }

    [Fact]
    public void Speech_IsConvertedToMonoAtTheSpeechRate()
    {
        Assert.Equal(24000, RemoteLiveVoiceAudio.ToSpeechFormat(new float[48000], 48000, 1).Length);
        var stereo = RemoteLiveVoiceAudio.ToSpeechFormat(new[] { 1f, 0f, 0.5f, 0.5f }, 24000, 2);
        Assert.Equal(new[] { 0.5f, 0.5f }, stereo);
        var roundTrip = RemoteLiveVoiceAudio.FromPcm16(RemoteLiveVoiceAudio.ToPcm16(new[] { -1f, 0f, 0.25f, 2f }));
        Assert.Equal(-32767 / 32768f, roundTrip[0]);
        Assert.Equal(0f, roundTrip[1]);
        Assert.Equal(8192 / 32768f, roundTrip[2], 3);
        Assert.Equal(32767 / 32768f, roundTrip[3]);
    }

    private sealed class FakeTransport : IDirectorRemoteTransport
    {
        public ConcurrentQueue<(string Type, object Body, byte[]? Payload, string Target)> Sent { get; } = new();

        public string LocalDeviceId => "desktop";

        public bool IsConnected => true;

        public event Action<ConnectionEnvelope, byte[]?>? DirectorMessageReceived
        {
            add { }
            remove { }
        }

        public Task SendAsync(string type, object body, string targetDeviceId, string? replyTo = null)
        {
            Sent.Enqueue((type, body, null, targetDeviceId));
            return Task.CompletedTask;
        }

        public Task SendBinaryAsync(string type, object body, byte[] payload, string targetDeviceId, string? replyTo = null)
        {
            Sent.Enqueue((type, body, payload, targetDeviceId));
            return Task.CompletedTask;
        }

        public async Task WaitForAsync(int count)
        {
            for (var i = 0; i < 200 && Sent.Count < count; i++)
            {
                await Task.Delay(10);
            }

            Assert.True(Sent.Count >= count, $"expected {count} sent, got {Sent.Count}");
        }
    }
}
