namespace ServiceLib.Services;

public enum WebSettingsChange { None, Applied, Invalid }

public sealed class WebRouteSettingsFile(string path)
{
    public const string FileName = "e2e-routing.json";
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (DateTime Modified, long Size)? _seen;
    private bool _invalid;
    private volatile WebRouteSettings _current = new();
    public WebRouteSettings Current => _current;

    public async Task<WebSettingsChange> RefreshAsync(bool create = false)
    {
        await _gate.WaitAsync();
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists && create)
            {
                await WriteAsync(_current, false);
                return WebSettingsChange.None;
            }
            if (!file.Exists)
            {
                _seen = null;
                return WebSettingsChange.None;
            }
            var version = (file.LastWriteTimeUtc, file.Length);
            if (_seen == version)
            {
                return _invalid ? WebSettingsChange.Invalid : WebSettingsChange.None;
            }
            _invalid = true;
            if (file.Length > 65536)
            {
                _seen = version;
                return WebSettingsChange.Invalid;
            }
            var json = await File.ReadAllTextAsync(path);
            _seen = version;
            var settings = JsonSerializer.Deserialize<WebRouteSettings>(json, Options);
            if (settings is not { IsValid: true })
            {
                return WebSettingsChange.Invalid;
            }
            _invalid = false;
            if (settings == _current)
            {
                return WebSettingsChange.None;
            }
            _current = settings;
            return WebSettingsChange.Applied;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return WebSettingsChange.Invalid;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> SaveAsync(WebRouteSettings settings)
    {
        if (!settings.IsValid)
        {
            return false;
        }
        await _gate.WaitAsync();
        try
        {
            await WriteAsync(settings, true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task WriteAsync(WebRouteSettings settings, bool overwrite)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(settings, Options));
            File.Move(temp, path, overwrite);
            _current = settings;
            _seen = null;
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
