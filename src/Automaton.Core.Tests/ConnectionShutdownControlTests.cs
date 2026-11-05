using System.Text.Json;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Core.Tests;

public sealed class ConnectionShutdownControlTests
{
    [Theory]
    [InlineData(ConnectionMessageTypes.SessionCancel, null, true)]
    [InlineData(ConnectionMessageTypes.SessionEvent, "prompt_closed", true)]
    [InlineData(ConnectionMessageTypes.SessionEvent, "permission_response", true)]
    [InlineData(ConnectionMessageTypes.SessionEvent, "question_response", true)]
    [InlineData(ConnectionMessageTypes.SessionInput, "prompt_closed", false)]
    [InlineData(ConnectionMessageTypes.SessionEvent, "permission_request", false)]
    [InlineData(ConnectionMessageTypes.SessionEvent, "text", false)]
    [InlineData(ConnectionMessageTypes.SessionEvent, null, false)]
    public void Only_cancellation_and_existing_prompt_controls_use_shutdown_admission(string type, string? stream, bool expected)
    {
        var envelope = ConnectionMessageSerializer.CreateEnvelope(type, "owner", new SessionEventBody { Stream = stream }, "peer");
        Assert.Equal(expected, ConnectionShutdownControl.IsControl(envelope));
    }

    [Fact]
    public void Malformed_control_streams_do_not_gain_cleanup_admission()
    {
        foreach (var body in new[] { "null", "[]", "{\"stream\":3}", "{\"stream\":\"PROMPT_CLOSED\"}" })
        {
            var envelope = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionEvent, "owner", new { }, "peer");
            envelope.Body = JsonSerializer.Deserialize<JsonElement>(body);
            Assert.False(ConnectionShutdownControl.IsControl(envelope));
        }
    }
}
