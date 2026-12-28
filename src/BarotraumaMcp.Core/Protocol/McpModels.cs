using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BarotraumaMcp.Core.Protocol;

public static class McpProtocolVersions
{
    public const string Latest = "2025-06-18";
    public const string V20250326 = "2025-03-26";
    public const string V20241105 = "2024-11-05";

    private static readonly HashSet<string> Supported = new(StringComparer.Ordinal)
    {
        Latest,
        V20250326,
        V20241105
    };

    public static string Negotiate(string? requestedVersion)
    {
        if (!string.IsNullOrWhiteSpace(requestedVersion) && Supported.Contains(requestedVersion))
        {
            return requestedVersion;
        }

        return V20250326;
    }
}

public sealed class McpServerInfo
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = "barotrauma-mcp";

    [JsonPropertyName("version")]
    public string Version { get; init; } = "0.2.0";
}

public sealed class McpServerCapabilities
{
    [JsonPropertyName("tools")]
    public McpToolsCapability Tools { get; init; } = new();
}

public sealed class McpToolsCapability
{
    [JsonPropertyName("listChanged")]
    public bool ListChanged { get; init; }
}

public sealed class McpInitializeResult
{
    [JsonPropertyName("protocolVersion")]
    public string ProtocolVersion { get; init; } = McpProtocolVersions.V20250326;

    [JsonPropertyName("capabilities")]
    public McpServerCapabilities Capabilities { get; init; } = new();

    [JsonPropertyName("serverInfo")]
    public McpServerInfo ServerInfo { get; init; } = new();

    [JsonPropertyName("instructions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Instructions { get; init; }
}

public sealed class McpToolDefinition
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; init; } = string.Empty;

    [JsonPropertyName("inputSchema")]
    public JsonElement InputSchema { get; init; }
}

public sealed class McpContentBlock
{
    [JsonPropertyName("type")]
    public string Type { get; init; } = "text";

    [JsonPropertyName("text")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; init; }

    [JsonPropertyName("data")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Data { get; init; }

    [JsonPropertyName("mimeType")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MimeType { get; init; }
}

public sealed class McpToolCallResult
{
    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new CompactFloatJsonConverter() }
    };

    [JsonPropertyName("content")]
    public IReadOnlyList<McpContentBlock> Content { get; init; } = Array.Empty<McpContentBlock>();

    [JsonPropertyName("isError")]
    public bool IsError { get; init; }

    public static McpToolCallResult Text(string text, bool isError = false) => new()
    {
        Content = [new McpContentBlock { Type = "text", Text = text }],
        IsError = isError
    };

    public static McpToolCallResult Json(object payload, bool isError = false) =>
        Text(JsonSerializer.Serialize(payload, CompactJsonOptions), isError);

    public static McpToolCallResult JsonWithImage(object payload, byte[] imageBytes, string mimeType = "image/png") => new()
    {
        Content =
        [
            new McpContentBlock
            {
                Type = "text",
                Text = JsonSerializer.Serialize(payload, CompactJsonOptions)
            },
            new McpContentBlock
            {
                Type = "image",
                Data = Convert.ToBase64String(imageBytes),
                MimeType = mimeType
            }
        ],
        IsError = false
    };

    public static McpToolCallResult Error(string message) => Text(message, isError: true);

    /// <summary>
    /// Rounds noisy IEEE-754 floats (e.g. rotated pixel coordinates like 123.45679 or 0.30000001)
    /// while preserving precision for small sub-unit values (such as spriteDepth or low frequencies).
    /// </summary>
    private sealed class CompactFloatJsonConverter : JsonConverter<float>
    {
        public override float Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.GetSingle();

        public override void Write(Utf8JsonWriter writer, float value, JsonSerializerOptions options)
        {
            if (!float.IsFinite(value))
            {
                writer.WriteStringValue(value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                return;
            }

            var abs = MathF.Abs(value);
            if (abs < 1e-6f)
            {
                writer.WriteNumberValue(0);
                return;
            }

            if (abs >= 1f && abs < 1e7f)
            {
                var rounded = Math.Round(value, 2, MidpointRounding.AwayFromZero);
                if (rounded == Math.Truncate(rounded))
                {
                    writer.WriteNumberValue((long)rounded);
                }
                else
                {
                    writer.WriteNumberValue(rounded);
                }
                return;
            }

            if (abs >= 0.01f && abs < 1f)
            {
                var rounded = Math.Round(value, 4, MidpointRounding.AwayFromZero);
                writer.WriteNumberValue(rounded);
                return;
            }

            writer.WriteNumberValue(value);
        }
    }
}
