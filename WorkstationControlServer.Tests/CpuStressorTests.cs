using System;
using System.Diagnostics;
using System.Threading;
using WorkstationControlServer.StressTest;
using Xunit;

namespace WorkstationControlServer.Tests
{
    public class CpuStressorTests
    {
        [Fact]
        public void StartsAndStopsWorkers()
        {
            using CpuStressor stressor = new CpuStressor(2);

            Assert.False(stressor.IsCpuRunning);

            stressor.StartCpu();
            Assert.True(stressor.IsCpuRunning);

            Thread.Sleep(100);
            Assert.True(stressor.IsCpuRunning);

            stressor.StopCpu();
            Assert.False(stressor.IsCpuRunning);
        }

        [Fact]
        public void StartIsIdempotentAndStopWithoutStartIsSafe()
        {
            using CpuStressor stressor = new CpuStressor(1);

            stressor.StopCpu();
            Assert.False(stressor.IsCpuRunning);

            stressor.StartCpu();
            stressor.StartCpu();
            Assert.True(stressor.IsCpuRunning);

            stressor.StopCpu();
            stressor.StopCpu();
            Assert.False(stressor.IsCpuRunning);
        }

        [Fact]
        public void DefaultsToLogicalProcessorCount()
        {
            using CpuStressor stressor = new CpuStressor();
            Assert.Equal(Environment.ProcessorCount, stressor.ThreadCount);
        }

        [Fact]
        public void CanStartAgainAfterStop()
        {
            using CpuStressor stressor = new CpuStressor(1);

            stressor.StartCpu();
            stressor.StopCpu();
            stressor.StartCpu();

            Assert.True(stressor.IsCpuRunning);
        }

        [Fact]
        public void WorkerConsumesCpuTime()
        {
            using Process process = Process.GetCurrentProcess();
            TimeSpan before = process.TotalProcessorTime;

            using (CpuStressor stressor = new CpuStressor(1))
            {
                stressor.StartCpu();
                Thread.Sleep(300);
                stressor.StopCpu();
            }

            process.Refresh();
            TimeSpan spent = process.TotalProcessorTime - before;
            Assert.True(spent > TimeSpan.FromMilliseconds(100),
                "Очікували помітне споживання CPU, отримали " + spent.TotalMilliseconds + " мс");
        }
    }
}
