using System.Text.Json.Serialization;

namespace Ts3Messenger.Services;

public sealed class ChatClientSyncPayload
{
    [JsonPropertyName("room_clears")]
    public List<ChatRoomClearSync> RoomClears { get; set; } = [];

    [JsonPropertyName("hidden_message_ids")]
    public List<string> HiddenMessageIds { get; set; } = [];

    [JsonPropertyName("hidden_transfer_ids")]
    public List<string> HiddenTransferIds { get; set; } = [];
}

public sealed class ChatRoomClearSync
{
    [JsonPropertyName("room_id")]
    public string RoomId { get; set; } = "";

    [JsonPropertyName("cleared_at")]
    public string? ClearedAt { get; set; }
}