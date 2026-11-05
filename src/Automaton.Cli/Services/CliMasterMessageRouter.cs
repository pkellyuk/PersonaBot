using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.FileTransfer;

namespace Automaton.Cli.Services;

/// <summary>Routes the existing peer protocol without depending on desktop hosts.</summary>
internal sealed class CliMasterMessageRouter(
    Func<string> masterId,
    Action<ConnectionEnvelope> deliverLocal,
    Func<string, ConnectionEnvelope, CancellationToken, Task<bool>> sendTarget,
    Func<ConnectionEnvelope, string?, CancellationToken, Task> broadcast)
{
    internal async Task RouteAsync(ConnectionEnvelope envelope, string? sourceConnection, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        token.ThrowIfCancellationRequested();
        var relayOnly = DirectorProtocol.IsDirectorMessage(envelope.Type) || FileTransferMessageTypes.IsFileTransferMessage(envelope.Type);
        if (!IsSupported(envelope.Type) && !relayOnly)
        {
            await FailAsync(envelope, $"The CLI master does not support message '{envelope.Type}'.", token);
            return;
        }

        if (!string.IsNullOrWhiteSpace(envelope.TargetDeviceId) && envelope.TargetDeviceId != masterId())
        {
            if (!await sendTarget(envelope.TargetDeviceId, envelope, token))
            {
                await FailAsync(envelope, "The requested peer is not connected to this master.", token);
            }
            return;
        }

        if (relayOnly)
        {
            await FailAsync(envelope, "The CLI master can relay this capability to a peer but does not host it locally.", token);
            return;
        }

        deliverLocal(envelope);
        if (string.IsNullOrWhiteSpace(envelope.TargetDeviceId))
        {
            await broadcast(envelope, sourceConnection ?? envelope.SourceDeviceId, token);
        }
    }

    private async Task FailAsync(ConnectionEnvelope request, string message, CancellationToken token)
    {
        ConnectionEnvelope response;
        if (request.Type == ConnectionMessageTypes.SessionInput)
        {
            // QueryStreamingAsync completes on a terminal SessionEvent, not on
            // transport Error. Preserve the request correlation to unblock it.
            response = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionEvent, masterId(),
                new SessionEventBody { Kind = "error", Chunk = message }, request.SourceDeviceId, request.Id);
        }
        else if (request.Type == ConnectionMessageTypes.ToolInvoke)
        {
            response = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.ToolInvokeResponse, masterId(),
                new ToolInvokeResponseBody { Error = message }, request.SourceDeviceId, request.Id);
        }
        else if (request.Type == ConnectionMessageTypes.RememberSearch)
        {
            response = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.RememberSearchResponse, masterId(),
                new RememberSearchResponseBody { Error = message }, request.SourceDeviceId, request.Id);
        }
        else if (request.Type == ConnectionMessageTypes.RememberGet)
        {
            response = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.RememberGetResponse, masterId(),
                new RememberGetResponseBody { Error = message }, request.SourceDeviceId, request.Id);
        }
        else if (DirectorProtocol.IsDirectorMessage(request.Type))
        {
            response = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.DirectorAttached, masterId(),
                new DirectorAttachedBody { Accepted = false, Message = message }, request.SourceDeviceId, request.Id);
        }
        else
        {
            response = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.Error, masterId(),
                new ErrorBody { Message = message }, request.SourceDeviceId, request.Id);
        }

        if (request.SourceDeviceId == masterId())
        {
            deliverLocal(response);
        }
        else if (!string.IsNullOrWhiteSpace(request.SourceDeviceId))
        {
            await sendTarget(request.SourceDeviceId, response, token);
        }
    }

    internal static bool IsSupported(string type) => type is
        ConnectionMessageTypes.SessionOpen or ConnectionMessageTypes.SessionOpened or
        ConnectionMessageTypes.SessionInput or ConnectionMessageTypes.SessionEvent or ConnectionMessageTypes.SessionCancel or
        ConnectionMessageTypes.TreeSnapshot or ConnectionMessageTypes.ConversationUpdated or
        ConnectionMessageTypes.GetTree or ConnectionMessageTypes.TreeResponse or
        ConnectionMessageTypes.GetConversation or ConnectionMessageTypes.ConversationResponse or
        ConnectionMessageTypes.ProjectAdd or ConnectionMessageTypes.ProjectRemove or ConnectionMessageTypes.ProjectRename or ConnectionMessageTypes.ProjectClone or
        ConnectionMessageTypes.ThreadAdd or ConnectionMessageTypes.ThreadRemove or ConnectionMessageTypes.ThreadRename or ConnectionMessageTypes.ThreadClone or
        ConnectionMessageTypes.ThreadSetAutomation or ConnectionMessageTypes.ConversationCompact or
        ConnectionMessageTypes.ConversationSetPermissionMode or ConnectionMessageTypes.ConversationStop or
        ConnectionMessageTypes.GoalAdd or ConnectionMessageTypes.GoalUpdate or ConnectionMessageTypes.GoalDelete or ConnectionMessageTypes.GoalMove or ConnectionMessageTypes.GoalSnapshot or
        ConnectionMessageTypes.ProviderShare or ConnectionMessageTypes.ProviderShareResult or ConnectionMessageTypes.InboxAlert or
        ConnectionMessageTypes.RememberSearch or ConnectionMessageTypes.RememberSearchResponse or ConnectionMessageTypes.RememberGet or ConnectionMessageTypes.RememberGetResponse or
        ConnectionMessageTypes.ToolInvoke or ConnectionMessageTypes.ToolInvokeResponse or
        ConnectionMessageTypes.ScreenViewRequest or ConnectionMessageTypes.ScreenViewAccept or ConnectionMessageTypes.ScreenViewReject or
        ConnectionMessageTypes.ScreenViewStop or ConnectionMessageTypes.ScreenViewInput or ConnectionMessageTypes.Error;
}
