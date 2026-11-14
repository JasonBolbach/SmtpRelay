using System.Text.Json;

namespace SmtpRelay.Config;

/// <summary>Holds the current config. Components read <see cref="Current"/> per use so most changes apply instantly.</summary>
public sealed class ConfigHolder(RelayConfig initial)
{
    private RelayConfig _current = initial;

    public RelayConfig Current => Volatile.Read(ref _current);

    /// <summary>Raised after <see cref="Update"/> with (old, new).</summary>
    public event Action<RelayConfig, RelayConfig>? Changed;

    public void Update(RelayConfig next)
    {
        var old = Interlocked.Exchange(ref _current, next);
        Changed?.Invoke(old, next);
    }

    /// <summary>True if the listeners need restarting (different ports, enabled flags, addresses, name or timeouts).</summary>
    public static bool ListenersDiffer(RelayConfig a, RelayConfig b) =>
        JsonSerializer.Serialize(a.Listen, ConfigLoader.JsonOptions) != JsonSerializer.Serialize(b.Listen, ConfigLoader.JsonOptions);
}
