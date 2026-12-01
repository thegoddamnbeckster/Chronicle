using Chronicle.Services.Scan;
using FluentAssertions;

namespace Chronicle.Tests.Unit.Services;

public class ScanFileReadsTests
{
    [Fact]
    public async Task ForEach_ScansRunningTogether_ShareOneLimitAndReadEveryFileOnce()
    {
        const int perScan = 150;
        var gate = new object();
        int running = 0, peak = 0;
        var reads = new int[2 * perScan];

        void Read(int file)
        {
            lock (gate) peak = Math.Max(peak, ++running);
            Thread.Sleep(20);
            lock (gate) running--;
            Interlocked.Increment(ref reads[file]);
        }

        await Task.WhenAll(
            Task.Run(() => ScanFileReads.ForEach(perScan, Read)),
            Task.Run(() => ScanFileReads.ForEach(perScan, i => Read(perScan + i))));

        peak.Should().BeLessThanOrEqualTo(ScanFileReads.AtOnce);
        reads.Should().OnlyContain(n => n == 1);
    }
}
