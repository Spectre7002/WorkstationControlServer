using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;

namespace WorkstationControlServer.UI
{
    /// <summary>Одна лінія на графіку: назва, колір і значення.</summary>
    public sealed class ChartSeries
    {
        internal ChartSeries(string name, Color color, bool zeroIsGap)
        {
            Name = name;
            Color = color;
            ZeroIsGap = zeroIsGap;
        }

        public string Name { get; }

        public Color Color { get; }

        /// <summary>Нуль означає «датчика немає» — лінія має розрив, а не точку в нулі.</summary>
        public bool ZeroIsGap { get; }

        public IReadOnlyList<double> Values { get; internal set; } = Array.Empty<double>();
    }

    /// <summary>
    /// Живий графік без сторонніх бібліотек: сітка, підписи осей,
    /// нижня легенда, одна цифра поточного стану біля крайньої точки та лінії з кільцевого буфера.
    /// </summary>
    public sealed class LineChartControl : Control
    {
        private readonly struct LatestPointInfo
        {
            public LatestPointInfo(Color color, PointF location, double value)
            {
                Color = color;
                Location = location;
                Value = value;
            }

            public Color Color { get; }
            public PointF Location { get; }
            public double Value { get; }
        }

        private readonly List<ChartSeries> _series = new List<ChartSeries>();
        private Font? _titleFont;
        private Font? _labelFont;
        private Font? _pointFont;
        private Rectangle _lastPlotRect;
        private int _hoverOffsetFromRight = -1;

        public LineChartControl()
        {
            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw,
                true);

            DoubleBuffered = true;
            BackColor = Color.White;
            Capacity = 300;
            YMin = 0;
            YMax = 100;
            YStep = 20;
            RebuildFonts();
        }

        public string Title { get; set; } = string.Empty;

        /// <summary>Одиниці вимірювання біля цифр (наприклад, " °C" або "%").</summary>
        public string UnitSuffix { get; set; } = string.Empty;

        /// <summary>Скільки останніх замірів показувати (вікно часу).</summary>
        public int Capacity { get; set; }

        public double YMin { get; set; }

        public double YMax { get; set; }

        public double YStep { get; set; }

        public ChartSeries AddSeries(string name, Color color, bool zeroIsGap = false)
        {
            ChartSeries series = new ChartSeries(name, color, zeroIsGap);
            _series.Add(series);
            return series;
        }

        public void SetValues(int seriesIndex, IReadOnlyList<double> values)
        {
            if (seriesIndex < 0 || seriesIndex >= _series.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(seriesIndex));
            }

