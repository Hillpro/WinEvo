using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using WinEvo.Actions.Abstractions;
using WinEvo.Ipc;
using WinEvo.Shell.Core.Services;
using WinEvo.Shell.Core.ViewModels.Interactions;

namespace WinEvo.Shell.Core.ViewModels;

/// <summary>
/// Right-pane VM: shows the selected action, hosts parameter inputs, exposes
/// the <see cref="ExecuteCommand"/>, and surfaces an <see cref="Interaction"/>
/// controller that owns mode-specific UI glue (button vs toggle today; future
/// modes plug in here). Ensures the agent is elevated when the action declares
/// <c>elevation: required</c>. Displays step-result summary inline.
/// TODO: streaming progress events from the agent.
/// </summary>
public sealed partial class ActionDetailViewModel : ObservableObject, IDisposable
{
    private readonly AgentLauncher _agentLauncher;
    private readonly ExecutionTracker _executions;
    private readonly DispatcherQueue _dispatcher;
    private readonly IConfirmationService _confirmation;
    private readonly CancellationTokenSource _liveStateRead = new();
    private int _liveStateReadsInFlight; // UI thread only
    private bool _disposed;

    public ActionDetailViewModel(
        ActionItemViewModel item,
        CultureInfo culture,
        AgentLauncher agentLauncher,
        ExecutionTracker executions,
        DispatcherQueue dispatcher,
        IConfirmationService confirmation,
        IParameterInputFactory parameterFactory)
    {
        _agentLauncher = agentLauncher;
        _executions = executions;
        _dispatcher = dispatcher;
        _confirmation = confirmation;
        Item = item;
        Culture = culture;

        foreach (var p in item.Descriptor.Parameters)
            Parameters.Add(parameterFactory.Create(p, culture));

        Interaction = item.Descriptor.Interaction switch
        {
            InteractionMode.Toggle => new ToggleInteractionController(this),
            _ => new ButtonInteractionController(this),
        };

        _agentLauncher.StateChanged += OnAgentStateChanged;

        // A running execution is followed to its end, which reads the live
        // state: reading it now would only wait behind that execution. Until
        // then, the inputs show what that execution was asked to run with.
        var running = executions.FindRunning(item.Id);
        if (running is not null)
        {
            ShowValues(running.ParameterValues);
            _ = FollowRunningExecutionAsync(running.Outcome);
        }
        else
        {
            StartLiveStateRead();
        }
    }

    public ActionItemViewModel Item { get; }
    public CultureInfo Culture { get; }

    public ObservableCollection<ParameterInputViewModel> Parameters { get; } = new();

    public bool HasParameters => Parameters.Count > 0;

