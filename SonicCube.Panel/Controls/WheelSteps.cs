using System.Windows.Input;

namespace SonicCube.Panel.Controls;

/// <summary>
/// Counts whole steps of the mouse wheel. A touchpad or a finely divided wheel reports many small parts of a step,
/// and taking each of them for a whole one would, for example, send the volume straight to its maximum.
/// </summary>
internal struct WheelSteps
{
    private int _rest;

    /// <returns>How many steps this movement completes: positive for up, negative for down, 0 if there is more to come.</returns>
    public int Add(int delta)
    {
        if (Math.Sign(delta) != Math.Sign(_rest)) _rest = 0; // Turning back does not first have to make up for the rest.
        _rest += delta;
        int steps = _rest / Mouse.MouseWheelDeltaForOneLine;
        _rest %= Mouse.MouseWheelDeltaForOneLine;
        return steps;
    }
}
