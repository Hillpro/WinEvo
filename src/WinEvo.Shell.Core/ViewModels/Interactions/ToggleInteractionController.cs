using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace WinEvo.Shell.Core.ViewModels.Interactions;

/// <summary>
/// Stateful on/off mode. Binds a <c>ToggleSwitch</c> to the action's single
/// boolean parameter and fires <see cref="ActionDetailViewModel.ExecuteCommand"/>
/// whenever the user flips it. The switch's position is the live system
/// state, which <see cref="ActionDetailViewModel"/> reads from the agent when
/// the action is selected, when an agent connects and after each run; the
/// controller keeps the switch disabled while a read is in flight and while
/// the action runs.
/// Subscribes to <see cref="BooleanParameterInputViewModel.UserChangedValue"/>
/// (not generic <c>PropertyChanged</c>) so showing the live state does NOT
/// trigger an execute — the event is raised only when the public setter is
/// hit, i.e. by XAML's two-way binding.
/// </summary>
public sealed class ToggleInteractionController : InteractionController, IDisposable
{
    private bool? _positionBeforeFlip;

    public ToggleInteractionController(ActionDetailViewModel detail) : base(detail)
    {
        // A toggle action's only parameter is its switch; ToggleActionDefinition
        // builds the descriptor that way.
        SwitchInput = detail.Parameters.OfType<BooleanParameterInputViewModel>().Single();

        SwitchInput.UserChangedValue += OnUserChangedValue;
        SwitchInput.PropertyChanged += OnParameterPropertyChanged;
        detail.PropertyChanged += OnDetailPropertyChanged;
    }

    /// <summary>The switch's input: its label and description bind here.</summary>
    public BooleanParameterInputViewModel SwitchInput { get; }

    /// <summary>Two-way: the ToggleSwitch's IsOn binds here.</summary>
    public bool IsOn
    {
        get => SwitchInput.Value;
        set => SwitchInput.Value = value;
    }

    /// <summary>True while a live-state read is in flight.</summary>
    public bool IsLoadingState => Detail.IsReadingLiveState;

    /// <summary>True when the toggle should accept user input: not running, not loading.</summary>
    public bool IsInteractive => !Detail.IsRunning && !IsLoadingState;

    private void OnUserChangedValue(object? sender, EventArgs e)
    {
        if (Detail.IsRunning) return;
        _positionBeforeFlip = !SwitchInput.Value;
        if (Detail.ExecuteCommand.CanExecute(null))
            Detail.ExecuteCommand.Execute(null);
    }

    /// <summary>
    /// Puts the switch back where it was before the flip when the run did not
    /// succeed; after a successful run it keeps the requested position, which
    /// the run applied. The live-state read that follows replaces either
    /// position with the one the agent reports, when an agent can answer.
    /// </summary>
    public override void OnRunEnded(bool succeeded)
    {
        if (!succeeded && _positionBeforeFlip is bool position)
            SwitchInput.ShowLiveValue(position);
    }

    private void OnParameterPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BooleanParameterInputViewModel.Value))
            OnPropertyChanged(nameof(IsOn));
    }

    private void OnDetailPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ActionDetailViewModel.IsRunning):
                OnPropertyChanged(nameof(IsInteractive));
                break;
            case nameof(ActionDetailViewModel.IsReadingLiveState):
                OnPropertyChanged(nameof(IsLoadingState));
                OnPropertyChanged(nameof(IsInteractive));
                break;
        }
    }

    public void Dispose()
    {
        SwitchInput.UserChangedValue -= OnUserChangedValue;
        SwitchInput.PropertyChanged -= OnParameterPropertyChanged;
        Detail.PropertyChanged -= OnDetailPropertyChanged;
    }
}
