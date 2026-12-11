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
    /// Простий живий графік без сторонніх бібліотек: сітка, підписи осей,
    /// легенда та лінії з кільцевого буфера. Оновлюється викликом SetValues.
    /// </summary>
    public sealed class LineChartControl : Control
    {
        private readonly List<ChartSeries> _series = new List<ChartSeries>();
        private Font? _titleFont;
        private Font? _labelFont;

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

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);

            Graphics graphics = e.Graphics;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.Clear(BackColor);

            if (ClientSize.Width < 120 || ClientSize.Height < 90)
            {
                return;
            }

            Font titleFont = _titleFont ?? Font;
            Font labelFont = _labelFont ?? Font;
            Color textColor = Color.FromArgb(55, 55, 55);
            Color mutedColor = Color.FromArgb(110, 110, 110);

            int titleHeight = 0;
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
                    new Point(10, 6),
                    textColor,
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);

                titleHeight = titleSize.Height;
            }

            int legendHeight = DrawLegend(graphics, labelFont, 8 + titleHeight, mutedColor);
            int plotLeft = 52;
            int plotTop = Math.Max(8 + titleHeight + legendHeight + 8, 34);
            int plotRight = ClientSize.Width - 14;
            int plotBottom = ClientSize.Height - 28;

            Rectangle plot = Rectangle.FromLTRB(plotLeft, plotTop, plotRight, plotBottom);
            if (plot.Width <= 0 || plot.Height <= 0)
            {
                return;
            }

            DrawGrid(graphics, plot, labelFont, mutedColor);

            using (Pen border = new Pen(Color.FromArgb(170, 170, 170)))
            {
                graphics.DrawRectangle(border, plot);
            }

            bool hasData = false;
            for (int i = 0; i < _series.Count; i++)
            {
                if (_series[i].Values.Count > 0)
                {
                    hasData = true;
                }

                DrawSeries(graphics, _series[i], plot);
            }

            if (!hasData)
            {
                TextRenderer.DrawText(
                    graphics,
                    "Немає даних",
                    titleFont,
                    plot,
                    Color.FromArgb(150, 150, 150),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _titleFont?.Dispose();
                _labelFont?.Dispose();
            }

            base.Dispose(disposing);
        }

        private void RebuildFonts()
        {
            Font? oldTitle = _titleFont;
            Font? oldLabel = _labelFont;

            _titleFont = new Font(Font, FontStyle.Bold);
            _labelFont = new Font(Font.FontFamily, Math.Max(7F, Font.Size * 0.78F), FontStyle.Regular);

            oldTitle?.Dispose();
            oldLabel?.Dispose();
            Invalidate();
        }

        private int DrawLegend(Graphics graphics, Font font, int top, Color color)
        {
            if (_series.Count == 0)
            {
                return 0;
            }

            Size textSize = TextRenderer.MeasureText(
                graphics,
                "Ag",
                font,
                Size.Empty,
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            int itemHeight = textSize.Height + 2;
            int x = 10;
            int y = top;

            foreach (ChartSeries series in _series)
            {
                using (Pen pen = new Pen(series.Color, 3F))
                {
                    graphics.DrawLine(pen, x, y + itemHeight / 2, x + 20, y + itemHeight / 2);
                }

                TextRenderer.DrawText(
                    graphics,
                    series.Name,
                    font,
                    new Point(x + 26, y),
                    color,
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);

                Size nameSize = TextRenderer.MeasureText(
                    graphics,
                    series.Name,
                    font,
                    Size.Empty,
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);

                x += 26 + nameSize.Width + 22;
            }

            return itemHeight;
        }

        private void DrawGrid(Graphics graphics, Rectangle plot, Font font, Color color)
        {
            using (Pen gridPen = new Pen(Color.FromArgb(225, 225, 225)))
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
                        new Point(plot.Left - labelSize.Width - 8, (int)y - labelSize.Height / 2),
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
                        new Point((int)x - labelSize.Width / 2, plot.Bottom + 6),
                        color,
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                }
            }
        }

        private void DrawSeries(Graphics graphics, ChartSeries series, Rectangle plot)
        {
            int count = series.Values.Count;
            if (count == 0)
            {
                return;
            }

            int capacity = Math.Max(2, Capacity);
            int visible = Math.Min(capacity, count);
            int start = count - visible;
            float step = (float)plot.Width / (capacity - 1);

            using (Pen pen = new Pen(series.Color, 2F) { LineJoin = LineJoin.Round })
            using (SolidBrush brush = new SolidBrush(series.Color))
            {
                List<PointF> segment = new List<PointF>(visible);
                PointF? lastVisible = null;

                for (int i = 0; i < visible; i++)
                {
                    double value = series.Values[start + i];

                    if (series.ZeroIsGap && value <= 0)
                    {
                        FlushSegment(graphics, pen, brush, segment);
                        continue;
                    }

                    float x = plot.Right - (visible - 1 - i) * step;
                    float y = MapY(value, plot);
                    PointF point = new PointF(x, y);
                    segment.Add(point);
                    lastVisible = point;
                }

                FlushSegment(graphics, pen, brush, segment);

                if (lastVisible.HasValue)
                {
                    PointF last = lastVisible.Value;
                    graphics.FillEllipse(brush, last.X - 3F, last.Y - 3F, 6F, 6F);
                }
            }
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
    }
}
