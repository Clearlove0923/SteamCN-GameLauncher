using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace SteamCNGameLauncher.Services.Home;

internal sealed class HomeVideoMetrics
{
    private readonly List<double> _gaps = new();
    public double Percentile(double fraction)
    {
        if (_gaps.Count == 0) return 0;
        var sorted = _gaps.ToArray();
        Array.Sort(sorted);
        return sorted[(int)Math.Ceiling(sorted.Length * fraction) - 1];
    }
    public double MaxCopy { get; private set; }
    public double MaxPresent { get; private set; }
    public int Count { get; private set; }
    public int Late { get; private set; }
    public int EstimatedMissed { get; private set; }
    public double MaxGap { get; private set; }
    public double MaxLoopGap { get; private set; }
    public double MaxQueue { get; private set; }
    public double MaxDraw { get; private set; }
    public double MaxCallbackGap { get; private set; }
    public int Merged { get; private set; }
    public long Start { get; }
    private long _last;

    public HomeVideoMetrics(long start) => Start = start;

    public static double ParseRate(string details)
    {
        foreach (var line in details.Split('\n'))
        {
            if (!line.TrimStart().StartsWith("Stream #", StringComparison.Ordinal) || !line.Contains("Video:")) continue;
            var match = Regex.Match(line, @"\b(\d+(?:\.\d+)?) fps\b", RegexOptions.NonBacktracking);
            if (double.TryParse(match.Groups[1].Value, NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var rate) && rate is > 0 and <= 1000) return rate;
        }
        return 0;
    }

    public void Record(long now, double rate, bool wrapped, double queue, double draw, double callback, int merged, double copy = 0, double present = 0)
    {
        var gap = Stopwatch.GetElapsedTime(_last == 0 ? Start : _last, now).TotalMilliseconds;
        _last = now;
        Count++;
        _gaps.Add(gap);
        MaxCopy = Math.Max(MaxCopy, copy);
        MaxPresent = Math.Max(MaxPresent, present);
        MaxGap = Math.Max(MaxGap, gap);
        if (wrapped) MaxLoopGap = Math.Max(MaxLoopGap, gap);
        MaxQueue = Math.Max(MaxQueue, queue);
        MaxDraw = Math.Max(MaxDraw, draw);
        MaxCallbackGap = Math.Max(MaxCallbackGap, callback);
        Merged += merged;
        var intervals = gap * rate / 1000;
        if (intervals <= 1.6 || rate <= 0) return;
        Late++;
        EstimatedMissed += (int)Math.Round(intervals) - 1;
    }
}
