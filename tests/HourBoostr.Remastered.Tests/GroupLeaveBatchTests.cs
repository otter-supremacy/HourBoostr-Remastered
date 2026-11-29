using Xunit;

namespace HourBoostr.Remastered.Tests;

public sealed class GroupLeaveBatchTests
{
    [Theory]
    [InlineData("chat", "0")]
    [InlineData("chat", "0042")]
    [InlineData("community", "76561197960265729")]
    [InlineData("room", "42")]
    public void RejectsInvalidGroupTargets(string kind, string id) =>
        Assert.Throws<ArgumentException>(() => GroupLeaveBatch.Validate(new(Guid.NewGuid(), [new(kind, id)])));

    [Fact]
    public async Task MixedSelectionRunsOnceAndKeepsPartialResultsAfterFailure()
    {
        var batch = new GroupLeaveBatch();
        var first = new GroupLeaveTarget("chat", "42");
        var other = new GroupLeaveTarget("community", "103582791429521409");
        var request = new GroupLeaveRequest(Guid.NewGuid(), [first, other, first]);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = new TaskCompletionSource<GroupLeaveTarget[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = batch.Start(request, async (targets, report) =>
        {
            received.SetResult(targets);
            report(new("chat", "42", "Test chat", "left"));
            await proceed.Task;
            throw new GroupJoinException("Steam rate limited the request");
        });
        Assert.Equal(2, started.Total);
        Assert.Equal([first, other], await received.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        try
        {
            Assert.Equal(request.RequestId, batch.Start(request, (_, _) => throw new InvalidOperationException()).RequestId);
            Assert.Throws<ArgumentException>(() => batch.Start(request with { RequestId = Guid.NewGuid() }, (_, _) => Task.CompletedTask));
        }
        finally { proceed.SetResult(); }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (batch.Running) await Task.Delay(10, timeout.Token);
        Assert.Equal("left", Assert.Single(batch.Current!.Results).Status);
        Assert.Equal("Steam rate limited the request", batch.Current.Error);
    }
}