            _series[seriesIndex].Values = values ?? Array.Empty<double>();
            Invalidate();
        }

        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            RebuildFonts();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);

            if (_lastPlotRect.Width > 0 && _lastPlotRect.Contains(e.Location))
            {
                int capacity = Math.Max(2, Capacity);
                double ratioFromRight = (_lastPlotRect.Right - e.X) / (double)_lastPlotRect.Width;
                int offset = Math.Clamp((int)Math.Round(ratioFromRight * (capacity - 1)), 0, capacity - 1);

                if (_hoverOffsetFromRight != offset)
                {
                    _hoverOffsetFromRight = offset;
                    Invalidate();
                }
            }
            else if (_hoverOffsetFromRight != -1)
            {
                _hoverOffsetFromRight = -1;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);

            if (_hoverOffsetFromRight != -1)
            {
                _hoverOffsetFromRight = -1;
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);

            Graphics graphics = e.Graphics;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.Clear(BackColor);

            if (ClientSize.Width < 120 || ClientSize.Height < 105)
            {
                return;
            }

            Font titleFont = _titleFont ?? Font;
            Font labelFont = _labelFont ?? Font;
            Font pointFont = _pointFont ?? labelFont;
            Color textColor = Color.FromArgb(55, 55, 55);
            Color mutedColor = Color.FromArgb(110, 110, 110);

            int topCursor = 6;
            if (!string.IsNullOrEmpty(Title))
            {
                Size titleSize = TextRenderer.MeasureText(
                    graphics,
                    Title,
                    titleFont,
                    Size.Empty,
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);

                TextRenderer.DrawText(
                    graphics,
                    Title,
                    titleFont,
                    new Point(10, topCursor),
                    textColor,
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);

                topCursor += titleSize.Height + 6;
            }

            int axisLabelHeight = TextRenderer.MeasureText(
                graphics,
                "-300 с",
                labelFont,
                Size.Empty,
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Height;

            int legendHeight = _series.Count > 0
                ? TextRenderer.MeasureText(
                    graphics,
                    "Ag",
                    pointFont,
                    Size.Empty,
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Height + 2
                : 0;

            const int axisTopGap = 4;
            const int legendTopGap = 6;
            const int bottomPadding = 4;

            int bottomReserve = _series.Count > 0
                ? axisTopGap + axisLabelHeight + legendTopGap + legendHeight + bottomPadding
                : axisTopGap + axisLabelHeight + bottomPadding;

            int plotLeft = 48;
            int plotTop = Math.Max(topCursor + 4, 12);
            int plotRight = ClientSize.Width - 24;
            int plotBottom = ClientSize.Height - bottomReserve;

            Rectangle plot = Rectangle.FromLTRB(plotLeft, plotTop, plotRight, plotBottom);
            _lastPlotRect = plot;

            if (plot.Width <= 0 || plot.Height <= 0)
            {
                return;
            }

            DrawGrid(graphics, plot, labelFont, mutedColor, axisTopGap);

            using (Pen border = new Pen(Color.FromArgb(205, 210, 218)))
            {
                graphics.DrawRectangle(border, plot);
            }

            if (_series.Count > 0)
            {
                int legendTop = plot.Bottom + axisTopGap + axisLabelHeight + legendTopGap;
                DrawBottomLegend(graphics, plot, pointFont, legendTop, legendHeight);
            }

            List<LatestPointInfo> latestPoints = new List<LatestPointInfo>(_series.Count);

            for (int i = 0; i < _series.Count; i++)
            {
                if (DrawSeries(graphics, _series[i], plot, out LatestPointInfo latest))
                {
                    latestPoints.Add(latest);
                }
            }

            if (latestPoints.Count == 0)
            {
                TextRenderer.DrawText(
                    graphics,
                    "Немає даних",
                    titleFont,
                    plot,
                    Color.FromArgb(150, 150, 150),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
            else
            {
                DrawLatestPointLabels(graphics, latestPoints, plot, pointFont);

                if (_hoverOffsetFromRight >= 0)
                {
                    DrawHoverOverlay(graphics, plot, pointFont);
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _titleFont?.Dispose();
                _labelFont?.Dispose();
                _pointFont?.Dispose();
            }

            base.Dispose(disposing);
        }

        private void RebuildFonts()
        {
            Font? oldTitle = _titleFont;
            Font? oldLabel = _labelFont;
            Font? oldPoint = _pointFont;

            _titleFont = new Font(Font, FontStyle.Bold);
            _labelFont = new Font(Font.FontFamily, Math.Max(7F, Font.Size * 0.78F), FontStyle.Regular);
            _pointFont = new Font(Font.FontFamily, Math.Max(7.5F, Font.Size * 0.85F), FontStyle.Bold);

            oldTitle?.Dispose();
            oldLabel?.Dispose();
            oldPoint?.Dispose();
            Invalidate();
        }

        private void DrawBottomLegend(Graphics graphics, Rectangle plot, Font font, int top, int itemHeight)
        {
            if (_series.Count == 0)
            {
                return;
            }

            const int lineWidth = 18;
            const int lineTextGap = 6;
            const int itemGap = 24;

            int[] nameWidths = new int[_series.Count];
            int totalWidth = 0;

            for (int i = 0; i < _series.Count; i++)
            {
                int w = TextRenderer.MeasureText(
                    graphics,
                    _series[i].Name,
                    font,
                    Size.Empty,
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
                nameWidths[i] = w;
                totalWidth += lineWidth + lineTextGap + w + (i < _series.Count - 1 ? itemGap : 0);
            }

            int x = Math.Max(10, plot.Left + (plot.Width - totalWidth) / 2);
            int y = top;

            for (int i = 0; i < _series.Count; i++)
            {
                ChartSeries series = _series[i];

                using (Pen pen = new Pen(series.Color, 3F))
                {
                    graphics.DrawLine(pen, x, y + itemHeight / 2, x + lineWidth, y + itemHeight / 2);
                }

                TextRenderer.DrawText(
                    graphics,
                    series.Name,
                    font,
                    new Point(x + lineWidth + lineTextGap, y),
                    series.Color,
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);

                x += lineWidth + lineTextGap + nameWidths[i] + itemGap;
            }
        }

        private void DrawGrid(Graphics graphics, Rectangle plot, Font font, Color color, int axisTopGap)
        {
            using (Pen gridPen = new Pen(Color.FromArgb(232, 235, 240)))
            {
                double step = YStep > 0 ? YStep : 20;
                for (double value = YMin; value <= YMax + 0.001; value += step)
                {
                    float y = MapY(value, plot);
                    graphics.DrawLine(gridPen, plot.Left, y, plot.Right, y);

                    string label = FormatValue(value);
                    Size labelSize = TextRenderer.MeasureText(
                        graphics,
                        label,
                        font,
                        Size.Empty,
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);

                    TextRenderer.DrawText(
                        graphics,
                        label,
                        font,
                        new Point(plot.Left - labelSize.Width - 7, (int)y - labelSize.Height / 2),
                        color,
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                }

                // Вертикальні лінії кожні 60 замірів — одна хвилина.
                int markers = 60;
                int capacity = Math.Max(2, Capacity);
                for (int offset = 0; offset <= capacity; offset += markers)
                {
                    float x = plot.Right - (float)offset / (capacity - 1) * plot.Width;
                    graphics.DrawLine(gridPen, x, plot.Top, x, plot.Bottom);

                    string label = offset == 0 ? "0" : "-" + offset.ToString(CultureInfo.InvariantCulture) + " с";
                    Size labelSize = TextRenderer.MeasureText(
                        graphics,
                        label,
                        font,
                        Size.Empty,
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);

                    TextRenderer.DrawText(
                        graphics,
                        label,
                        font,
                        new Point((int)x - labelSize.Width / 2, plot.Bottom + axisTopGap),
                        color,
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                }
            }
        }

        private bool DrawSeries(Graphics graphics, ChartSeries series, Rectangle plot, out LatestPointInfo latestPoint)
        {
            latestPoint = default;
            int count = series.Values.Count;
            if (count == 0)
            {
                return false;
            }

            int capacity = Math.Max(2, Capacity);
            int visible = Math.Min(capacity, count);
            int start = count - visible;
            float step = (float)plot.Width / (capacity - 1);

            bool hasValid = false;
            PointF lastLoc = PointF.Empty;
            double lastVal = 0;

            using (Pen pen = new Pen(series.Color, 2F) { LineJoin = LineJoin.Round })
            using (SolidBrush brush = new SolidBrush(series.Color))
            {
                List<PointF> segment = new List<PointF>(visible);

                for (int i = 0; i < visible; i++)
                {
                    double value = series.Values[start + i];

                    if (series.ZeroIsGap && value <= 0)
                    {
                        FlushSegment(graphics, pen, brush, segment);
                        continue;
                    }

                    int offsetFromRight = visible - 1 - i;
                    float x = plot.Right - offsetFromRight * step;
                    float y = MapY(value, plot);
                    PointF point = new PointF(x, y);

                    segment.Add(point);
                    hasValid = true;
                    lastLoc = point;
                    lastVal = value;
                }

                FlushSegment(graphics, pen, brush, segment);
            }

            if (!hasValid)
            {
                return false;
            }

            latestPoint = new LatestPointInfo(series.Color, lastLoc, lastVal);
            return true;
        }

        private void DrawLatestPointLabels(
            Graphics graphics,
            List<LatestPointInfo> points,
            Rectangle plot,
            Font pointFont)
        {
            List<RectangleF> placedLabels = new List<RectangleF>(points.Count);

            using (Pen whiteRing = new Pen(Color.White, 1.5F))
            {
                for (int i = 0; i < points.Count; i++)
                {
                    LatestPointInfo pt = points[i];
                    using (SolidBrush dotBrush = new SolidBrush(pt.Color))
                    {
                        const float radius = 3.5F;
                        graphics.FillEllipse(dotBrush, pt.Location.X - radius, pt.Location.Y - radius, radius * 2F, radius * 2F);
                        graphics.DrawEllipse(whiteRing, pt.Location.X - radius, pt.Location.Y - radius, radius * 2F, radius * 2F);
                    }
                }
            }

            using (SolidBrush bgBrush = new SolidBrush(Color.FromArgb(236, 255, 255, 255)))
            {
                for (int i = 0; i < points.Count; i++)
                {
                    LatestPointInfo pt = points[i];
                    string text = FormatValueWithUnit(pt.Value);
                    Size textSize = TextRenderer.MeasureText(
                        graphics,
                        text,
                        pointFont,
                        Size.Empty,
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);

                    bool hasNeighborAbove = false;
                    for (int j = 0; j < points.Count; j++)
                    {
                        if (i != j &&
                            Math.Abs(points[j].Location.X - pt.Location.X) < 35F &&
                            points[j].Location.Y < pt.Location.Y &&
                            pt.Location.Y - points[j].Location.Y < textSize.Height + 18F)
                        {
                            hasNeighborAbove = true;
                            break;
                        }
                    }

                    float centeredX = Math.Clamp(
                        pt.Location.X - textSize.Width / 2F,
                        plot.Left + 2F,
                        ClientSize.Width - textSize.Width - 3F);

                    float aboveY = pt.Location.Y - textSize.Height - 6F;
                    float belowY = pt.Location.Y + 6F;
                    float leftX = Math.Max(plot.Left + 2F, pt.Location.X - textSize.Width - 7F);
                    float midY = Math.Clamp(
                        pt.Location.Y - textSize.Height / 2F,
                        plot.Top + 1F,
                        plot.Bottom - textSize.Height - 1F);

                    RectangleF[] candidates = hasNeighborAbove
                        ? new[]
                        {
                            new RectangleF(centeredX, belowY, textSize.Width, textSize.Height),
                            new RectangleF(leftX, midY, textSize.Width, textSize.Height),
                            new RectangleF(centeredX, aboveY, textSize.Width, textSize.Height)
                        }
                        : new[]
                        {
                            new RectangleF(centeredX, aboveY, textSize.Width, textSize.Height),
                            new RectangleF(centeredX, belowY, textSize.Width, textSize.Height),
                            new RectangleF(leftX, midY, textSize.Width, textSize.Height)
                        };

                    RectangleF chosen = RectangleF.Empty;
                    for (int c = 0; c < candidates.Length; c++)
                    {
                        RectangleF cand = candidates[c];
                        if (cand.Top < plot.Top - 2F || cand.Bottom > plot.Bottom + 3F)
                        {
                            continue;
                        }

                        if (!IntersectsAny(cand, placedLabels))
                        {
                            chosen = cand;
                            break;
                        }
                    }

                    if (chosen.IsEmpty)
                    {
                        chosen = new RectangleF(leftX, midY, textSize.Width, textSize.Height);
                    }

                    placedLabels.Add(chosen);
                    graphics.FillRectangle(bgBrush, chosen.X - 1F, chosen.Y, chosen.Width + 2F, chosen.Height);

                    TextRenderer.DrawText(
                        graphics,
                        text,
                        pointFont,
                        new Point((int)Math.Round(chosen.X), (int)Math.Round(chosen.Y)),
                        pt.Color,
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                }
            }
        }

        private void DrawHoverOverlay(Graphics graphics, Rectangle plot, Font pointFont)
        {
            int capacity = Math.Max(2, Capacity);
            float step = (float)plot.Width / (capacity - 1);
            float hx = plot.Right - _hoverOffsetFromRight * step;

            if (hx < plot.Left || hx > plot.Right)
            {
                return;
            }

            using (Pen cursorPen = new Pen(Color.FromArgb(165, 175, 190), 1F) { DashStyle = DashStyle.Dash })
            {
                graphics.DrawLine(cursorPen, hx, plot.Top, hx, plot.Bottom);
            }

            List<(string Text, Color Color)> entries = new List<(string, Color)>();

            for (int s = 0; s < _series.Count; s++)
            {
                ChartSeries series = _series[s];
                int count = series.Values.Count;
                int index = count - 1 - _hoverOffsetFromRight;
                if (index < 0 || index >= count)
                {
                    continue;
                }

                double val = series.Values[index];
                if (series.ZeroIsGap && val <= 0)
                {
                    continue;
                }

                float hy = MapY(val, plot);
                using (SolidBrush dotBrush = new SolidBrush(series.Color))
                using (Pen ringPen = new Pen(Color.White, 1.5F))
                {
                    graphics.FillEllipse(dotBrush, hx - 4F, hy - 4F, 8F, 8F);
                    graphics.DrawEllipse(ringPen, hx - 4F, hy - 4F, 8F, 8F);
                }

                entries.Add((series.Name + ": " + FormatValueWithUnit(val), series.Color));
            }

            if (entries.Count == 0)
            {
                return;
            }

            const int padX = 7;
            const int padY = 4;
            const int gap = 12;

            int totalWidth = padX * 2;
            int maxHeight = 0;

            for (int i = 0; i < entries.Count; i++)
            {
                Size sz = TextRenderer.MeasureText(
                    graphics,
                    entries[i].Text,
                    pointFont,
                    Size.Empty,
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                totalWidth += sz.Width + (i < entries.Count - 1 ? gap : 0);
                if (sz.Height > maxHeight)
                {
                    maxHeight = sz.Height;
                }
            }

            int boxHeight = maxHeight + padY * 2;
            int boxX = Math.Clamp((int)Math.Round(hx - totalWidth / 2F), plot.Left + 2, plot.Right - totalWidth - 2);
            int boxY = plot.Top + 4;

            using (SolidBrush bg = new SolidBrush(Color.FromArgb(242, 26, 29, 36)))
            {
                graphics.FillRectangle(bg, boxX, boxY, totalWidth, boxHeight);
            }

            int curX = boxX + padX;
            for (int i = 0; i < entries.Count; i++)
            {
                TextRenderer.DrawText(
                    graphics,
                    entries[i].Text,
                    pointFont,
                    new Point(curX, boxY + padY),
                    entries[i].Color,
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);

                Size sz = TextRenderer.MeasureText(
                    graphics,
                    entries[i].Text,
                    pointFont,
                    Size.Empty,
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                curX += sz.Width + gap;
            }
        }

        private static bool IntersectsAny(RectangleF rect, List<RectangleF> list)
        {
            RectangleF padded = new RectangleF(rect.X - 2F, rect.Y - 1F, rect.Width + 4F, rect.Height + 2F);
            for (int i = 0; i < list.Count; i++)
            {
                if (padded.IntersectsWith(list[i]))
                {
                    return true;
                }
            }

            return false;
        }

        private static void FlushSegment(Graphics graphics, Pen pen, Brush brush, List<PointF> segment)
        {
            if (segment.Count >= 2)
            {
                graphics.DrawLines(pen, segment.ToArray());
            }
            else if (segment.Count == 1)
            {
                PointF point = segment[0];
                graphics.FillEllipse(brush, point.X - 2.5F, point.Y - 2.5F, 5F, 5F);
            }

            segment.Clear();
        }

        private float MapY(double value, Rectangle plot)
        {
            double range = YMax - YMin;
            if (range <= 0)
            {
                return plot.Bottom;
            }

            double clamped = Math.Clamp(value, YMin, YMax);
            double ratio = (clamped - YMin) / range;
            return (float)(plot.Bottom - ratio * plot.Height);
        }

        private string FormatValue(double value)
        {
            return YStep >= 1
                ? value.ToString("0", CultureInfo.InvariantCulture)
                : value.ToString("0.0", CultureInfo.InvariantCulture);
        }

        private string FormatValueWithUnit(double value)
        {
            return string.IsNullOrEmpty(UnitSuffix)
                ? FormatValue(value)
                : FormatValue(value) + UnitSuffix;
        }
    }
}