using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace WebUtau.ServiceCore;

public sealed class ServiceMetrics {
    private readonly ConcurrentDictionary<string, long> counters = new();
    private static void Check(string name) {
        if (!Regex.IsMatch(name, @"^[a-zA-Z_][a-zA-Z0-9_]*\z")) throw new ArgumentException("指标名无效");
    }
    public void Increment(string name) {
        Check(name);
        counters.AddOrUpdate(name + "_total", 1, (_, n) => n + 1);
    }
    public void Observe(string name, TimeSpan elapsed) {
        Check(name);
        counters.AddOrUpdate(name + "_seconds_count", 1, (_, n) => n + 1);
        counters.AddOrUpdate(name + "_seconds_sum", elapsed.Ticks, (_, n) => n + elapsed.Ticks);
    }
    public string Export() {
        var text = new StringBuilder();
        foreach (var (name, value) in counters.OrderBy(x => x.Key)) {
            var number = name.EndsWith("_sum") ? value / (double)TimeSpan.TicksPerSecond : value;
            text.Append(FormattableString.Invariant($"# TYPE webutau_{name} counter\nwebutau_{name} {number}\n"));
        }
        return text.ToString();
    }
}
