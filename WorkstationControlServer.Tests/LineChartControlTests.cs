using System;
using System.Drawing;
using System.Threading;
using WorkstationControlServer.UI;
using Xunit;

namespace WorkstationControlServer.Tests
{
    public class LineChartControlTests
    {
        [Fact]
        public void RendersSeriesAsColoredPixels()
        {
            RunInSta(() =>
            {
                using LineChartControl chart = new LineChartControl();
                chart.Size = new Size(800, 320);
                chart.Title = "Тест";
                chart.YMin = 0;
                chart.YMax = 100;
                chart.YStep = 20;
                chart.Capacity = 120;
                chart.AddSeries("CPU", Color.Red, true);

                double[] values = new double[60];
                for (int i = 0; i < values.Length; i++)
                {
                    values[i] = 40 + i % 20;
                }

                chart.SetValues(0, values);
                chart.CreateControl();

                using Bitmap bitmap = new Bitmap(800, 320);
                chart.DrawToBitmap(bitmap, new Rectangle(0, 0, 800, 320));

                int colored = 0;
                for (int y = 0; y < bitmap.Height; y += 2)
                {
                    for (int x = 0; x < bitmap.Width; x += 2)
                    {
                        Color pixel = bitmap.GetPixel(x, y);
                        if (pixel.R > 150 && pixel.G < 100 && pixel.B < 100)
                        {
                            colored++;
                        }
                    }
                }

                Assert.True(colored > 30, "Червона лінія не намалювалася");
            });
        }

        [Fact]
        public void ZeroTemperatureCreatesGapInsteadOfLineToZero()
        {
            RunInSta(() =>
            {
                using LineChartControl chart = new LineChartControl();
                chart.Size = new Size(400, 200);
                chart.YMin = 0;
                chart.YMax = 100;
                chart.Capacity = 10;
                chart.AddSeries("CPU", Color.Red, true);
                chart.SetValues(0, new double[] { 50, 60, 0, 70, 80 });
                chart.CreateControl();

                using Bitmap bitmap = new Bitmap(400, 200);
                chart.DrawToBitmap(bitmap, new Rectangle(0, 0, 400, 200));

                // Нуль — розрив: червоних пікселів у нижній смузі бути не має.
                int bottomRed = 0;
                for (int y = 170; y < 190; y++)
                {
                    for (int x = 40; x < 390; x++)
                    {
                        Color pixel = bitmap.GetPixel(x, y);
                        if (pixel.R > 150 && pixel.G < 100 && pixel.B < 100)
                        {
                            bottomRed++;
                        }
                    }
                }

                Assert.Equal(0, bottomRed);
            });
        }

        [Fact]
        public void RejectsUnknownSeriesIndex()
        {
            using LineChartControl chart = new LineChartControl();
            Assert.Throws<ArgumentOutOfRangeException>(
                () => chart.SetValues(0, Array.Empty<double>()));
        }

        private static void RunInSta(Action action)
        {
            Exception? error = null;
            Thread thread = new Thread(() =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    error = ex;
                }
            });

            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();

            if (error != null)
            {
                throw new AggregateException(error);
            }
        }
    }
}
