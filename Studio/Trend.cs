using System.Collections.Generic;

namespace AxisStudio;

internal sealed class Trend(string title, string unit)
{
    public string Title { get; } = title;
    public string Unit { get; } = unit;
    public List<double?> Samples { get; } = new(61);
    public double? Current => Samples.Count == 0 ? null : Samples[^1];

    public void Add(double? sample)
    {
        Samples.Add(sample is double n && double.IsFinite(n) ? n : null);
        if (Samples.Count > 60) Samples.RemoveAt(0);
    }
}