    /// <summary>Per-mode UI glue (button, toggle, …). XAML selects a template by this object's runtime type.</summary>
    public InteractionController Interaction { get; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExecuteCommand))]
    public partial bool IsRunning { get; set; }

    /// <summary>True while the agent is being asked what the system currently looks like.</summary>
    [ObservableProperty]
    public partial bool IsReadingLiveState { get; set; }

    [ObservableProperty]
    public partial string? Status { get; set; }

    [ObservableProperty]
    public partial string? ResultDetail { get; set; }

    [RelayCommand(CanExecute = nameof(CanExecute))]
    private async Task ExecuteAsync(CancellationToken ct)
    {
        var missingRequired = Parameters
            .Where(p => p.Required && !p.HasValue)
            .ToList();
        if (missingRequired.Count > 0)
        {
            Status = Text("Status_MissingParameters", string.Join(", ", missingRequired.Select(p => p.DisplayName)));
            return;
        }

        // Taken when the user asks, before any wait: a live-state read
        // finishing during the confirmation or the elevation prompt must not
        // change what is sent.
        var parameterValues = Parameters.ToDictionary(p => p.Id, p => p.ToJsonValue());

        IsRunning = true;
        Status = null;
        ResultDetail = null;
        var succeeded = false;

        try
        {
            var warnings = Item.Descriptor.Warnings
                .Select(warning => new ResolvedWarning(warning.Severity, warning.Message.Resolve(Culture)))
                .ToList();
            if (warnings.Count > 0)
            {
                var request = new ConfirmationRequest(Item.DisplayName, warnings);
                var accepted = await _confirmation.RequestAsync(request, ct).ConfigureAwait(false);
                if (!accepted)
                {
                    await _dispatcher.RunOnUiAsync(() => Status = Text("Status_CancelledByUser")).ConfigureAwait(false);
                    return;
                }
            }

            // Tracked from here, through the elevation prompt and the agent
            // connection, but not during the warning dialog above: closing the
            // window asks for confirmation in a dialog, and WinUI shows one
            // dialog at a time.
            var response = await _executions.RunAsync(Item.Id, parameterValues, Item.RequiresElevation, async execution =>
            {
                var client = await ResolveClientAsync(execution, ct).ConfigureAwait(false);
                await _dispatcher.RunOnUiAsync(() => Status = Text("Status_Running")).ConfigureAwait(false);
                return await client.ExecuteAsync(Item.Id, parameterValues, ct).ConfigureAwait(false);
            }).ConfigureAwait(false);

            succeeded = response.Success;
            await _dispatcher.RunOnUiAsync(() => ShowOutcome(response)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await _dispatcher.RunOnUiAsync(() => ShowError(ex)).ConfigureAwait(false);
        }
        finally
        {
            await _dispatcher.RunOnUiAsync(() => EndRun(succeeded)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Tells the interaction controller how the run ended, then re-reads the
    /// live state whatever the outcome, so inputs that mirror the system show
    /// what the run left.
    /// </summary>
    private void EndRun(bool succeeded)
    {
        IsRunning = false;
        Interaction.OnRunEnded(succeeded);
        StartLiveStateRead();
    }

    /// <summary>
    /// Shows as running an execution of this action that was started before
    /// the user selected it again, then shows how that execution ended, so
    /// the action never looks idle while the agent is still running it.
    /// </summary>
    private async Task FollowRunningExecutionAsync(Task<ExecutionResponse> runningOutcome)
    {
        await _dispatcher.RunOnUiAsync(() =>
        {
            IsRunning = true;
            Status = Text("Status_Running");
        }).ConfigureAwait(false);

        var succeeded = false;
        try
        {
            var response = await runningOutcome.ConfigureAwait(false);
            succeeded = response.Success;
            await _dispatcher.RunOnUiAsync(() => ShowOutcome(response)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await _dispatcher.RunOnUiAsync(() => ShowError(ex)).ConfigureAwait(false);
        }
        finally
        {
            await _dispatcher.RunOnUiAsync(() => EndRun(succeeded)).ConfigureAwait(false);
        }
    }

    private void ShowOutcome(ExecutionResponse response)
    {
        Status = ExecutionOutcomeText.For(response, Culture);

        // The agent's own account of the run. It is diagnostic output and
        // stays in English, like the agent's log.
        var detail = new System.Text.StringBuilder();
        if (response.Message is not null)
            detail.AppendLine(response.Message);
        foreach (var step in response.StepResults)
        {
            var outcome = step.Success ? "OK" : step.StoppedTheAction ? "FAIL" : "WARN";
            detail.AppendLine($"[{outcome}] {step.Operation}"
                + (step.Message is null ? "" : $" — {step.Message}")
                + (step.Error is null ? "" : $" — {step.Error}"));
        }
        foreach (var line in response.Log)
            detail.AppendLine(line);
        ResultDetail = detail.Length == 0 ? null : detail.ToString().TrimEnd();
    }

    private void ShowError(Exception ex)
    {
        if (ex is RequestNotSentException notSent)
        {
            Status = notSent.Message;
            return;
        }

        Status = Text("Status_Error", ex.Message);
        ResultDetail = ex.ToString();
    }

    /// <summary>
    /// Returns the agent client to use for <paramref name="execution"/>,
    /// prompting for UAC elevation when the selected action requires it, once
    /// the executions that restarting the agent would stop have ended. Throws
    /// <see cref="RequestNotSentException"/> when the user cancels UAC or no
    /// agent is reachable.
    /// </summary>
    private async Task<IAgentClient> ResolveClientAsync(RunningExecution execution, CancellationToken ct)
    {
        if (Item.RequiresElevation && !_agentLauncher.IsElevated)
        {
            var othersEnded = _executions.WaitForOthersBeforeElevatingAsync(execution, ct);
            if (!othersEnded.IsCompleted)
                await _dispatcher.RunOnUiAsync(() => Status = Text("Status_WaitingForAnotherAction")).ConfigureAwait(false);

            // Awaited even when already complete, so a cancelled wait stops
            // here instead of going on to restart the agent.
            await othersEnded.ConfigureAwait(false);

            await _dispatcher.RunOnUiAsync(() => Status = Text("Status_WaitingForElevation")).ConfigureAwait(false);
            try
            {
                // Returns at once when an execution that waited before this
                // one has elevated the agent in the meantime.
                return await _agentLauncher.EnsureElevatedAsync(ct).ConfigureAwait(false);
            }
            catch (ElevationCancelledException ex)
            {
                // Windows reports a declined prompt and a silently blocked
                // launch with the same error, so say which one we believe it
                // was rather than blaming the user for a prompt they may never
                // have been shown.
                throw new RequestNotSentException(Text(ex.Reason == ElevationFailureReason.DownloadMarkerPresent
                    ? "Status_BlockedDownload"
                    : "Status_ElevationDeclined"));
            }
        }

        var client = _agentLauncher.Client;
        if (client is null || !client.IsConnected)
            throw new RequestNotSentException(Text("Status_AgentNotConnected"));
        return client;
    }

    /// <summary>
    /// The execution ended before its request reached the agent. The message
    /// is the status line saying why, in the window's language. It reaches
    /// the view model of a re-selected action too, through the execution
    /// tracker.
    /// </summary>
    private sealed class RequestNotSentException(string status) : Exception(status);

    private bool CanExecute() => !IsRunning;

    private string Text(string key, params object?[] arguments) => ViewModelText.Format(key, Culture, arguments);

    /// <summary>
    /// A newly connected agent is the first chance to read the live state
    /// when the action was selected before the agent was up, or while it was
    /// being restarted after a declined elevation prompt.
    /// </summary>
    private void OnAgentStateChanged()
    {
        _dispatcher.TryEnqueue(() =>
        {
            // A connection made for this action's own run (the elevated
            // agent) is followed by the read at the end of that run.
            if (!IsRunning)
                StartLiveStateRead();
        });
    }

    /// <summary>Starts a live-state read unless the user has moved on to another action. Runs on the UI thread.</summary>
    private void StartLiveStateRead()
    {
        if (_disposed)
            return;
        _ = ShowLiveStateAsync(_liveStateRead.Token);
    }

    /// <summary>
    /// Shows in each input the value currently in effect on the system, as
    /// reported by the agent. Runs when the action is selected, when an
    /// agent connects, and after each run of the action. When the agent is
    /// not reachable or the read fails, the inputs keep what they show:
    /// their defaults are the fallback, not the expected path.
    /// </summary>
    private async Task ShowLiveStateAsync(CancellationToken ct)
    {
        var client = _agentLauncher.Client;
        if (client is null || !client.IsConnected)
            return;

        // The agent answers one request at a time, so the read waits for any
        // running execution to end: hours, for a free-space wipe. Say so,
        // rather than leave a disabled switch and a spinner unexplained.
        var waitingForAnotherAction = _executions.IsAnyActionRunningExcept(Item.Id)
            ? Text("Status_WaitingForAnotherAction")
            : null;

        await _dispatcher.RunOnUiAsync(() =>
        {
            _liveStateReadsInFlight++;
            IsReadingLiveState = true;
            Status ??= waitingForAnotherAction;
        }).ConfigureAwait(false);
        try
        {
            var liveValues = await client.ReadStateAsync(Item.Id, ct).ConfigureAwait(false);
            await _dispatcher.RunOnUiAsync(() =>
            {
                // The values were read before a run of this action that has
                // started since; the read at the end of that run replaces them.
                if (!IsRunning)
                    ShowValues(liveValues);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The user moved on to another action before the read was sent.
        }
        catch (Exception ex)
        {
            ShellLog.WriteException($"could not read the live state of '{Item.Id}'", ex);
        }
        finally
        {
            await _dispatcher.RunOnUiAsync(() =>
            {
                _liveStateReadsInFlight--;
                IsReadingLiveState = _liveStateReadsInFlight > 0;
                if (waitingForAnotherAction is not null && Status == waitingForAnotherAction)
                    Status = null;
            }).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Shows each value in its parameter's input, in place of what the input
    /// shows, without it counting as user input. A parameter with no value
    /// keeps what it shows. Runs on the UI thread.
    /// </summary>
    private void ShowValues(IReadOnlyDictionary<string, JsonNode?> values)
    {
        foreach (var parameter in Parameters)
        {
            if (!values.TryGetValue(parameter.Id, out var value) || value is null)
                continue;

            // One input refusing its value (a drive that is no longer
            // mounted) must not leave the others on their defaults.
            try
            {
                parameter.ShowLiveValue(value);
            }
            catch (Exception ex)
            {
                ShellLog.WriteException($"could not show the value of '{Item.Id}' parameter '{parameter.Id}'", ex);
            }
        }
    }

    /// <summary>
    /// Abandons a live-state read that has not been sent yet, stops reading
    /// again on agent connections, and releases the interaction controller.
    /// Called by <see cref="MainViewModel"/> when the
    /// user picks a different action, and at window close.
    /// </summary>
    public void Dispose()
    {
        // Reached twice when the user picks another action while the window
        // is closing: once from the close handler, once from the selection.
        if (_disposed)
            return;
        _disposed = true;

        _agentLauncher.StateChanged -= OnAgentStateChanged;
        _liveStateRead.Cancel();
        _liveStateRead.Dispose();
        (Interaction as IDisposable)?.Dispose();
    }
}
