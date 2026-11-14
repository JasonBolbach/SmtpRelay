namespace SmtpRelay.Config;

/// <summary>
/// Watches relay.json (short debounce) and applies valid changes to the holder.
/// A file with errors is rejected: the previous config stays and the problem is logged.
/// </summary>
public sealed class ConfigWatcher : IDisposable
{
    private readonly string _path;
    private readonly ConfigHolder _holder;
    private readonly ILogger _logger;
    private readonly TimeSpan _debounce;
    private readonly FileSystemWatcher _watcher;
    private readonly Timer _timer;

    public ConfigWatcher(string path, ConfigHolder holder, ILogger logger, TimeSpan? debounce = null)
    {
        _path = path;
        _holder = holder;
        _logger = logger;
        _debounce = debounce ?? TimeSpan.FromMilliseconds(750);
        _timer = new Timer(_ => Reload(), null, Timeout.Infinite, Timeout.Infinite);
        _watcher = new FileSystemWatcher(Path.GetDirectoryName(Path.GetFullPath(path))!, Path.GetFileName(path))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
        };
        _watcher.Changed += (_, _) => Kick();
        _watcher.Created += (_, _) => Kick();
        _watcher.Renamed += (_, _) => Kick();
        _watcher.EnableRaisingEvents = true;
    }

    // ReloadOnChange=false disables reloading; turning it back on needs a restart.
    private void Kick()
    {
        if (_holder.Current.ReloadOnChange) _timer.Change(_debounce, Timeout.InfiniteTimeSpan);
    }

    public void Reload()
    {
        // Editors may briefly lock the file; retry a few times.
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
                var next = ConfigLoader.Load(_path);
                var result = ConfigValidator.Validate(next);
                if (result.Errors.Count > 0)
                {
                    foreach (var e in result.Errors) _logger.LogError("Config reload rejected: {Problem}", e);
                    _logger.LogError("relay.json has errors; keeping the previous configuration.");
                    return;
                }
                if (result.Placeholders.Count > 0)
                {
                    foreach (var p in result.Placeholders) _logger.LogError("Config reload rejected (placeholder): {Problem}", p);
                    _logger.LogError("relay.json still has placeholder values; keeping the previous configuration.");
                    return;
                }
                _logger.LogInformation("relay.json changed; applying new configuration.");
                _holder.Update(next);
                return;
            }
            catch (IOException) when (attempt < 5) { Thread.Sleep(200); }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not reload relay.json; keeping the previous configuration.");
                return;
            }
        }
    }

    public void Dispose()
    {
        _watcher.Dispose();
        _timer.Dispose();
    }
}
