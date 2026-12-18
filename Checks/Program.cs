using System.Xml.Linq;
using AxisStudio;

static void Require(bool valid, string message)
{
    if (!valid) throw new InvalidOperationException(message);
}

var history = new Trend("CPU", "°C");
Require(history.Current is null && history.Samples.Min() is null, "Empty sample series");
history.Add(40);
history.Add(null);
history.Add(double.NaN);
history.Add(double.PositiveInfinity);
history.Add(50);
Require(history.Current == 50 && history.Samples.Count == 5, "Preserve gaps between readings");
Require(history.Samples.Min() == 40 && history.Samples.Max() == 50 && history.Samples.Average() == 45,
        "Missing data must not count toward statistics");
for (int i = 0; i < 70; i++) history.Add(i);
Require(history.Samples.Count == 60 && history.Samples[0] == 10 && history.Current == 69, "60 samples");
history.Add(null);
Require(history.Current is null, "Never display stale values as current");

var layout = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "MainWindow.xaml"));
XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
XNamespace wpf = layout.Root!.Name.Namespace;
var elements = layout.Descendants().Where(e => e.Attribute(x + "Name") != null)
    .ToDictionary(e => (string)e.Attribute(x + "Name")!);
void Options(string owner, params string[] options)
{
    var actual = elements[owner].Elements(wpf + "ComboBoxItem").Select(e => (string?)e.Attribute("Tag"));
    Require(actual.SequenceEqual(options), $"Missing or incompatible {owner} tag");
}
Options("TempSourceCombo", "Cpu", "Gpu", "MaxCpuGpu");
Options("CustomModeCombo", "Curve", "ManualFixed", "Auto");
Options("RecResolutionCombo", "Fhd1080p", "Qhd2K", "Native4K");
Options("RecFpsCombo", "30", "60");
var modes = layout.Descendants(wpf + "RadioButton")
    .Where(e => (string?)e.Attribute("Click") == "OnProfileModeClick")
    .Select(e => (string?)e.Attribute("Tag"));
Require(modes.SequenceEqual(["BiosAuto", "Silent", "Balanced", "Turbo", "FullSpeed", "Custom"]), "Fan modes");
Require(layout.Descendants(wpf + "Button").Any(e => (string?)e.Attribute("Click") == "OnRestoreBiosClick"),
        "Restore control");
Require((string?)elements["CurveEditor"].Attribute("Visibility") == "Collapsed", "Editor hidden until detection");
Console.WriteLine("Trend and XAML checks passed.");
