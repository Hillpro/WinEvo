using System.Text.Json.Nodes;
using WinEvo.Ipc;

namespace WinEvo.Shell.Core.Services;

/// <summary>
/// The executions the user has asked for that have not ended, for the whole
/// session. It outlives the view model of the selected action, so an
/// execution stays listed when the user selects another action, and the
/// footer count and the close confirmation see every execution, not only the
/// selected one. An execution is listed through everything it waits for
/// before the agent answers: the elevation prompt, the agent connection, and
/// the pipe while another execution holds it. For the user, it has started.
/// </summary>
public sealed class ExecutionTracker
{
    private readonly Lock _gate = new();
    private readonly List<RunningExecution> _running = [];

    /// <summary>Raised, on whichever thread made the change, when an execution starts or ends.</summary>
    public event Action? Changed;

    public int RunningCount
    {
        get
        {
            lock (_gate)
                return _running.Count;
        }
    }

    /// <summary>Whether an execution of an action other than <paramref name="actionId"/> is running.</summary>
    public bool IsAnyActionRunningExcept(string actionId)
    {
        lock (_gate)
            return _running.Any(execution => execution.ActionId != actionId);
    }

    /// <summary>The latest running execution of <paramref name="actionId"/>, or <see langword="null"/> when that action is not running.</summary>
    public RunningExecution? FindRunning(string actionId)
    {
        lock (_gate)
            return _running.LastOrDefault(execution => execution.ActionId == actionId);
    }

    /// <summary>
    /// Lists an execution of <paramref name="actionId"/> asked to run with
    /// <paramref name="parameterValues"/>, runs <paramref name="execute"/>,
    /// and keeps the execution listed until it returns or throws.
    /// </summary>
    public async Task<ExecutionResponse> RunAsync(
        string actionId,
        IReadOnlyDictionary<string, JsonNode?> parameterValues,
        Func<Task<ExecutionResponse>> execute)
    {
        var outcome = new TaskCompletionSource<ExecutionResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var execution = new RunningExecution(actionId, parameterValues, outcome.Task);
        try
        {
            Add(execution);
            var response = await execute().ConfigureAwait(false);
            outcome.SetResult(response);
            return response;
        }
        catch (OperationCanceledException cancelled)
        {
            outcome.SetCanceled(cancelled.CancellationToken);
            throw;
        }
        catch (Exception failure)
        {
            outcome.SetException(failure);
            // Nobody may be following this execution. Reading the fault marks
            // it observed, so it is not reported as an unobserved task exception.
            _ = outcome.Task.Exception;
            throw;
        }
        finally
        {
            Remove(execution);
        }
    }

    private void Add(RunningExecution execution)
    {
        lock (_gate)
            _running.Add(execution);
        Changed?.Invoke();
    }

    private void Remove(RunningExecution execution)
    {
        lock (_gate)
            _running.Remove(execution);
        Changed?.Invoke();
    }
}

/// <summary>An execution the user has asked for that has not ended.</summary>
/// <param name="ParameterValues">The parameter values it was asked to run with.</param>
/// <param name="Outcome">How it will end, as <see cref="ExecutionTracker.RunAsync"/> returns it to its caller.</param>
public sealed record RunningExecution(
    string ActionId,
    IReadOnlyDictionary<string, JsonNode?> ParameterValues,
    Task<ExecutionResponse> Outcome);
