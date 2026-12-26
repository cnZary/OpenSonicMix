using System.Windows.Threading;

namespace SonicCube.Panel.Controls;

/// <summary>Lets a control send its value while it is being dragged, but not for every movement of the mouse.</summary>
internal sealed class DragThrottle
{
    private readonly DispatcherTimer _timer;

    /// <param name="send">Sends the value that the control has by then.</param>
    public DragThrottle(Dispatcher dispatcher, Action send)
    {
        _timer = new DispatcherTimer(DispatcherPriority.Normal, dispatcher) { Interval = TimeSpan.FromMilliseconds(50) };
        _timer.Tick += (_, _) => { _timer.Stop(); send(); };
    }

    /// <summary>The value has changed. More changes until it is sent do not delay it.</summary>
    public void Queue()
    {
        if (!_timer.IsEnabled) _timer.Start();
    }

    /// <summary>Drops a change that has not been sent yet.</summary>
    public void Cancel() => _timer.Stop();
}
