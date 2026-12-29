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
/// Effective-pixel geometry and focus behaviour for an Island state (PRD §4.1).
/// </summary>
public sealed record IslandMetrics(
    double Width,
    double Height,
    double CornerRadius,
    bool TakesKeyboardFocus,
    bool TakesFocusOnClickOnly = false)
{
    public const double TopMarginPx = 6.0;
    public const double CommandBaseHeight = 64.0;
    public const double CommandMaxHeight = 460.0;

    public static IslandMetrics ForState(IslandState state, double? commandResultsHeight = null) => state switch
    {
        IslandState.Hidden => new(0, 0, 0, false),
        IslandState.Resting => new(180, 36, 18, false),
        IslandState.Alert => new(380, 84, 28, false),
        IslandState.Peek => new(420, 132, 32, false),
        IslandState.Command => new(
            680,
            Math.Clamp(commandResultsHeight ?? CommandBaseHeight, CommandBaseHeight, CommandMaxHeight),
            28,
            TakesKeyboardFocus: true),
        IslandState.Panel => new(720, 420, 36, TakesKeyboardFocus: false, TakesFocusOnClickOnly: true),
        IslandState.Drop => new(520, 120, 32, false),
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null)
    };
}
