using System.Text;
using System.Text.Json;
using WorkstationControlServer.Communication;
using WorkstationControlServer.Sensors;
using Xunit;

namespace WorkstationControlServer.Tests
{
    public class AlbumArtTests
    {
        [Theory]
        [InlineData("Ігровий (Пінг, GPU, FPS)", "game")]
        [InlineData("Робочий (Медіа, ОЗП, CPU)", "work")]
        [InlineData("Стандартний (Головне меню)", "default")]
        [InlineData("game", "game")]
        [InlineData("WORK", "work")]
        [InlineData("", "default")]
        [InlineData(null, "default")]
        public void ProfileTokenMapsLabelsToShortTags(string? profile, string expected)
        {
            Assert.Equal(expected, Protocol.ProfileToken(profile));
        }

        [Fact]
        public void ProfileCarriesTokenLabelAndAutoFlag()
        {
            string line = Protocol.Profile("Ігровий (Пінг, GPU, FPS)", true);
            Assert.True(Encoding.UTF8.GetByteCount(line) <= Protocol.MaxLineBytes);

            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;

            Assert.Equal("prof", root.GetProperty("t").GetString());
            Assert.Equal("game", root.GetProperty("p").GetString());
            Assert.Contains("Ігров", root.GetProperty("l").GetString());
            Assert.Equal(1, root.GetProperty("auto").GetInt32());

            using JsonDocument disabled = JsonDocument.Parse(Protocol.Profile("Ігровий", false));
            Assert.Equal(0, disabled.RootElement.GetProperty("auto").GetInt32());
        }

        [Fact]
        public void ArtBeginDescribesDimensions()
        {
            using JsonDocument document = JsonDocument.Parse(
                Protocol.ArtBegin(7, AlbumArtEncoder.Size, AlbumArtEncoder.Size));

            JsonElement root = document.RootElement;
            Assert.Equal("art_begin", root.GetProperty("t").GetString());
            Assert.Equal(7, root.GetProperty("id").GetInt32());
            Assert.Equal(80, root.GetProperty("w").GetInt32());
            Assert.Equal(80, root.GetProperty("h").GetInt32());
        }

        [Fact]
        public void ArtChunkFitsLineLimit()
        {
            byte[] payload = new byte[AlbumArtEncoder.RawBytes];
            for (int i = 0; i < payload.Length; i++)
            {
                payload[i] = (byte)(i & 0xFF);
            }

            int total = (payload.Length + Protocol.ArtChunkBytes - 1) / Protocol.ArtChunkBytes;
            Assert.True(total > 1);

            for (int index = 0; index < total; index++)
            {
                int offset = index * Protocol.ArtChunkBytes;
                int count = System.Math.Min(Protocol.ArtChunkBytes, payload.Length - offset);

                string line = Protocol.ArtChunk(3, index, total, payload, offset, count);
                Assert.InRange(Encoding.UTF8.GetByteCount(line), 2, Protocol.MaxLineBytes);

                using JsonDocument document = JsonDocument.Parse(line);
                JsonElement root = document.RootElement;
                Assert.Equal("art", root.GetProperty("t").GetString());
                Assert.Equal(3, root.GetProperty("id").GetInt32());
                Assert.Equal(index, root.GetProperty("i").GetInt32());
                Assert.Equal(total, root.GetProperty("n").GetInt32());
                Assert.Equal(count, System.Convert.FromBase64String(
                    root.GetProperty("d").GetString()!).Length);
            }
        }

        [Fact]
        public void MediaCarriesArtId()
        {
            TrackState track = new TrackState("Title", "Artist", null, true);

            using JsonDocument withArt = JsonDocument.Parse(Protocol.Media(track, 5));
            Assert.Equal(5, withArt.RootElement.GetProperty("art").GetInt32());

            // Номер 0 означає "обкладинки немає".
            using JsonDocument withoutArt = JsonDocument.Parse(Protocol.Media(track, 0));
            Assert.Equal(0, withoutArt.RootElement.GetProperty("art").GetInt32());

            using JsonDocument negative = JsonDocument.Parse(Protocol.Media(track, -3));
            Assert.Equal(0, negative.RootElement.GetProperty("art").GetInt32());
        }

        [Fact]
        public void EncodeRejectsGarbage()
        {
            Assert.Null(AlbumArtEncoder.Encode(null));
            Assert.Null(AlbumArtEncoder.Encode(new byte[0]));
            Assert.Null(AlbumArtEncoder.Encode(new byte[] { 1, 2, 3, 4 }));
        }

        [Fact]
        public void EncodeProducesRgb565BufferOfExpectedSize()
        {
            // r=20 -> r5=2, g=60 -> g6=15, b=220 -> b5=27: синій домінує
            // над обома іншими каналами навіть після звуження до 5/6 біт.
            byte[] png = CreateSolidPng(120, 90, 0x14, 0x3C, 0xDC);
            byte[]? encoded = AlbumArtEncoder.Encode(png);

            Assert.NotNull(encoded);
            Assert.Equal(AlbumArtEncoder.RawBytes, encoded!.Length);

            // Синій канал домінує: у RGB565 little-endian молодший байт
            // містить більшу частину зеленого й синього.
            ushort first = (ushort)(encoded[0] | (encoded[1] << 8));
            int r = (first >> 11) & 0x1F;
            int g = (first >> 5) & 0x3F;
            int b = first & 0x1F;

            Assert.True(b > r, "очікували переважання синього каналу");
            Assert.True(b > g, "очікували переважання синього каналу");
        }

        // 1x1 PNG не годиться: обрізання по центру й масштабування
        // перевіряємо на справжньому зображенні, тому малюємо його GDI+.
        private static byte[] CreateSolidPng(int width, int height, byte red, byte green, byte blue)
        {
            using (System.Drawing.Bitmap bitmap =
                new System.Drawing.Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
            using (System.Drawing.Graphics graphics = System.Drawing.Graphics.FromImage(bitmap))
            using (System.IO.MemoryStream stream = new System.IO.MemoryStream())
            {
                graphics.Clear(System.Drawing.Color.FromArgb(red, green, blue));
                bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
                return stream.ToArray();
            }
        }
    }
}
