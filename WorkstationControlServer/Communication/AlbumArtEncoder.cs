using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

namespace WorkstationControlServer.Communication
{
    // Готує обкладинку до відправки на ESP:
    //  1) декодує JPEG/PNG з GSMTC;
    //  2) обрізає по центру й масштабує до 80x80;
    //  3) пакує в RGB565 у порядку байтів LVGL (LV_COLOR_16_SWAP).
    public static class AlbumArtEncoder
    {
        public const int Size = 80;
        public const int BytesPerPixel = 2;
        public const int RawBytes = Size * Size * BytesPerPixel;

        // У lv_conf.h прошивки LV_COLOR_16_SWAP = 0, тобто lv_color_t лежить
        // у памʼяті як звичайний little-endian uint16. Панель тут не важлива:
        // Display::writePixelsRgb565() читає буфер саме як uint16_t.
        private const bool SwapBytes = false;

        // Повертає null, якщо дані не є зображенням або пошкоджені.
        public static byte[]? Encode(byte[]? source)
        {
            if (source == null || source.Length == 0)
            {
                return null;
            }

            try
            {
                using (MemoryStream input = new MemoryStream(source))
                using (Image image = Image.FromStream(input))
                using (Bitmap canvas = new Bitmap(Size, Size, PixelFormat.Format24bppRgb))
                {
                    // Квадратне обрізання по центру: обкладинки зазвичай
                    // квадратні, але не завжди, і розтягувати їх не можна.
                    int side = Math.Min(image.Width, image.Height);
                    int offsetX = (image.Width - side) / 2;
                    int offsetY = (image.Height - side) / 2;

                    using (Graphics graphics = Graphics.FromImage(canvas))
                    {
                        graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
                        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        graphics.SmoothingMode = SmoothingMode.HighQuality;

                        Rectangle destination = new Rectangle(0, 0, Size, Size);
                        Rectangle sourceRect = new Rectangle(offsetX, offsetY, side, side);
                        graphics.DrawImage(image, destination, sourceRect, GraphicsUnit.Pixel);
                    }

                    return ToRgb565(canvas);
                }
            }
            catch
            {
                return null;
            }
        }

        private static byte[] ToRgb565(Bitmap bitmap)
        {
            byte[] result = new byte[RawBytes];

            BitmapData data = bitmap.LockBits(
                new Rectangle(0, 0, Size, Size),
                ImageLockMode.ReadOnly,
                PixelFormat.Format24bppRgb);

            try
            {
                int stride = data.Stride;
                byte[] row = new byte[stride];

                for (int y = 0; y < Size; y++)
                {
                    System.Runtime.InteropServices.Marshal.Copy(
                        IntPtr.Add(data.Scan0, y * stride), row, 0, stride);

                    for (int x = 0; x < Size; x++)
                    {
                        int source = x * 3;
                        byte blue = row[source];
                        byte green = row[source + 1];
                        byte red = row[source + 2];

                        ushort r5 = (ushort)((red >> 3) & 0x1F);
                        ushort g6 = (ushort)((green >> 2) & 0x3F);
                        ushort b5 = (ushort)((blue >> 3) & 0x1F);
                        ushort pixel = (ushort)((r5 << 11) | (g6 << 5) | b5);

                        int target = (y * Size + x) * 2;
                        if (SwapBytes)
                        {
                            result[target] = (byte)(pixel >> 8);
                            result[target + 1] = (byte)(pixel & 0xFF);
                        }
                        else
                        {
                            result[target] = (byte)(pixel & 0xFF);
                            result[target + 1] = (byte)(pixel >> 8);
                        }
                    }
                }
            }
            finally
            {
                bitmap.UnlockBits(data);
            }

            return result;
        }
    }
}
