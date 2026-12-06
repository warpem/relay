using System.Globalization;
using Microsoft.AspNetCore.Components;
using Refund.Services.WarpTomo;

namespace Refund.Jobs.Ts.WarpTomo;

public partial class WarpTomoTimeline
{
    [Parameter, EditorRequired] public WarpTomoOverview Overview { get; set; }
    [Parameter] public EventCallback<int> OpenSeries { get; set; }
    [Parameter] public EventCallback OpenHistory { get; set; }

    private readonly string _uid = $"tl-{Guid.NewGuid():N}"[..11];
    private bool? _columns;
    private bool Columns => _columns ?? Overview.ColumnsByDefault;

    /// <summary>A stretch of one series' row, in absolute time so both views can place it. Band 0 spans the row; 1 and 2 are its upper and lower half.</summary>
    internal sealed record Bar(DateTime From, DateTime To, string Cls, string Lane, string Title, int Band);
    internal sealed record Row(WarpTomoTimelineRow Series, IReadOnlyList<Bar> Bars, string Title, DateTime? TomogramAt, DateTime? ParticlesAt, DateTime? End)
    {
        public bool Failed => Series.FailedStep != null;
        public string Problem => Failed ? "failed" : Series.Excluded ? "excluded" : null;
    }
    internal sealed record Mark(double X, string Cls, string Label, string Title, bool Opens, bool Line);

    private static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>
    /// A series' bars, on this computer's clock (<paramref name="zone"/>, when given): its tilt movies from the first to the
    /// last found, its wait for completion, each task from when a worker held it to when it was collected, and the time
    /// it is held at the checkpoint. A task collected before a worker was seen holding it spans its wait and its run, drawn
    /// apart from a run whose start was seen.
    /// </summary>
    internal static Row BuildRow(WarpTomoTimelineRow r, DateTime now, TimeZoneInfo zone = null)
    {
        string Clock(DateTime t) => WarpTomoText.Clock(t, zone);
        var bars = new List<Bar>();
        string who = $"#{r.Number} {r.Name}";
        if (r.FirstTiltAt is { } first && r.LastTiltAt is { } last)
        {
            bars.Add(new(first, last, "acq", "session", $"{who} · tilt movies found {Clock(first)}–{Clock(last)}", 0));
            DateTime? complete = r.CompletedAt ?? (r.Segments.Count == 0 ? now : null);
            if (complete is { } c && c > last) bars.Add(new(last, c, "wait", "session", r.CompletedAt != null ? $"{who} · complete {WarpTomoOverviewText.Span(c - last)} after its last tilt" : $"{who} · not complete yet", 0));
        }
        foreach (var s in r.Segments)
        {
            string lane = WarpTomoOverviewText.LaneClass(s.Lane);
            string cls = s.Outcome switch
            {
                WarpTomoRunOutcome.Open => s.StartedAt == null ? $"{lane} queued" : $"{lane} running",
                WarpTomoRunOutcome.Done => s.Current ? lane : $"{lane} old",
                WarpTomoRunOutcome.Failed => "failed",
                _ => $"{lane} old"
            };
            bool unseen = s.StartedAt == null && s.Outcome is not (WarpTomoRunOutcome.Open or WarpTomoRunOutcome.Discarded) && s.Lane.Length > 0;
            if (unseen) cls += " unseen";
            DateTime from = s.StartedAt ?? s.IssuedAt;
            string when = s.StartedAt is { } started
                ? $"issued {Clock(s.IssuedAt)}, ran {Clock(started)}–{Clock(s.End)} ({WarpTomoOverviewText.Span(s.End - started)})"
                : unseen ? $"issued {Clock(s.IssuedAt)}, collected {Clock(s.End)}, start not seen"
                : $"issued {Clock(s.IssuedAt)}, until {Clock(s.End)}";
            string where = s.Lane.Length > 0 ? $" · {s.Lane}" : "";
            bars.Add(new(from, s.End, cls, lane, $"{who} · {WarpTomoOverviewText.Stages(s.Stages)}{where} · {when} · {WarpTomoOverviewText.Outcome(s)}", s.Band));
        }
        if (r.HeldSince is { } held && held < now) bars.Add(new(held, now, "held", "session", $"{who} · held at the checkpoint since {Clock(held)}", 0));

        DateTime? Finished(string stage) => r.Segments.LastOrDefault(s => s.Current && s.Stages.Contains(stage))?.End;
        DateTime? tomogram = Finished("reconstruct"), particles = Finished("export");
        var ends = bars.Where(b => b.Cls != "acq" && b.Lane != "denoiser").Select(b => (DateTime?)b.To).ToArray();
        string title = $"{who}" + (r.FirstTiltAt is { } f && r.LastTiltAt is { } l ? $": tilt movies found {WarpTomoText.Day(f, zone)}–{Clock(l)}" : "")
            + (tomogram is { } t && r.LastTiltAt is { } lt ? $"; tomogram {WarpTomoOverviewText.Span(t - lt)} after the last tilt" : "")
            + (particles is { } p && r.LastTiltAt is { } lp ? $", particles after {WarpTomoOverviewText.Span(p - lp)}" : "")
            + (r.FailedStep is { } step ? $"; {WarpTomoText.Name(step)} failed" : "")
            + (r.Excluded ? "; excluded" : "");
        return new(r, bars, title, tomogram, particles, ends.Length > 0 ? ends.Max() : null);
    }

