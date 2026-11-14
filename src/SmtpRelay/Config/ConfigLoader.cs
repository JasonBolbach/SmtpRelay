using System.Text.Json;
using System.Text.Json.Serialization;

namespace SmtpRelay.Config;

public static class ConfigLoader
{
    public const string FileName = "relay.json";

    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, FileName);

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Reads the config with shared access so a running service doesn't block it.</summary>
    public static RelayConfig Load(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return JsonSerializer.Deserialize<RelayConfig>(stream, JsonOptions)
               ?? throw new JsonException("relay.json is empty.");
    }

    /// <summary>Writes a default file with placeholder values.</summary>
    public static void WriteDefault(string path)
    {
        File.WriteAllText(path, JsonSerializer.Serialize(new RelayConfig(), JsonOptions));
    }
}
