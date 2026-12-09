using System.Diagnostics;
using WinEvo.Actions.Abstractions;

namespace WinEvo.Actions.Operations;

/// <summary>
/// Kills a process by name or PID:
/// <code>
/// new ProcessKillOperation { Name = "SearchHost" }
/// new ProcessKillOperation { Pid = 1234 }
/// </code>
/// Set exactly one of <see cref="Name"/> / <see cref="Pid"/>; when both are
/// set, <see cref="Pid"/> wins. Nothing to kill is a success. A matching
/// process that could not be killed, or is still running after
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
        try
        {
            if (Pid is int pid)
            {
                using var process = Process.GetProcessById(pid);
                var failure = TryKill(process);
                return Task.FromResult(failure is null
                    ? OperationResult.Ok($"killed pid {pid}")
                    : OperationResult.Fail(failure, $"could not kill pid {pid}"));
            }

            if (string.IsNullOrWhiteSpace(Name))
                return Task.FromResult(OperationResult.Fail("neither 'name' nor 'pid' provided"));

            var processes = Process.GetProcessesByName(Name);
            var failures = new List<string>();
            foreach (var process in processes)
            {
                using (process)
                {
                    if (TryKill(process) is string failure)
                        failures.Add($"pid {process.Id}: {failure}");
                }
            }

            var killed = processes.Length - failures.Count;
            return Task.FromResult(failures.Count == 0
                ? OperationResult.Ok($"killed {killed} process(es) named '{Name}'")
                : OperationResult.Fail(
                    string.Join("; ", failures),
                    $"killed {killed} of {processes.Length} process(es) named '{Name}'"));
        }
        catch (ArgumentException)
        {
            // GetProcessById throws when the pid is not running; treat as success (nothing to kill).
            return Task.FromResult(OperationResult.Ok("process not running"));
        }
        catch (Exception ex)
        {
            return Task.FromResult(OperationResult.Fail(ex.GetType().Name, ex.Message));
        }
    }

    /// <summary>
    /// Kills <paramref name="process"/> and waits for it to exit. Returns why
    /// it is still running, or <see langword="null"/> once it is gone, which
    /// includes a process that ended on its own before it could be killed.
    /// </summary>
    private static string? TryKill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            return HasExited(process) ? null : ex.Message;
        }

        return process.WaitForExit(s_exitWait)
            ? null
            : $"still running {s_exitWait.TotalSeconds:0} s after it was told to stop";
    }

    /// <summary>A process this one is not allowed to query counts as still running.</summary>
    private static bool HasExited(Process process)
    {
        try { return process.HasExited; }
        catch { return false; }
    }
}
