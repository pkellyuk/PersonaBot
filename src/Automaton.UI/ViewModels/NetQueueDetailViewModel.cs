using System.Text.Json;
using Automaton.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.ViewModels;

public sealed partial class NetQueueDetailViewModel : ObservableObject
{
    [ObservableProperty]
    private string _id = string.Empty;

    [ObservableProperty]
    private string _status = string.Empty;

    [ObservableProperty]
    private string _type = string.Empty;

    [ObservableProperty]
    private string _sourceDeviceId = string.Empty;

    [ObservableProperty]
    private string? _targetDeviceId;

    [ObservableProperty]
    private string? _sessionId;

    [ObservableProperty]
    private string? _replyTo;

    [ObservableProperty]
    private string _timestampDisplay = string.Empty;

    [ObservableProperty]
    private string _prettyBody = string.Empty;

    public static NetQueueDetailViewModel FromSnapshotItem(RemoteSessionQueueSnapshotItem item)
    {
        var prettyJson = PrettifyJson(item.BodyJson);

        return new NetQueueDetailViewModel
        {
            Id = item.Id,
            Status = item.Status,
            Type = item.Type,
            SourceDeviceId = item.SourceDeviceId,
            TargetDeviceId = string.IsNullOrEmpty(item.TargetDeviceId) ? "(broadcast)" : item.TargetDeviceId,
            SessionId = string.IsNullOrEmpty(item.SessionId) ? "(none)" : item.SessionId,
            ReplyTo = string.IsNullOrEmpty(item.ReplyTo) ? "(none)" : item.ReplyTo,
            TimestampDisplay = item.TimestampUtc.ToString("yyyy-MM-dd HH:mm:ss.fff UTC"),
            PrettyBody = prettyJson
        };
    }

    private static string PrettifyJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return "(empty)";
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            return JsonSerializer.Serialize(doc, new JsonSerializerOptions
            {
                WriteIndented = true
            });
        }
        catch
        {
            return json;
        }
    }
}