using System.Text.Json;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// The wire contract for forwarding a question to whichever device is driving a
/// conversation.
///
/// Questions used to have no wire form at all - the host answered them on its own
/// screen, so a chat driven from anywhere else stopped on a dialog nobody could
/// see. These cover the shape that carries them, including the difference between
/// "nobody answered" and "answered with nothing", which the model is told apart.
/// </summary>
public sealed class RemoteQuestionProtocolTests
{
    [Fact]
    public void PromptProtocol_IsOptionalAndRoundTripsWithoutChangingLegacyPayloads()
    {
        var legacy = JsonSerializer.Serialize(new SessionInputBody { UserMessage = "old peer" });
        Assert.DoesNotContain("promptProtocolVersion", legacy);
        var current = JsonSerializer.Serialize(new SessionInputBody { PromptProtocolVersion = 1 });
        Assert.Equal(1, JsonSerializer.Deserialize<SessionInputBody>(current)!.PromptProtocolVersion);
        Assert.Null(JsonSerializer.Deserialize<SessionInputBody>(legacy)!.PromptProtocolVersion);
    }

    [Fact]
    public void PromptClose_RoundTripsItsVersionRequestAndKindInsideTheCorrelatedEnvelope()
    {
        var envelope = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionEvent, "owner",
            new SessionEventBody { Kind = "prompt_closed", Stream = "prompt_closed", Chunk = JsonSerializer.Serialize(new RemotePromptClosedBody { RequestId = "question-id", PromptKind = "question" }) }, "client", "turn-id");
        var roundTrip = ConnectionMessageSerializer.DeserializeEnvelope(JsonSerializer.Serialize(envelope))!;
        var body = ConnectionMessageSerializer.DeserializeBody<SessionEventBody>(roundTrip)!;
        var closed = JsonSerializer.Deserialize<RemotePromptClosedBody>(body.Chunk!)!;
        Assert.Equal(1, closed.Version); Assert.Equal("question-id", closed.RequestId); Assert.Equal("question", closed.PromptKind);
        Assert.Equal("owner", roundTrip.SourceDeviceId); Assert.Equal("client", roundTrip.TargetDeviceId); Assert.Equal("turn-id", roundTrip.ReplyTo);
    }
    [Fact]
    public void QuestionRequest_SurvivesTheRoundTripWithItsOptions()
    {
        var body = new RemoteQuestionRequestBody
        {
            RequestId = "req-1",
            Request = new QuestionRequest
            {
                Question = "Which branch should this land on?",
                MultiSelect = true,
                Options =
                [
                    new QuestionChoice { Label = "dev", Description = "the usual one" },
                    new QuestionChoice { Label = "main" }
                ]
            }
        };

        var restored = JsonSerializer.Deserialize<RemoteQuestionRequestBody>(JsonSerializer.Serialize(body));

        Assert.NotNull(restored);
        Assert.Equal("req-1", restored!.RequestId);
        Assert.Equal("Which branch should this land on?", restored.Request.Question);
        Assert.True(restored.Request.MultiSelect);
        Assert.Equal(2, restored.Request.Options.Count);
        Assert.Equal("dev", restored.Request.Options[0].Label);
        Assert.Equal("the usual one", restored.Request.Options[0].Description);
    }

    [Fact]
    public void QuestionResponse_SurvivesTheRoundTrip()
    {
        var body = new RemoteQuestionResponseBody
        {
            RequestId = "req-2",
            Response = new QuestionResponse
            {
                Answer = "dev",
                SelectedOptions = ["dev"]
            }
        };

        var restored = JsonSerializer.Deserialize<RemoteQuestionResponseBody>(JsonSerializer.Serialize(body));

        Assert.NotNull(restored);
        Assert.Equal("req-2", restored!.RequestId);
        Assert.Equal("dev", restored.Response.Answer);
        Assert.Equal(["dev"], restored.Response.SelectedOptions);
        Assert.False(restored.Response.TimedOut);
    }

    [Fact]
    public void Unanswered_IsDistinguishableFromAnEmptyAnswer()
    {
        // A person choosing to say nothing and nobody being there are different
        // facts, and the tool reports them differently. If TimedOut did not
        // survive the wire, a timeout on one device would read as a shrug on
        // the other.
        var timedOut = JsonSerializer.Deserialize<QuestionResponse>(
            JsonSerializer.Serialize(QuestionResponse.Unanswered()));
        var saidNothing = JsonSerializer.Deserialize<QuestionResponse>(
            JsonSerializer.Serialize(new QuestionResponse()));

        Assert.NotNull(timedOut);
        Assert.NotNull(saidNothing);
        Assert.True(timedOut!.TimedOut);
        Assert.False(saidNothing!.TimedOut);
        Assert.Equal(string.Empty, timedOut.Answer);
    }

    [Fact]
    public void EscalationHappensWellBeforeTheWaitGivesUp()
    {
        // An alert raised after the question had already been abandoned would
        // point at nothing.
        Assert.True(QuestionRequest.EscalationDelay < QuestionRequest.AnswerTimeout);
    }
}
