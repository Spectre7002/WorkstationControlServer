using System;
using WorkstationControlServer.StressTest;
using Xunit;

namespace WorkstationControlServer.Tests
{
    public class StressManagerTests
    {
        [Fact]
        public void StartsSingleTarget()
        {
            using StressManager manager = CreateManager();

            Assert.Equal("NONE", manager.GetActiveStatus());

            manager.StartTest("CPU");
            Assert.Equal("CPU", manager.GetActiveStatus());
        }

        [Fact]
        public void AllStartsEveryComponent()
        {
            using StressManager manager = CreateManager();

            manager.StartTest("ALL");

            Assert.Equal("CPU+GPU+RAM", manager.GetActiveStatus());
            Assert.True(manager.Cpu.IsCpuRunning);
            Assert.True(manager.Gpu.IsGpuRunning);
            Assert.True(manager.Ram.IsRamRunning);
        }

        [Fact]
        public void TargetsAccumulate()
        {
            using StressManager manager = CreateManager();

            manager.StartTest("CPU");
            manager.StartTest("GPU");
            Assert.Equal("CPU+GPU", manager.GetActiveStatus());

            manager.StartTest("RAM");
            Assert.Equal("CPU+GPU+RAM", manager.GetActiveStatus());
        }

        [Fact]
        public void StopAllReturnsToNone()
        {
            using StressManager manager = CreateManager();

            manager.StartTest("ALL");
            manager.StopAll();

            Assert.Equal("NONE", manager.GetActiveStatus());
            Assert.False(manager.Cpu.IsCpuRunning);
            Assert.False(manager.Gpu.IsGpuRunning);
            Assert.False(manager.Ram.IsRamRunning);
        }

        [Fact]
        public void TargetIsCaseInsensitiveAndTrimmed()
        {
            using StressManager manager = CreateManager();

            manager.StartTest("  gpu ");
            Assert.Equal("GPU", manager.GetActiveStatus());
        }

        [Theory]
        [InlineData("DISK")]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(null)]
        public void UnknownTargetThrows(string? target)
        {
            using StressManager manager = CreateManager();

            Assert.Throws<ArgumentException>(() => manager.StartTest(target!));
            Assert.Equal("NONE", manager.GetActiveStatus());
        }

        [Fact]
        public void CanStartAgainAfterStopAll()
        {
            using StressManager manager = CreateManager();

            manager.StartTest("ALL");
            manager.StopAll();

            manager.StartTest("GPU");
            Assert.Equal("GPU", manager.GetActiveStatus());
        }

        [Fact]
        public void DisposeIsIdempotent()
        {
            StressManager manager = CreateManager();
            manager.StartTest("CPU");

            manager.Dispose();
            manager.Dispose();

            Assert.Equal("NONE", manager.GetActiveStatus());
            Assert.Throws<ObjectDisposedException>(() => manager.StartTest("CPU"));
        }

        private static StressManager CreateManager()
        {
            return new StressManager(
                new CpuStressor(1),
                new GpuStressor(allowNativeGpu: false, fallbackThreads: 1),
                new RamStressor(256 * 1024, 0.5, () => 1024 * 1024));
        }
    }
}
