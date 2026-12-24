namespace ServiceLib.Services;

// Core messages describe failures while opening an outbound. Only HTTP responses
// read by the probe client can establish that the destination itself was busy.
public sealed class WebRouteFailureMonitor
{
    private readonly Queue<long> _recent = new();
    private string? _tag;
    private long _nextCheck;

    public static bool TryParse(string line, out string tag, out int status)
    {
        tag = "";
        status = 0;
        const string marker = "using outbound/shadowsocks[";
        var start = line.LastIndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
        {
            return false;
        }
        start += marker.Length;
        const int length = 20; // e2e- plus 16 hex digits
        if (line.Length <= start + length || !line.AsSpan(start).StartsWith("e2e-"))
        {
            return false;
        }
        var suffix = line.AsSpan(start + length).TrimEnd();
        status = suffix switch
        {
            "]: unexpected HTTP response status: 503" => 503,
            "]: unexpected HTTP response status: 429" => 429,
            _ => 0
        };
        if (status == 0)
        {
            return false;
        }
        tag = line.Substring(start, length);
        return true;
    }

    // A burst only requests a fresh round. It never changes scores or the selector.
    public bool ShouldRecheck(string tag, string? active, long nowMs)
    {
        if (tag != active)
        {
            return false;
        }
        lock (_recent)
        {
            if (tag != _tag)
            {
                _tag = tag;
                _recent.Clear();
                _nextCheck = 0;
            }
            if (nowMs < _nextCheck)
            {
                return false;
            }
            while (_recent.TryPeek(out var first) && nowMs - first > 15000)
            {
                _recent.Dequeue();
            }
            _recent.Enqueue(nowMs);
            if (_recent.Count < 3)
            {
                return false;
            }
            _recent.Clear();
            _nextCheck = nowMs + 60000;
            return true;
        }
    }
}
