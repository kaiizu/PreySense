using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace PreySense.Frontend.Controls
{
    /// <summary>
    /// A small live graph of one <see cref="TelemetrySeries"/>: usage as a soft filled area and temperature as a line.
    /// It redraws 15 times a second while visible, with the time axis sliding continuously and drawn one second behind live,
    /// so each new reading is traced in progressively instead of jumping in. Curves are Catmull-Rom smoothed.
    /// With Windows animations off it redraws only when a reading arrives.
    /// </summary>
    public sealed class TelemetryGraph : FrameworkElement
    {
        /// <summary>Seconds the graph trails live readings, so the newest segment can be drawn in gradually.</summary>
        public const double DelaySeconds = 1.0;
        public const double MinTemperature = 30, MaxTemperature = 100;

        public static readonly DependencyProperty SeriesProperty = DependencyProperty.Register(
            nameof(Series), typeof(TelemetrySeries), typeof(TelemetryGraph),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnSeriesChanged));

        public static readonly DependencyProperty LineBrushProperty = DependencyProperty.Register(
            nameof(LineBrush), typeof(Brush), typeof(TelemetryGraph),
            new FrameworkPropertyMetadata(Brushes.DeepSkyBlue, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty UsageBrushProperty = DependencyProperty.Register(
            nameof(UsageBrush), typeof(Brush), typeof(TelemetryGraph),
            new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

        public TelemetrySeries? Series
        {
            get => (TelemetrySeries?)GetValue(SeriesProperty);
            set => SetValue(SeriesProperty, value);
        }

        public Brush LineBrush
        {
            get => (Brush)GetValue(LineBrushProperty);
            set => SetValue(LineBrushProperty, value);
        }

        /// <summary>Fill for the usage area; give it a low opacity.</summary>
        public Brush UsageBrush
        {
            get => (Brush)GetValue(UsageBrushProperty);
            set => SetValue(UsageBrushProperty, value);
        }

        /// <summary>Snapshot tests draw at this moment instead of the live clock.</summary>
        internal double? FixedTime { get; set; }

        // The axis slides only a few pixels a second, so 15 steps are each a fraction of a pixel. A subscription to
        // CompositionTarget.Rendering would redraw at the monitor's rate and keep WPF producing frames.
        private readonly DispatcherTimer _frames = new(DispatcherPriority.Render) { Interval = TimeSpan.FromSeconds(1.0 / 15) };

        internal bool IsAnimating => _frames.IsEnabled;

        public TelemetryGraph()
        {
            IsHitTestVisible = false;
            _frames.Tick += (_, _) => InvalidateVisual();
            Loaded += (_, _) => UpdateAnimation();
            Unloaded += (_, _) => StopAnimation();
            IsVisibleChanged += (_, _) =>
            {
                UpdateAnimation();
                if (IsVisible) InvalidateVisual();
            };
        }

        private static void OnSeriesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var graph = (TelemetryGraph)d;
            if (e.OldValue is TelemetrySeries old) old.Changed -= graph.OnReading;
            if (e.NewValue is TelemetrySeries series) series.Changed += graph.OnReading;
        }

        // Readings keep arriving while the window is hidden (KeepGraphHistory). Rendering a hidden window during
        // an NVIDIA Advanced Optimus switch keeps the panel on the dGPU after the game exits (#95), so a hidden
        // graph only records and redraws once it is shown again.
        private void OnReading()
        {
            if (!IsAnimating && IsVisible) InvalidateVisual();
        }

        private static bool AnimationsAllowed =>
            SystemParameters.ClientAreaAnimation && !Services.Motion.DisabledForSnapshots;

        private void UpdateAnimation()
        {
            bool shouldAnimate = IsLoaded && IsVisible && AnimationsAllowed;
            if (shouldAnimate) _frames.Start();
            else StopAnimation();
        }

        private void StopAnimation() => _frames.Stop();

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            var points = Series?.Points;
            if (w <= 0 || h <= 0 || points is null || points.Count == 0) return;

            double now = FixedTime ?? (IsAnimating ? TelemetrySeries.Now - DelaySeconds : points[^1].Seconds);
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h)));

            var usage = Trace(points, now, w, p => p.Usage, v => h - Math.Clamp(v, 0, 100) / 100.0 * (h - 1));
            foreach (var run in usage)
                if (run.Count > 1) dc.DrawGeometry(UsageBrush, null, Smooth(run, h, closeToBottom: true));

            var temperature = Trace(points, now, w, p => p.Temperature,
                v => h - 1 - (Math.Clamp(v, MinTemperature, MaxTemperature) - MinTemperature) / (MaxTemperature - MinTemperature) * (h - 3));
            var pen = new Pen(LineBrush, 1.6) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            foreach (var run in temperature)
                if (run.Count > 1) dc.DrawGeometry(null, pen, Smooth(run, h, closeToBottom: false));

            dc.Pop();
        }

        /// <summary>
        /// Screen points of one value up to <paramref name="now"/>, split where readings are missing. The last point is
        /// interpolated at <paramref name="now"/> between the readings around it, so the line grows smoothly.
        /// </summary>
        internal static List<List<Point>> Trace(IReadOnlyList<TelemetryPoint> points, double now, double width,
            Func<TelemetryPoint, double?> value, Func<double, double> y)
        {
            var runs = new List<List<Point>>();
            List<Point>? run = null;
            double X(double seconds) => (seconds - (now - TelemetrySeries.WindowSeconds)) / TelemetrySeries.WindowSeconds * width;

            for (int i = 0; i < points.Count; i++)
            {
                var p = points[i];
                if (p.Seconds > now)
                {
                    // Draw toward the next reading only as far as "now".
                    if (run is { Count: > 0 } && i > 0 && value(points[i - 1]) is double from && value(p) is double to)
                    {
                        double f = (now - points[i - 1].Seconds) / (p.Seconds - points[i - 1].Seconds);
                        if (f > 0) run.Add(new Point(X(now), y(from + (to - from) * Math.Clamp(f, 0, 1))));
                    }
                    break;
                }
                if (value(p) is double v)
                {
                    run ??= new List<Point>();
                    run.Add(new Point(X(p.Seconds), y(v)));
                }
                else if (run != null)
                {
                    runs.Add(run);
                    run = null;
                }
            }
            if (run != null) runs.Add(run);
            return runs;
        }

        /// <summary>Catmull-Rom curve through the points as cubic Béziers, optionally closed down to the bottom edge.</summary>
        private static StreamGeometry Smooth(List<Point> pts, double height, bool closeToBottom)
        {
            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                Point start = closeToBottom ? new Point(pts[0].X, height) : pts[0];
                ctx.BeginFigure(start, closeToBottom, closeToBottom);
                if (closeToBottom) ctx.LineTo(pts[0], false, false);
                for (int i = 0; i < pts.Count - 1; i++)
                {
                    Point p0 = pts[Math.Max(0, i - 1)], p1 = pts[i], p2 = pts[i + 1], p3 = pts[Math.Min(pts.Count - 1, i + 2)];
                    var c1 = new Point(p1.X + (p2.X - p0.X) / 6, Math.Clamp(p1.Y + (p2.Y - p0.Y) / 6, 0, height));
                    var c2 = new Point(p2.X - (p3.X - p1.X) / 6, Math.Clamp(p2.Y - (p3.Y - p1.Y) / 6, 0, height));
                    ctx.BezierTo(c1, c2, p2, true, true);
                }
                if (closeToBottom) ctx.LineTo(new Point(pts[^1].X, height), false, false);
            }
            geometry.Freeze();
            return geometry;
        }
    }
}
