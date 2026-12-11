using System;
using System.Threading;
using WorkstationControlServer.StressTest;
using Xunit;

namespace WorkstationControlServer.Tests
{
    public class RamStressorTests
    {
        [Fact]
        public void DefaultsMatchDocumentedValues()
        {
            using RamStressor stressor = new RamStressor();

            Assert.Equal(256 * 1024 * 1024, stressor.BlockSize);
            Assert.Equal(0.8, stressor.FillRatio);
            Assert.False(stressor.IsRamRunning);
            Assert.Equal(0, stressor.AllocatedBytes);
            Assert.Equal(0, stressor.AllocatedBlocks);
        }

        [Fact]
        public void FillsTargetAndKeepsBlocksResident()
        {
            const int blockSize = 512 * 1024;
            long available = 4L * 1024 * 1024;

            using RamStressor stressor = new RamStressor(blockSize, 0.5, () => available);

            stressor.StartRam();
            Assert.True(stressor.IsRamRunning);

            WaitUntil(() => stressor.AllocatedBytes >= 2L * 1024 * 1024);

            Assert.Equal(2L * 1024 * 1024, stressor.AllocatedBytes);
            Assert.Equal(4, stressor.AllocatedBlocks);

            // Після досягнення цілі потік продовжує утримувати сторінки.
            Thread.Sleep(100);
            Assert.True(stressor.IsRamRunning);

            stressor.StopRam();
            Assert.False(stressor.IsRamRunning);
            Assert.Equal(0, stressor.AllocatedBytes);
            Assert.Equal(0, stressor.AllocatedBlocks);
        }

        [Fact]
        public void LastBlockIsPartialToNotExceedTarget()
        {
            const int blockSize = 1024 * 1024;
            long available = 3_300_000;
            long expected = (long)(available * 0.8);

            using RamStressor stressor = new RamStressor(blockSize, 0.8, () => available);

            stressor.StartRam();
            WaitUntil(() => stressor.AllocatedBytes >= expected);

            Assert.Equal(expected, stressor.AllocatedBytes);
            Assert.Equal(3, stressor.AllocatedBlocks);
            Assert.InRange(stressor.AllocatedBytes, 1, expected);

            stressor.StopRam();
        }

        [Fact]
        public void StopWithoutStartIsSafe()
        {
            using RamStressor stressor = new RamStressor(1024, 0.5, () => 4096);

            stressor.StopRam();
            Assert.False(stressor.IsRamRunning);
            Assert.Equal(0, stressor.AllocatedBytes);
        }

        [Fact]
        public void CanStartAgainAfterStop()
        {
            using RamStressor stressor = new RamStressor(256 * 1024, 0.5, () => 1024 * 1024);

            stressor.StartRam();
            WaitUntil(() => stressor.AllocatedBytes > 0);
            stressor.StopRam();
            Assert.Equal(0, stressor.AllocatedBytes);

            stressor.StartRam();
            WaitUntil(() => stressor.AllocatedBytes > 0);
            Assert.True(stressor.IsRamRunning);

            stressor.StopRam();
            Assert.Equal(0, stressor.AllocatedBytes);
        }

        [Fact]
        public void DisposeStopsTestAndForbidsRestart()
        {
            RamStressor stressor = new RamStressor(256 * 1024, 0.5, () => 1024 * 1024);

            stressor.StartRam();
            WaitUntil(() => stressor.AllocatedBytes > 0);

            stressor.Dispose();

            Assert.False(stressor.IsRamRunning);
            Assert.Equal(0, stressor.AllocatedBytes);
            Assert.Throws<ObjectDisposedException>(() => stressor.StartRam());
        }

        [Fact]
        public void RejectsInvalidConfiguration()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new RamStressor(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => new RamStressor(fillRatio: 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => new RamStressor(fillRatio: 1.5));
        }

        private static void WaitUntil(Func<bool> condition, int timeoutMs = 5000)
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (!condition())
            {
                if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException("Умова не виконалась за " + timeoutMs + " мс.");
                }

                Thread.Sleep(10);
            }
        }
    }
}
