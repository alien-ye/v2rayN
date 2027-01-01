using System.Net.Http.Json;

namespace ServiceLib.Services;

// Only explicitly projected fields may leave the worker. Profiles, controller
// replies, exception messages and request URLs may contain secrets.
public sealed class WebProbeJournal(string directory, Action<string> report)
{
    private readonly object _gate = new();
    private (DateOnly, int) _pruned;
    private bool _warned;
    internal DateTime CatalogDate { get; set; }

    public void Append(bool traffic, DateTimeOffset at, WebJournalSettings settings, object entry)
    {
        if (!(traffic ? settings.Domains : settings.Rounds))
        {
            return;
        }
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(directory);
                var day = DateOnly.FromDateTime(at.DateTime);
                var kind = traffic ? "traffic" : "rounds";
                var file = Path.Combine(directory, $"{kind}-{day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)}.jsonl");
                File.AppendAllText(file, JsonSerializer.Serialize(entry) + "\n");
                if (_pruned != (day, settings.RetentionDays))
                {
                    foreach (var old in Directory.EnumerateFiles(directory, "*.jsonl"))
                    {
                        var name = Path.GetFileNameWithoutExtension(old);
                        if (Regex.IsMatch(name, @"^(rounds|traffic)-\d{4}-\d{2}-\d{2}$")
                            && DateOnly.TryParseExact(name[^10..], "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                                System.Globalization.DateTimeStyles.None, out var date)
                            && day.DayNumber - date.DayNumber >= settings.RetentionDays)
                        {
                            File.Delete(old);
                        }
                    }
                    _pruned = (day, settings.RetentionDays);
                }
                _warned = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
            {
                if (!_warned)
                {
                    report(AutoE2ePlan.Text("UsageFailed"));
                    _warned = true;
                }
            }
        }
    }
}

public sealed record WebTrafficDelta(string Tag, string Host, int Connections, ulong Up, ulong Down);

public sealed class WebTrafficSampler(AutoE2ePlan plan)
{
    private readonly HashSet<string> _tags = plan.Fronts.Select(plan.Tag).ToHashSet();
    private Dictionary<string, (string Tag, string Host, ulong Up, ulong Down)> _previous = new();

    public List<WebTrafficDelta> Sample(IEnumerable<ConnectionItem> items)
    {
        var next = new Dictionary<string, (string Tag, string Host, ulong Up, ulong Down)>();
        var totals = new Dictionary<(string, string), WebTrafficDelta>();
        foreach (var item in items)
        {
            if (item.chains is not { } chains || string.IsNullOrEmpty(item.id))
            {
                continue;
            }
            // Probe inbounds are pinned directly to a tag, bypassing the
            // selector. Never attribute a stale connection to today's winner.
            var tag = chains.Contains(Global.ProxyTag) ? chains.FirstOrDefault(_tags.Contains)
                : chains.Count == 1 && chains[0] == "direct" ? "direct" : null;
            if (tag == null)
            {
                continue;
            }
            var host = item.metadata?.host?.TrimEnd('.').ToLowerInvariant() ?? "";
            if (host.Length > 253 || Uri.CheckHostName(host) != UriHostNameType.Dns
                || !Regex.IsMatch(host, @"^[a-z0-9.-]+$"))
            {
                host = "";
            }
            if (!next.TryAdd(item.id, (tag, host, item.upload, item.download)))
            {
                continue;
            }
            var known = _previous.TryGetValue(item.id, out var last) && last.Tag == tag
                && last.Up <= item.upload && last.Down <= item.download;
            var up = known ? item.upload - last.Up : item.upload;
            var down = known ? item.download - last.Down : item.download;
            if (known && up == 0 && down == 0)
            {
                continue;
            }
            var key = (tag, host);
            var row = totals.GetValueOrDefault(key) ?? new(tag, host, 0, 0, 0);
            totals[key] = new(tag, host, row.Connections + (known ? 0 : 1), row.Up + up, row.Down + down);
        }
        _previous = next;
        return totals.Values.ToList();
    }

    internal async Task RunAsync(int port, WebRouteUsage usage, WebProbeJournal journal,
        Func<WebRouteSettings> read, Func<string?> active, Action<WebStallEvidence> wake, CancellationToken ct)
    {
        var detector = new WebTrafficStall();
        using var api = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(2)
        };
        while (!ct.IsCancellationRequested)
        {
            var snapshot = read();
            var options = snapshot.Journal;
            var stall = snapshot.TrafficStall;
            var interval = stall.Enabled ? Math.Min(options.SampleSeconds, stall.WindowSeconds / 3) : options.SampleSeconds;
            if (options.Domains || stall.Enabled)
            {
                try
                {
                    var data = await api.GetFromJsonAsync<ClashConnections>($"http://{Global.Loopback}:{port}/connections", ct);
                    if (data?.connections == null)
                    {
                        detector.Reset();
                    }
                    else
                    {
                        var at = DateTimeOffset.Now;
                        var rows = Sample(data.connections);
                        if (detector.Observe(active(), rows, at, stall, interval) is { } signal && read().TrafficStall == stall)
                        {
                            wake(signal);
                        }
                        if (rows.Count > 0 && options.Domains && read().Journal.Domains)
                        {
                            journal.Append(true, at, options, new
                            {
                                Version = 1,
                                usage.Session,
                                At = at,
                                SampleSeconds = interval,
                                Exit = plan.Exit.Remarks,
                                Items = rows.Select(r => new { r.Tag, r.Host, r.Connections, r.Up, r.Down, Route = usage.Describe(r.Tag) })
                            });
                        }
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException)
                {
                    // Keep journal counters, but require a fresh observation window.
                    detector.Reset();
                }
            }
            else
            {
                detector.Reset();
                _previous.Clear();
            }
            await Task.Delay(TimeSpan.FromSeconds(options.Domains || stall.Enabled ? interval : 1), ct);
        }
    }
}
