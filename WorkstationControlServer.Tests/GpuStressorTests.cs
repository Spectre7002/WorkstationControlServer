using System;
using System.Threading;
using WorkstationControlServer.StressTest;
using Xunit;

namespace WorkstationControlServer.Tests
{
    public class GpuStressorTests
    {
        [Fact]
        public void DefaultsToIdle()
        {
            using GpuStressor stressor = new GpuStressor();

            Assert.False(stressor.IsGpuRunning);
            Assert.False(stressor.IsFallback);
            Assert.Equal(GpuBackend.None, stressor.Backend);
            Assert.Null(stressor.LastError);
        }

        [Fact]
        public void ForcedCpuFallbackRuns()
        {
            using GpuStressor stressor = new GpuStressor(allowNativeGpu: false, fallbackThreads: 1);

            stressor.StartGpu();
            Assert.True(stressor.IsGpuRunning);

            WaitUntil(() => stressor.IsFallback);
            Assert.Equal(GpuBackend.CpuFallback, stressor.Backend);

            Thread.Sleep(100);
            Assert.True(stressor.IsGpuRunning);

            stressor.StopGpu();
            Assert.False(stressor.IsGpuRunning);
            Assert.Equal(GpuBackend.None, stressor.Backend);
        }

        [Fact]
        public void RunsOnNativeGpuOrSafeFallback()
        {
            // На машині без D3D11 тест перейде в CPU-fallback — обидва
            // варіанти допустимі, головне щоб застосунок не впав.
            using GpuStressor stressor = new GpuStressor(fallbackThreads: 1);

            stressor.StartGpu();
            Assert.True(stressor.IsGpuRunning);

            WaitUntil(() => stressor.Backend != GpuBackend.None);
            Assert.True(stressor.Backend == GpuBackend.Direct3D11 || stressor.Backend == GpuBackend.CpuFallback);

            Thread.Sleep(200);
            Assert.True(stressor.IsGpuRunning);

            stressor.StopGpu();
            Assert.False(stressor.IsGpuRunning);
            Assert.Equal(GpuBackend.None, stressor.Backend);
        }

        [Fact]
        public void StopWithoutStartIsSafeAndRestartWorks()
        {
            using GpuStressor stressor = new GpuStressor(allowNativeGpu: false, fallbackThreads: 1);

            stressor.StopGpu();
            Assert.False(stressor.IsGpuRunning);

            stressor.StartGpu();
            WaitUntil(() => stressor.IsFallback);
            stressor.StopGpu();
            Assert.False(stressor.IsGpuRunning);

            stressor.StartGpu();
            stressor.StartGpu();
            Assert.True(stressor.IsGpuRunning);
            WaitUntil(() => stressor.IsFallback);

            stressor.StopGpu();
            Assert.False(stressor.IsGpuRunning);
        }

        [Fact]
        public void DisposeStopsTestAndForbidsRestart()
        {
            GpuStressor stressor = new GpuStressor(allowNativeGpu: false, fallbackThreads: 1);

            stressor.StartGpu();
            WaitUntil(() => stressor.IsFallback);

            stressor.Dispose();

            Assert.False(stressor.IsGpuRunning);
            Assert.Throws<ObjectDisposedException>(() => stressor.StartGpu());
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
