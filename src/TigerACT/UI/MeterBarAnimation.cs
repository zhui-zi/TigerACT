using TigerACT.Meter;

namespace TigerACT.UI;

internal sealed class MeterBarAnimation
{
    private readonly record struct Bar(float From, float Target, double Start)
    {
        public float At(double now)
        {
            const double duration = 0.16;
            if (From == Target || now >= Start + duration) return Target;
            var t = (float)((now - Start) / duration);
            return float.Lerp(From, Target, t * (2f - t));
        }
    }

    private readonly Dictionary<string, Bar> previous = new(StringComparer.OrdinalIgnoreCase);
    private Bar[] bars = [];
    private MeterFrame? source;
    private (Guid?, MeterSortMode, DpsMetric, MeterDisplayScope) key;
    private double time;

    public float this[int index] => bars[index].At(time);

    public void Update(MeterFrame frame, Guid? encounterId, MeterSettings settings, double now)
    {
        time = now;
        var nextKey = (encounterId, settings.SortMode, settings.DpsMetric, settings.DisplayScope);
        if (ReferenceEquals(frame, source) && key == nextKey) return;

        // Remap by actor only on refresh. Draws use the current row index.
        if (source != null && key == nextKey)
        {
            for (var i = 0; i < source.Lines.Length; i++)
                if (!string.IsNullOrEmpty(source.Lines[i].Id)) previous[source.Lines[i].Id] = bars[i];
        }
        if (bars.Length < frame.Lines.Length) bars = new Bar[frame.Lines.Length];
        for (var i = 0; i < frame.Lines.Length; i++)
        {
            ref readonly var line = ref frame.Lines[i];
            if (string.IsNullOrEmpty(line.Id) || !previous.TryGetValue(line.Id, out var bar))
                bar = new(line.Fraction, line.Fraction, now);
            else if (bar.Target != line.Fraction)
                bar = new(bar.At(now), line.Fraction, now);
            bars[i] = bar;
        }
        previous.Clear();
        source = frame;
        key = nextKey;
    }
}
