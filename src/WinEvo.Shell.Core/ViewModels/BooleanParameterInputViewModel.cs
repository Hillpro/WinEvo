using System.Globalization;
using System.Text.Json.Nodes;
using WinEvo.Actions.Abstractions;

namespace WinEvo.Shell.Core.ViewModels;

/// <summary>
/// Picker for <see cref="BooleanParameter"/> — renders as a <c>ToggleSwitch</c>.
/// Booleans always have a value, so <see cref="HasValue"/> is always true.
///
/// <para>
/// The value can change for two reasons, and only one of them is the user:
/// a flip in the UI raises <see cref="UserChangedValue"/>, while
/// <see cref="ShowLiveValue(bool)"/> does not. That lets
/// <see cref="Interactions.ToggleInteractionController"/> distinguish "Windows
/// currently looks like this" from "the user just flipped me, run the action."
/// </para>
/// </summary>
public sealed partial class BooleanParameterInputViewModel : ParameterInputViewModel
{
    private bool _value;

    public BooleanParameterInputViewModel(BooleanParameter parameter, CultureInfo culture)
        : base(parameter, culture)
    {
        _value = parameter.Default;
    }

    /// <summary>
    /// Toggle value. Setting this via XAML's TwoWay binding raises
    /// <see cref="UserChangedValue"/>; <see cref="ShowLiveValue(bool)"/> updates the
    /// backing field directly and does not.
    /// </summary>
    public bool Value
    {
        get => _value;
        set
        {
            if (_value == value) return;
            _value = value;
            OnPropertyChanged();
            UserChangedValue?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Raised when <see cref="Value"/> is changed via the public setter
    /// (i.e. XAML two-way binding), never by <see cref="ShowLiveValue(bool)"/>.
    /// </summary>
    public event EventHandler? UserChangedValue;

    public override bool HasValue => true;

    public override JsonNode? ToJsonValue() => JsonValue.Create(Value);

    public override void ShowLiveValue(JsonNode liveValue) => ShowLiveValue(liveValue.GetValue<bool>());

    /// <summary>Shows <paramref name="isOn"/> as the system's position, without raising <see cref="UserChangedValue"/>.</summary>
    public void ShowLiveValue(bool isOn)
    {
        if (_value == isOn) return;
        _value = isOn;
        OnPropertyChanged(nameof(Value));
    }
}
