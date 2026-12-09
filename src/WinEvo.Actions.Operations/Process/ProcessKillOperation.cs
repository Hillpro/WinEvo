using System.Diagnostics;
using WinEvo.Actions.Abstractions;

namespace WinEvo.Actions.Operations;

/// <summary>
/// Kills a process, and the processes it started, by name or PID:
/// <code>
/// new ProcessKillOperation { Name = "SearchHost" }
/// new ProcessKillOperation { Pid = 1234 }
/// </code>
/// Set exactly one of <see cref="Name"/> / <see cref="Pid"/>; when both are
/// set, <see cref="Pid"/> wins. By name, only the processes in the agent's own
/// Windows session are killed: those of another signed-in user are left alone.
/// Nothing to kill is a success. A process that could not be killed, whose
/// started processes could not all be killed, or that is still running after
/// <see cref="s_exitWait"/>, fails the operation.
/// </summary>
public sealed class ProcessKillOperation : ActionOperation
{
    private static readonly TimeSpan s_exitWait = TimeSpan.FromSeconds(5);

    public override string Id => "process-kill";

    public string? Name { get; init; }
    public int? Pid { get; init; }

    public override Task<OperationResult> ExecuteAsync(OperationContext context, CancellationToken cancellationToken)
    {
        if (Pid is int pid)
            return KillByIdAsync(pid, cancellationToken);

        if (string.IsNullOrWhiteSpace(Name))
            return Task.FromResult(OperationResult.Fail("neither 'name' nor 'pid' provided"));

        return KillByNameAsync(Name, cancellationToken);
    }

    private static async Task<OperationResult> KillByIdAsync(int pid, CancellationToken cancellationToken)
    {
        Process process;
        try
        {
            process = Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            // No process has that id: nothing to kill.
            return OperationResult.Ok("process not running");
        }

        using (process)
        {
            var failure = await KillAndWaitAsync(process, cancellationToken).ConfigureAwait(false);
            return failure is null
                ? OperationResult.Ok($"killed pid {pid}")
                : OperationResult.Fail(failure, $"could not kill pid {pid}");
        }
    }

    private static async Task<OperationResult> KillByNameAsync(string name, CancellationToken cancellationToken)
    {
        using var agent = Process.GetCurrentProcess();
        var matches = Process.GetProcessesByName(name);
        try
        {
            var processes = matches.Where(process => process.SessionId == agent.SessionId).ToList();

            // Each process is waited for at the same time as the others, so
            // the step takes at most one exit wait, not one per process.
            var failures = await Task.WhenAll(processes.Select(process => KillAndWaitAsync(process, cancellationToken)))
                .ConfigureAwait(false);
            var failedProcesses = processes.Zip(failures)
                .Where(outcome => outcome.Second is not null)
                .Select(outcome => $"pid {outcome.First.Id}: {outcome.Second}")
                .ToList();

            var killed = processes.Count - failedProcesses.Count;
            return failedProcesses.Count == 0
                ? OperationResult.Ok($"killed {killed} process(es) named '{name}'")
                : OperationResult.Fail(
                    string.Join("; ", failedProcesses),
                    $"killed {killed} of {processes.Count} process(es) named '{name}'");
        }
        finally
        {
            foreach (var process in matches)
                process.Dispose();
        }
    }

    /// <summary>
    /// Kills <paramref name="process"/> and the processes it started, then
    /// waits for it to exit. Returns why the kill is incomplete, or
    /// <see langword="null"/> once the process is gone, which includes a
    /// process that ended on its own before it could be killed.
    /// </summary>
    private static async Task<string?> KillAndWaitAsync(Process process, CancellationToken cancellationToken)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (AggregateException incomplete)
        {
            // A process of the tree survived, possibly one started by a
            // process that did exit.
            return incomplete.Message;
        }
        catch (Exception ex)
        {
            return HasExited(process) ? null : ex.Message;
        }

        using var exitWait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        exitWait.CancelAfter(s_exitWait);
        try
        {
            await process.WaitForExitAsync(exitWait.Token).ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return $"still running {s_exitWait.TotalSeconds:0} s after it was told to stop";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"could not wait for it to exit: {ex.Message}";
        }
    }

    /// <summary>A process this one is not allowed to query counts as still running.</summary>
    private static bool HasExited(Process process)
    {
        try { return process.HasExited; }
        catch { return false; }
    }
}
