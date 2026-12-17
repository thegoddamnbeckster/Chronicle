using Chronicle.Services;
using FluentAssertions;

namespace Chronicle.Tests.Unit.Services;

public class OverrideResetProgressServiceTests
{
    [Fact]
    public void TryStart_RefusesASecondJobWhileOneIsRunning_AndAllowsOneAfterItEnds()
    {
        var progress = new OverrideResetProgressService();

        progress.TryStart("first").Should().BeTrue();
        progress.TryStart("second").Should().BeFalse();
        progress.GetSnapshot().Scope.Should().Be("first");

        progress.Complete();
        progress.TryStart("third").Should().BeTrue();
    }

    [Fact]
    public async Task TryStart_ManyAtOnce_ExactlyOneStarts()
    {
        var progress = new OverrideResetProgressService();

        var results = await Task.WhenAll(Enumerable.Range(0, 32)
            .Select(i => Task.Run(() => progress.TryStart($"job {i}"))));

        results.Count(started => started).Should().Be(1);
    }
}
