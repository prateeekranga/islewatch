namespace Islewatch.Core.State;

/// <summary>
/// The seven mutually exclusive states of the Island shell (PRD §4.1, §8.3).
/// </summary>
public enum IslandState
{
    Hidden,
    Resting,
    Alert,
    Peek,
    Command,
    Panel,
    Drop
}

/// <summary>
/// Effective-pixel geometry and focus behaviour for an Island state (PRD §4.1). The shape is a notch: flat and flush
/// with the top edge of the screen, with only its bottom corners rounded by <see cref="CornerRadius"/>.
/// </summary>
public sealed record IslandMetrics(
    double Width,
    double Height,
    double CornerRadius,
    bool TakesKeyboardFocus,
    bool TakesFocusOnClickOnly = false)
{
    /// <summary>Radius of the inward curves that join both sides to the screen edge. They sit outside <see cref="Width"/>.</summary>
    public const double FlareRadius = 8.0;
    public const double CommandBaseHeight = 64.0;
    public const double CommandMaxHeight = 460.0;

    public static IslandMetrics ForState(IslandState state, double? commandResultsHeight = null) => state switch
    {
        IslandState.Hidden => new(0, 0, 0, false),
        IslandState.Resting => new(180, 36, 12, false),
        IslandState.Alert => new(380, 84, 20, false),
        IslandState.Peek => new(420, 132, 24, false),
        IslandState.Command => new(
            680,
            Math.Clamp(commandResultsHeight ?? CommandBaseHeight, CommandBaseHeight, CommandMaxHeight),
            20,
            TakesKeyboardFocus: true),
        IslandState.Panel => new(720, 420, 28, TakesKeyboardFocus: false, TakesFocusOnClickOnly: true),
        IslandState.Drop => new(520, 120, 24, false),
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null)
    };
}