    // ---------- Wall clock ----------

    private ClockAxis _axis;
    private void SetSpan(IReadOnlyList<Row> rows)
    {
        var starts = rows.Select(r => r.Series.FirstTiltAt ?? r.Series.Segments.FirstOrDefault()?.IssuedAt).Where(t => t != null).Select(t => t.Value)
            .Concat(Overview.Marks.Where(m => m.Kind == WarpTomoMarkKind.Started).Select(m => m.At).Take(1)).ToArray();
        DateTime t1 = Overview.At, t0 = starts.Length > 0 ? starts.Min() : t1.AddHours(-1);
        if (t1 - t0 < TimeSpan.FromMinutes(2)) t0 = t1.AddMinutes(-2);
        _axis = ClockAxis.Of(Busy(rows), t0, t1);
    }
    private double X(DateTime t) => _axis.X(t);
    private static double BandY(int band) => band == 2 ? 5.3 : 1;
    private static double BandH(int band) => band == 0 ? 8 : 3.7;

    /// <summary>When the session had work: tilt movies arriving and tasks queued or running, not series waiting to complete or held.</summary>
    internal static IEnumerable<(DateTime From, DateTime To)> Busy(IEnumerable<Row> rows) =>
        rows.SelectMany(r => r.Bars).Where(b => b.Cls is not ("wait" or "held")).Select(b => (b.From, b.To));

    /// <summary>
    /// The wall-clock axis, 0–1000 from <see cref="T0"/> to <see cref="T1"/>: each idle stretch (no tilt movie arriving, no
    /// task queued or running) of at least <see cref="IdleCut"/>, less <see cref="IdleMargin"/> on either side, is cut to a
    /// break <see cref="BreakUnits"/> wide, and the rest shares the axis in proportion to its time.
    /// </summary>
    internal sealed class ClockAxis
    {
        internal static readonly TimeSpan IdleCut = TimeSpan.FromHours(1), IdleMargin = TimeSpan.FromMinutes(5);
        internal const double BreakUnits = 16;

        public DateTime T0 { get; }
        public DateTime T1 { get; }
        public IReadOnlyList<(DateTime From, DateTime To)> Cuts { get; }
        /// <summary>The time the axis shows, its cuts left out.</summary>
        public TimeSpan Shown { get; }
        private readonly double _unitsPerSecond;

        private ClockAxis(DateTime t0, DateTime t1, IReadOnlyList<(DateTime, DateTime)> cuts)
        {
            (T0, T1, Cuts) = (t0, t1, cuts);
            Shown = t1 - t0 - cuts.Aggregate(TimeSpan.Zero, (sum, c) => sum + (c.Item2 - c.Item1));
            _unitsPerSecond = (1000 - cuts.Count * BreakUnits) / Math.Max(1, Shown.TotalSeconds);
        }

        public static ClockAxis Of(IEnumerable<(DateTime From, DateTime To)> busy, DateTime t0, DateTime t1)
        {
            var cuts = new List<(DateTime, DateTime)>();
            DateTime idleFrom = t0;
            void Gap(DateTime until)
            {
                DateTime from = idleFrom == t0 ? t0 : idleFrom + IdleMargin, to = until - IdleMargin;
                if (to - from >= IdleCut) cuts.Add((from, to));
            }
            foreach (var (from, to) in busy.Select(b => (From: b.From < t0 ? t0 : b.From, To: b.To > t1 ? t1 : b.To)).Where(b => b.To >= b.From).OrderBy(b => b.From))
            {
                if (from > idleFrom) Gap(from);
                if (to > idleFrom) idleFrom = to;
            }
            if (t1 > idleFrom) Gap(t1);
            return new(t0, t1, cuts);
        }

