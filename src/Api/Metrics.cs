using System.Globalization;
using System.Text;

namespace LoanReview.Api;

// A tiny Prometheus text-format writer, so the service needs no metrics package.
// Every series is a counter. A series is a metric name plus its labels, e.g.
//   http_requests_total{method="GET",route="/healthz",status="200"}
public sealed class Metrics
{
    private readonly object _lock = new();
    private readonly SortedDictionary<string, double> _series = new(StringComparer.Ordinal);

    public void Add(string name, double amount = 1, params (string Key, string Value)[] labels)
    {
        var key = labels.Length == 0
            ? name
            : name + "{" + string.Join(",", labels.Select(l => $"{l.Key}=\"{Escape(l.Value)}\"")) + "}";
        lock (_lock) _series[key] = _series.GetValueOrDefault(key) + amount;
    }

    // One finished HTTP request. The route is the pattern (e.g. /v1/applications/{id:guid}), never the real path,
    // so the number of series stays small.
    public void ObserveRequest(string method, string route, int status, double seconds)
    {
        var labels = new[] { ("method", method), ("route", route), ("status", status.ToString(CultureInfo.InvariantCulture)) };
        Add("http_requests_total", 1, labels);
        Add("http_request_duration_seconds_sum", seconds, labels);
        Add("http_request_duration_seconds_count", 1, labels);
    }

    public string Render()
    {
        var sb = new StringBuilder();
        lock (_lock)
        {
            string? lastName = null;
            foreach (var (key, value) in _series)
            {
                var name = key.Contains('{') ? key[..key.IndexOf('{')] : key;
                if (name != lastName)
                {
                    sb.Append("# TYPE ").Append(name).Append(" counter\n");
                    lastName = name;
                }
                sb.Append(key).Append(' ').Append(value.ToString("R", CultureInfo.InvariantCulture)).Append('\n');
            }
        }
        return sb.ToString();
    }

    // Label values may not contain a raw backslash, quote or newline.
    private static string Escape(string v) =>
        v.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");
}
