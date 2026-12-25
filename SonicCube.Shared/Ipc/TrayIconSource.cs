namespace SonicCube.Shared.Ipc;

/// <summary>What the tray icon shows: the send level or the volume of a channel, or a picture that never changes.</summary>
/// <param name="Name">The name in settings.json and in the messages between Panel and Tray.</param>
/// <param name="Channel">0 = MIC 1, 1 = LINE/INST 2, 2 = USB, 3 = OTG.</param>
/// <param name="IsSend">The send level instead of the volume. Only the first two channels have one.</param>
public sealed record TrayIconSource(string Name, int Channel, bool IsSend)
{
    public static readonly TrayIconSource Default = new("mic1Send", 0, true);
    public static readonly TrayIconSource Fixed = new("fixed", -1, false);

    /// <summary>In the order in which the settings window lists them.</summary>
    public static readonly IReadOnlyList<TrayIconSource> All =
    [
        Default, new("line2Send", 1, true),
        new("mic1Volume", 0, false), new("line2Volume", 1, false), new("usbVolume", 2, false), new("otgVolume", 3, false),
        Fixed,
    ];

    public static TrayIconSource? Find(string? name) => All.FirstOrDefault(s => s.Name == name);
}
