using System.Text.Json;
using System.Text.Json.Serialization;

namespace BarotraumaMcp.Mod.Config;

public sealed class ModRuntimeConfig
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true
    };

    [JsonPropertyName("host")]
    public string Host { get; set; } = "127.0.0.1";

    [JsonPropertyName("port")]
    public int Port { get; set; } = 27016;

    [JsonPropertyName("endpointPath")]
    public string EndpointPath { get; set; } = "/mcp";

    [JsonPropertyName("autoStart")]
    public bool AutoStart { get; set; } = true;

    [JsonPropertyName("mainThreadTimeoutMs")]
    public int MainThreadTimeoutMs { get; set; } = 5000;

    [JsonPropertyName("defaultHiddenInGame")]
    public bool DefaultHiddenInGame { get; set; } = false;

    [JsonPropertyName("undoHistoryLimit")]
    public int UndoHistoryLimit { get; set; } = 50;

    [JsonPropertyName("mapCoordinatesToOrigin")]
    public bool MapCoordinatesToOrigin { get; set; } = true;

    [JsonPropertyName("coordinateOriginX")]
    public float CoordinateOriginX { get; set; } = 50000f;

    [JsonPropertyName("coordinateOriginY")]
    public float CoordinateOriginY { get; set; } = 15000f;

    public static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return true;
        }

        var trimmed = host.Trim();
        return string.Equals(trimmed, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "::1", StringComparison.OrdinalIgnoreCase);
    }

    public static ModRuntimeConfig LoadFromDirectory(string? modDirectory, Action<string>? logWarning = null)
    {
        if (string.IsNullOrWhiteSpace(modDirectory))
        {
            return new ModRuntimeConfig();
        }

        var configPath = Path.Combine(modDirectory, "mcp_config.json");
        if (!File.Exists(configPath))
        {
            return new ModRuntimeConfig();
        }

        try
        {
            var json = File.ReadAllText(configPath);
            var parsed = JsonSerializer.Deserialize<ModRuntimeConfig>(json, JsonOptions);
            if (parsed is null)
            {
                return new ModRuntimeConfig();
            }

            if (string.IsNullOrWhiteSpace(parsed.Host))
            {
                parsed.Host = "127.0.0.1";
            }

            if (parsed.Port is <= 0 or > 65535)
            {
                parsed.Port = 27016;
            }

            if (string.IsNullOrWhiteSpace(parsed.EndpointPath))
            {
                parsed.EndpointPath = "/mcp";
            }

            if (parsed.MainThreadTimeoutMs < 500)
            {
                parsed.MainThreadTimeoutMs = 500;
            }

            if (parsed.UndoHistoryLimit < 1)
            {
                parsed.UndoHistoryLimit = 50;
            }
            else if (parsed.UndoHistoryLimit > 500)
            {
                parsed.UndoHistoryLimit = 500;
            }

            if (!float.IsFinite(parsed.CoordinateOriginX))
            {
                parsed.CoordinateOriginX = 50000f;
            }

            if (!float.IsFinite(parsed.CoordinateOriginY))
            {
                parsed.CoordinateOriginY = 15000f;
            }

            if (!IsLoopbackHost(parsed.Host))
            {
                logWarning?.Invoke(
                    $"Security warning: MCP server host is configured as non-loopback '{parsed.Host}'. " +
                    "Anyone on the network can invoke Submarine Editor write tools.");
            }

            return parsed;
        }
        catch (Exception ex)
        {
            logWarning?.Invoke($"Failed to read {configPath}, using default config: {ex.Message}");
            return new ModRuntimeConfig();
        }
    }

    public bool SaveToDirectory(string? modDirectory, out string? error)
    {
        if (string.IsNullOrWhiteSpace(modDirectory))
        {
            error = "Mod directory path could not be resolved.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(Host))
        {
            error = "Host cannot be empty.";
            return false;
        }

        if (Port is < 1 or > 65535)
        {
            error = $"Port must be between 1 and 65535 (got {Port}).";
            return false;
        }

        if (string.IsNullOrWhiteSpace(EndpointPath))
        {
            EndpointPath = "/mcp";
        }
        else if (!EndpointPath.StartsWith('/'))
        {
            EndpointPath = "/" + EndpointPath.Trim();
        }

        Host = Host.Trim();

        if (!float.IsFinite(CoordinateOriginX) || !float.IsFinite(CoordinateOriginY))
        {
            error = "Coordinate origin X and Y must be finite numbers.";
            return false;
        }

        try
        {
            Directory.CreateDirectory(modDirectory);
            var configPath = Path.Combine(modDirectory, "mcp_config.json");
            var json = JsonSerializer.Serialize(this, JsonOptions);
            File.WriteAllText(configPath, json);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Failed to save mcp_config.json: {ex.Message}";
            return false;
        }
    }
}
