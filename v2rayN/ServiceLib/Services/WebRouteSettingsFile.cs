namespace ServiceLib.Services;

public enum WebSettingsChange { None, Applied, Invalid }

public sealed class WebRouteSettingsFile(string path)
{
    public const string FileName = "e2e-routing.json";
    private const int MaxBytes = 65536;
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowDuplicateProperties = false,
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (DateTime Modified, long Size)? _seen;
    private bool _invalid;
    private volatile WebRouteSettings _current = new();
    public WebRouteSettings Current => _current;
    public int UnknownFields { get; private set; }

    // Keep extensions on disk only. Adding them to the settings records would
    // affect policy equality and copy arbitrary future data into round logs.
    private static JsonObject Parse(string json) =>
        JsonNode.Parse(json, documentOptions: DocumentOptions) as JsonObject ?? throw new JsonException();

    private static JsonObject Known(WebRouteSettings settings) =>
        JsonSerializer.SerializeToNode(settings, Options)!.AsObject();

    private static int MergeUnknown(JsonObject source, JsonObject target)
    {
        var count = 0;
        foreach (var (key, value) in source)
        {
            if (!target.TryGetPropertyValue(key, out var existing))
            {
                target.Add(key, value?.DeepClone());
                count++;
            }
            else if (value is JsonObject nested && existing is JsonObject section)
            {
                count += MergeUnknown(nested, section);
            }
        }
        return count;
    }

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
                UnknownFields = 0;
                return WebSettingsChange.None;
            }
            var version = (file.LastWriteTimeUtc, file.Length);
            if (_seen == version)
            {
                return _invalid ? WebSettingsChange.Invalid : WebSettingsChange.None;
            }
            _invalid = true;
            UnknownFields = 0;
            if (file.Length > MaxBytes)
            {
                _seen = version;
                return WebSettingsChange.Invalid;
            }
            var json = await File.ReadAllTextAsync(path);
            _seen = version;
            var source = Parse(json);
            var settings = source.Deserialize<WebRouteSettings>(Options);
            if (settings is not { IsValid: true })
            {
                return WebSettingsChange.Invalid;
            }
            _invalid = false;
            var known = Known(settings);
            var unknownOnly = source.Count > 0 && !source.Any(p => known.ContainsKey(p.Key));
            UnknownFields = MergeUnknown(source, known);
            // An unrecognized-only edit (including a typo) must not reset a
            // running worker. An explicit empty object still restores defaults.
            if (unknownOnly || settings == _current)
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
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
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
            var output = Known(settings);
            var unknown = 0;
            if (overwrite && File.Exists(path))
            {
                // An editor may have saved new extensions since the last poll.
                if (new FileInfo(path).Length > MaxBytes)
                {
                    throw new JsonException();
                }
                var source = Parse(await File.ReadAllTextAsync(path));
                unknown = MergeUnknown(source, output);
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(output, Options);
            if (bytes.Length > MaxBytes)
            {
                throw new JsonException();
            }
            await File.WriteAllBytesAsync(temp, bytes);
            File.Move(temp, path, overwrite);
            _current = settings;
            UnknownFields = unknown;
            _invalid = false;
            _seen = null;
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