        /// <summary>Where <paramref name="t"/> is on the axis; a time within a cut is placed proportionally within its break.</summary>
        public double X(DateTime t)
        {
            if (t <= T0) return 0;
            if (t >= T1) return 1000;
            double units = 0; DateTime cursor = T0;
            foreach (var (from, to) in Cuts)
            {
                if (t <= from) break;
                units += (from - cursor).TotalSeconds * _unitsPerSecond;
                if (t < to) return units + BreakUnits * (t - from).TotalSeconds / (to - from).TotalSeconds;
                units += BreakUnits; cursor = to;
            }
            return Math.Clamp(units + (t - cursor).TotalSeconds * _unitsPerSecond, 0, 1000);
        }

        /// <summary>The time from <paramref name="from"/> to <paramref name="to"/> outside the cuts.</summary>
        public TimeSpan Kept(DateTime from, DateTime to)
        {
            var kept = to - from;
            foreach (var (a, b) in Cuts)
                if (a < to && b > from) kept -= (b < to ? b : to) - (a > from ? a : from);
            return kept;
        }

        /// <summary>The cut containing <paramref name="t"/>, if any.</summary>
        public (DateTime From, DateTime To)? CutAt(DateTime t) => Cuts.Cast<(DateTime From, DateTime To)?>().FirstOrDefault(c => t >= c.Value.From && t < c.Value.To);
    }

    /// <summary>The marks in the span; labels that would collide keep their line and tooltip only, starts, stops and the checkpoint placed first.</summary>
    private List<Mark> Marks() => Marks(Overview.Marks, _axis);
    internal static List<Mark> Marks(IReadOnlyList<WarpTomoTimelineMark> all, ClockAxis axis, TimeZoneInfo zone = null)
    {
        string Clock(DateTime t) => WarpTomoText.Clock(t, zone);
        string When(DateTime t) => WarpTomoText.Day(t, zone);
        var marks = new List<Mark>();
        foreach (var m in all.Where(m => m.At >= axis.T0 && m.At <= axis.T1))
        {
            double x = axis.X(m.At);
            marks.Add(m.Kind switch
            {
                WarpTomoMarkKind.Started => new Mark(x, "start", $"started {Clock(m.At)}", $"Processing started {When(m.At)}", false, true),
                WarpTomoMarkKind.Stopped => new Mark(x, "stop", "stopped", $"Processing stopped {When(m.At)}" + (m.Text.Length > 0 ? $": {m.Text}" : ""), false, true),
                WarpTomoMarkKind.Checkpoint => new Mark(x, "cp", $"◆ {Clock(m.At)}", $"Tilt axis & defocus handedness settled {When(m.At)}: {m.Text}", false, true),
                WarpTomoMarkKind.Denoiser => new Mark(x, "dn", m.Text, $"Denoiser {m.Text} trained {When(m.At)}", false, true),
                _ => new Mark(x, "change", "▲", $"{When(m.At)} · {m.Text} · Setup › Applied changes", true, false)
            });
        }
        var placed = new List<(double From, double To)>();
        var result = new List<Mark>();
        foreach (var mark in marks.OrderBy(m => m.Cls == "change" ? 2 : m.Cls == "dn" ? 1 : 0).ThenBy(m => m.X))
        {
            if (mark.Cls == "change") { result.Add(mark); continue; }
            double width = LabelUnits(mark.Label);
            var extent = Edge(mark) switch { "edge-left" => (mark.X, mark.X + width), "edge-right" => (mark.X - width, mark.X), _ => (mark.X - width / 2, mark.X + width / 2) };
            bool room = placed.All(p => Apart(p, extent));
            result.Add(room ? mark : mark with { Label = "" });
            if (room) placed.Add(extent);
        }
        return result.OrderBy(m => m.X).ToList();
    }
    private static string Edge(Mark m) => m.X > 930 ? "edge-right" : m.X < 70 ? "edge-left" : null;

    // A label's width in axis units, sized for the narrowest plot the session view lays out (about 900 px).
    internal static double LabelUnits(string label) => label.Length * 7.5 + 4;
    private static bool Apart((double From, double To) a, (double From, double To) b) => a.To + 6 <= b.From || b.To + 6 <= a.From;

