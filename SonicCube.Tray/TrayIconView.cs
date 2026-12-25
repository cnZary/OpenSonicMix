using SonicCube.Protocol.Models;
using SonicCube.Shared.Ipc;
using SonicCube.Tray.Localization;

namespace SonicCube.Tray;

/// <summary>The knob that is drawn as the tray icon.</summary>
/// <param name="Step">Its position from 0 to 10. One step is 10 %.</param>
/// <param name="IsLit">False draws it in grey: the device is not connected.</param>
internal readonly record struct KnobPicture(int Step, bool IsLit, bool IsMuted);

/// <summary>What the tray icon shows at the moment.</summary>
/// <param name="Knob">Null for the icon of the program.</param>
internal sealed record TrayIconView(KnobPicture? Knob, string Tip)
{
    private static readonly string[] Channels = ["MIC 1", "LINE/INST 2", "USB", "OTG"];

    /// <param name="state">The last known state of the device, or null if it was never connected.</param>
    /// <param name="staysConnected">
    /// False in low-resource mode. Being disconnected is normal there, and the device keeps its settings, so the
    /// last known ones are shown as if it were connected.
    /// </param>
    public static TrayIconView Create(TrayIconSource source, DeviceStateDto? state, bool staysConnected, string language)
    {
        string Text(TrayStrings.Key key) => TrayStrings.Get(key, language);
        string title = Text(TrayStrings.Key.AppTitle);
        if (source == TrayIconSource.Fixed) return new(null, title);
        if (state is null) return new(new KnobPicture(0, false, false), $"{title}\n{Text(TrayStrings.Key.NoStateYet)}");

        double level = source.IsSend ? ValueMapping.SendToUi(state.Send[source.Channel])
            : (ValueMapping.FaderDbToPosition(state.VolPot[source.Channel]) - LowestFader) / (HighestFader - LowestFader) * 100;
        int percent = Math.Clamp((int)Math.Round(level), 0, 100);
        bool muted = state.MuteSw[source.Channel] != 0, lit = state.Connected || !staysConnected;

        string value = source.IsSend ? $"{Text(TrayStrings.Key.Send)}: {percent}%"
            : $"{Text(TrayStrings.Key.Volume)}: {ValueMapping.FaderText(state.VolPot[source.Channel])} dB";
        string tip = $"{title}\n{Channels[source.Channel]} {value}";
        if (muted) tip += $" ({Text(TrayStrings.Key.Muted)})";
        if (!lit) tip += $"\n{Text(TrayStrings.Key.ErrNotConnected)}";
        return new(new KnobPicture((percent + 5) / 10, lit, muted), tip);
    }

    // The ends of the fader on its evenly spaced scale, see ValueMapping.FaderDbToPosition.
    private const double LowestFader = -51, HighestFader = 10;
}
