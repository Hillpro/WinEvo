using WinEvo.Ipc;
using WinEvo.Shell.Core.Services;

namespace WinEvo.Shell.Core.Tests;

public class ExecutionTrackerTests
{
    private const string LongAction = "test.long-action";
    private const string OtherAction = "test.other-action";

    private readonly ExecutionTracker _tracker = new();

    [Fact]
    public async Task An_execution_is_listed_until_it_ends()
    {
        var response = new TaskCompletionSource<ExecutionResponse?>();

        var running = Run(LongAction, response);

        Assert.Equal(1, _tracker.RunningCount);
        Assert.NotNull(_tracker.FindRunning(LongAction));
        Assert.True(_tracker.IsAnyActionRunningExcept(OtherAction));
        Assert.False(_tracker.IsAnyActionRunningExcept(LongAction));

        response.SetResult(Succeeded());
        await running;

        Assert.Equal(0, _tracker.RunningCount);
        Assert.Null(_tracker.FindRunning(LongAction));
        Assert.False(_tracker.IsAnyActionRunningExcept(OtherAction));
    }

    [Fact]
    public async Task An_execution_is_listed_before_its_first_step_starts()
    {
        var countWhenStarted = -1;

        await _tracker.RunAsync(LongAction, () =>
        {
            // Where the elevation prompt and the agent connection happen.
            countWhenStarted = _tracker.RunningCount;
            return Task.FromResult<ExecutionResponse?>(Succeeded());
        });

        Assert.Equal(1, countWhenStarted);
        Assert.Equal(0, _tracker.RunningCount);
    }

    [Fact]
    public async Task Executions_started_while_another_runs_are_all_counted()
    {
        var first = new TaskCompletionSource<ExecutionResponse?>();
        var second = new TaskCompletionSource<ExecutionResponse?>();

        var firstRunning = Run(LongAction, first);
        var secondRunning = Run(OtherAction, second);

        Assert.Equal(2, _tracker.RunningCount);
        Assert.True(_tracker.IsAnyActionRunningExcept(LongAction));
        Assert.True(_tracker.IsAnyActionRunningExcept(OtherAction));

        first.SetResult(Succeeded());
        await firstRunning;

        Assert.Equal(1, _tracker.RunningCount);
        Assert.Null(_tracker.FindRunning(LongAction));
        Assert.False(_tracker.IsAnyActionRunningExcept(OtherAction));

        second.SetResult(Succeeded());
        await secondRunning;

        Assert.Equal(0, _tracker.RunningCount);
    }

    [Fact]
    public async Task Changed_is_raised_when_an_execution_starts_and_when_it_ends()
    {
        var countsSeen = new List<int>();
        _tracker.Changed += () => countsSeen.Add(_tracker.RunningCount);
        var response = new TaskCompletionSource<ExecutionResponse?>();

        var running = Run(LongAction, response);
        response.SetResult(Succeeded());
        await running;

        Assert.Collection(countsSeen,
            countAtStart => Assert.Equal(1, countAtStart),
            countAtEnd => Assert.Equal(0, countAtEnd));
    }

    [Fact]
    public async Task An_execution_the_agent_reports_as_failed_is_no_longer_listed()
    {
        var response = new TaskCompletionSource<ExecutionResponse?>();
        var failed = new ExecutionResponse { Success = false, Error = "step 1 failed" };

        var running = Run(LongAction, response);
        response.SetResult(failed);

        Assert.Same(failed, await running);
        Assert.Equal(0, _tracker.RunningCount);
    }

    [Fact]
    public async Task An_execution_that_was_not_sent_ends_without_a_response_for_its_caller_and_its_followers()
    {
        var response = new TaskCompletionSource<ExecutionResponse?>();

        var running = Run(LongAction, response);
        var followed = _tracker.FindRunning(LongAction);
        response.SetResult(null);

        Assert.Null(await running);
        Assert.NotNull(followed);
        Assert.Null(await followed);
        Assert.Equal(0, _tracker.RunningCount);
    }

    [Fact]
    public async Task An_execution_that_throws_is_no_longer_listed_and_its_caller_and_followers_get_the_error()
    {
        var response = new TaskCompletionSource<ExecutionResponse?>();
        var changes = 0;
        _tracker.Changed += () => changes++;

        var running = Run(LongAction, response);
        var followed = _tracker.FindRunning(LongAction);
        response.SetException(new InvalidOperationException("agent closed pipe"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => running);
        Assert.Equal("agent closed pipe", error.Message);
        Assert.NotNull(followed);
        Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(() => followed));
        Assert.Equal(0, _tracker.RunningCount);
        Assert.Equal(2, changes);
    }

    [Fact]
    public async Task A_cancelled_execution_is_no_longer_listed()
    {
        var response = new TaskCompletionSource<ExecutionResponse?>();

        var running = Run(LongAction, response);
        response.SetCanceled(TestContext.Current.CancellationToken);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Equal(0, _tracker.RunningCount);
    }

    [Fact]
    public async Task FindRunning_hands_out_the_response_the_execution_receives()
    {
        var response = new TaskCompletionSource<ExecutionResponse?>();
        var running = Run(LongAction, response);

        var followed = _tracker.FindRunning(LongAction);

        Assert.NotNull(followed);
        Assert.False(followed.IsCompleted);
        Assert.Null(_tracker.FindRunning(OtherAction));

        response.SetResult(Succeeded());
        Assert.Same(await running, await followed);
    }

    [Fact]
    public async Task Two_executions_of_the_same_action_are_listed_separately()
    {
        var first = new TaskCompletionSource<ExecutionResponse?>();
        var second = new TaskCompletionSource<ExecutionResponse?>();
        var secondResponse = Succeeded();

        var firstRunning = Run(LongAction, first);
        var secondRunning = Run(LongAction, second);

        Assert.Equal(2, _tracker.RunningCount);

        first.SetResult(Succeeded());
        await firstRunning;

        Assert.Equal(1, _tracker.RunningCount);
        var stillFollowed = _tracker.FindRunning(LongAction);
        Assert.NotNull(stillFollowed);

        second.SetResult(secondResponse);
        await secondRunning;

        Assert.Same(secondResponse, await stillFollowed);
        Assert.Equal(0, _tracker.RunningCount);
    }

    private Task<ExecutionResponse?> Run(string actionId, TaskCompletionSource<ExecutionResponse?> response)
        => _tracker.RunAsync(actionId, () => response.Task);

    private static ExecutionResponse Succeeded() => new() { Success = true };
}
