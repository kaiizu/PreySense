using PreySense.Frontend.Controls;
using PreySense.Frontend.ViewModels;

namespace PreySense.Tests;

[TestClass]
public class TelemetryGraphTests
{
    private static List<TelemetryPoint> Points(params (double Seconds, double? Value)[] values) =>
        values.Select(v => new TelemetryPoint(v.Seconds, v.Value, null)).ToList();

    [TestMethod]
    public void TheNewestSegmentIsDrawnOnlyUpToNowAndInterpolated()
    {
        // Readings at 100 s (40) and 101 s (60); drawing at 100.5 s reaches halfway, value 50.
        var runs = TelemetryGraph.Trace(Points((100, 40), (101, 60)), now: 100.5, width: 600, p => p.Temperature, v => v);
        Assert.HasCount(1, runs);
        Assert.HasCount(2, runs[0]);
        Assert.AreEqual(600 - 0.5 / TelemetrySeries.WindowSeconds * 600, runs[0][0].X, 1e-9);
        Assert.AreEqual(600, runs[0][1].X, 1e-9, "The interpolated head sits on the right edge.");
        Assert.AreEqual(50, runs[0][1].Y, 1e-9);
    }

    [TestMethod]
    public void TheTimeAxisSlidesContinuously()
    {
        var points = Points((100, 40), (101, 60), (102, 50));
        double x1 = TelemetryGraph.Trace(points, 102.0, 600, p => p.Temperature, v => v)[0][0].X;
        double x2 = TelemetryGraph.Trace(points, 102.1, 600, p => p.Temperature, v => v)[0][0].X;
        Assert.AreEqual(-0.1 / TelemetrySeries.WindowSeconds * 600, x2 - x1, 1e-9, "A tenth of a second moves the line a tenth of a step.");
    }

    [TestMethod]
    public void MissingReadingsBreakTheLine()
    {
        var runs = TelemetryGraph.Trace(Points((100, 40), (101, 41), (102, null), (103, 45), (104, 46)), 104, 600,
            p => p.Temperature, v => v);
        Assert.HasCount(2, runs);
        Assert.HasCount(2, runs[0]);
        Assert.HasCount(2, runs[1]);
    }

    [TestMethod]
    public void SeriesKeepsAboutAMinute()
    {
        var series = new TelemetrySeries();
        int changes = 0;
        series.Changed += () => changes++;
        for (int i = 0; i < 200; i++) series.Add(i, 50, 10);
        Assert.IsLessThan(70, series.Points.Count);
        Assert.IsLessThanOrEqualTo(199 - TelemetrySeries.WindowSeconds, series.Points[1].Seconds);
        Assert.AreEqual(200, changes);
        series.Clear();
        Assert.IsEmpty(series.Points);
    }

    [TestMethod]
    public void TheGraphAnimatesOnlyWhileItIsShown()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var graph = new TelemetryGraph();
                Assert.IsFalse(graph.IsAnimating, "Not hosted yet.");
                using (var host = new System.Windows.Interop.HwndSource(
                    new System.Windows.Interop.HwndSourceParameters("graph test", 200, 60) { WindowStyle = 0 }) { RootVisual = graph })
                {
                    Pump();
                    Assert.AreEqual(System.Windows.SystemParameters.ClientAreaAnimation, graph.IsAnimating);
                    graph.Visibility = System.Windows.Visibility.Collapsed;
                    Assert.IsFalse(graph.IsAnimating, "A hidden graph must stop its timer (#95).");
                    graph.Visibility = System.Windows.Visibility.Visible;
                    Assert.AreEqual(System.Windows.SystemParameters.ClientAreaAnimation, graph.IsAnimating);
                }
                Pump();
                Assert.IsFalse(graph.IsAnimating, "Closing the window must stop the timer.");
            }
            catch (Exception ex) { failure = ex; }
            finally { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(20)));
        if (failure != null) throw new AssertFailedException(failure.Message, failure);

        static void Pump() => System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { },
            System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    [TestMethod]
    [DoNotParallelize]
    public void HiddenHistoryAsksForTemperaturesAndCpuUsageOnly()
    {
        PreySense.Core.Services.TelemetryCoordinator.Reset();
        try
        {
            PreySense.Core.Services.TelemetryCoordinator.SetDemand(PreySense.Core.Services.TelemetryDemand.GraphHistory, true);
            // No GPU usage while hidden: querying the NVIDIA device every second blocked the display switch back (issue #95).
            Assert.AreEqual(PreySense.Core.Services.TelemetryMetrics.Temperatures | PreySense.Core.Services.TelemetryMetrics.CpuUsage,
                PreySense.Core.Services.TelemetryCoordinator.RequestedMetrics);
            Assert.IsTrue(PreySense.Core.Services.TelemetryCoordinator.HasUiDemand, "Usage must come from a fresh sample.");
        }
        finally { PreySense.Core.Services.TelemetryCoordinator.Reset(); }
    }

    [TestMethod]
    public void HistoryIsKeptByDefault() =>
        Assert.IsTrue(new PreySense.Core.Configuration.GeneralConfig().KeepGraphHistory);

    [TestMethod]
    [DataRow(52, 12, "52°C · 12%")]
    [DataRow(52, null, "52°C")]
    [DataRow(null, 3, "3%")]
    [DataRow(null, null, "—")]
    public void GraphHeaderShowsTheReadingsItHas(int? temperature, int? usage, string expected) =>
        Assert.AreEqual(expected, MainViewModel.GraphText(temperature, usage));
}