    /// <summary>
    /// Round times on this computer's clock along the axis, spaced by the time it shows: none within a cut or where its
    /// label would touch the break's, none in the last 13 % of the axis, which the end label needs, and none in the end's minute. A tick names
    /// its day where the day changes, or where it is not the end's day. <see cref="Tick.Late"/> ticks make room for the end
    /// label on a narrow axis.
    /// </summary>
    internal static List<Tick> Ticks(ClockAxis axis, TimeZoneInfo zone = null)
    {
        var span = axis.Shown;
        var step = span.TotalMinutes <= 10 ? TimeSpan.FromMinutes(1) : span.TotalMinutes <= 30 ? TimeSpan.FromMinutes(5) : span.TotalHours <= 1 ? TimeSpan.FromMinutes(10) : span.TotalHours <= 4 ? TimeSpan.FromMinutes(30) : span.TotalHours <= 12 ? TimeSpan.FromHours(1)
            : span.TotalHours <= 26 ? TimeSpan.FromHours(2) : span.TotalHours <= 50 ? TimeSpan.FromHours(4) : TimeSpan.FromHours(8);
        // Round on the local clock: a tick at a local hour, whatever the zone's offset from UTC.
        var offset = (zone ?? TimeZoneInfo.Local).GetUtcOffset(axis.T0);
        DateTime Next(DateTime after) => new(((after + offset).Ticks / step.Ticks + 1) * step.Ticks - offset.Ticks, DateTimeKind.Utc);
        var breaks = axis.Cuts.Select(c => { double x = axis.X(c.From) + BreakUnits / 2, w = LabelUnits(WarpTomoOverviewText.Span(c.To - c.From)); return (x - w / 2, x + w / 2); }).ToArray();
        DateTime endDay = WarpTomoText.Local(axis.T1, zone).Date, endMinute = Minute(axis.T1);
        var ticks = new List<Tick>();
        DateTime? previous = null;
        for (var t = Next(axis.T0); t < axis.T1; t += step)
        {
            if (axis.CutAt(t) is { } cut) { t = Next(cut.To) - step; continue; }
            double x = axis.X(t);
            if (x > 870) break;
            if (Minute(t) == endMinute) continue;
            var day = WarpTomoText.Local(t, zone).Date;
            bool named = previous is { } p ? p != day : day != endDay;
            string label = named ? WarpTomoText.Day(t, zone) : WarpTomoText.Clock(t, zone);
            double width = LabelUnits(label);
            if (!breaks.All(b => Apart(b, (x - width / 2, x + width / 2)))) continue;
            ticks.Add(new(x, label, x > 700));
            previous = day;
        }
        return ticks;
    }
    private const double BreakUnits = ClockAxis.BreakUnits;
    private static DateTime Minute(DateTime t) => new(t.Ticks / TimeSpan.TicksPerMinute * TimeSpan.TicksPerMinute, DateTimeKind.Utc);
    internal readonly record struct Tick(double X, string Label, bool Late);

    // ---------- Since last tilt ----------

    /// <summary>The widths the session timeline's series numbers are thinned at, px.</summary>
    private static readonly int[] LabelWidths = [480, 720, 960, 1280, 1600];

    /// <summary>
    /// The series numbers under the columns, each with the narrowest width it shows at ("w720": from 720 px; null: at any):
    /// failed and excluded columns always, then every 5th, 10th, 20th … column where it keeps 28 px from its neighbours and
    /// from a problem column. <paramref name="problems"/> marks the failed or excluded columns.
    /// </summary>
    internal static List<(int Index, string Cls)> ColumnLabels(IReadOnlyList<bool> problems)
    {
        int n = problems.Count;
        var problemAt = Enumerable.Range(0, n).Where(i => problems[i]).ToArray();
        var labels = problemAt.Select(i => (i, (string)null)).ToList();
        for (int i = 0; i < n; i++)
        {
            if (problems[i]) continue;
            int stride = i == 0 ? n : 0;
            for (int s = 5; s <= n; s *= 2) if ((i + 1) % s == 0) stride = s;
            if (stride == 0) continue;
            int room = problemAt.Length == 0 ? stride : Math.Min(stride, problemAt.Min(p => Math.Abs(p - i)));
            double needed = 28.0 * n / Math.Max(1, room) + 52;
            if (needed <= 400) labels.Add((i, null));
            else if (LabelWidths.FirstOrDefault(w => w >= needed) is var width and > 0) labels.Add((i, $"w{width}"));
        }
        return labels.OrderBy(l => l.Item1).ToList();
    }

    /// <summary>A round scale in minutes.</summary>
    internal static double NiceMinutes(double minutes)
    {
        foreach (double step in new double[] { 10, 15, 20, 30, 45, 60, 90, 120, 180, 240, 360, 480, 720, 1440 })
            if (minutes <= step) return step;
        return Math.Ceiling(minutes / 1440) * 1440;
    }
    private static string MinutesLabel(double minutes) => minutes >= 60 ? $"{minutes / 60:0.#} h" : $"{minutes:0} min";
}
