using System.Runtime.Versioning;
using SonicCube.Shared.Ipc;
using SonicCube.Tray.Settings;

namespace SonicCube.Protocol.Tests;

[TestClass]
[SupportedOSPlatform("windows")]
public sealed class SettingsUpdateTests
{
    private readonly TestAutostart _autostart = new();
    private string _directory = null!;
    private string _path = null!;

    [TestInitialize]
    public void Initialize()
    {
        _directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "SonicCube-update-" + Guid.NewGuid().ToString("N"))).FullName;
        _path = Path.Combine(_directory, "settings.json");
    }

    [TestCleanup]
    public void Cleanup()
    {
        _autostart.Dispose();
        if (File.Exists(_path)) File.SetAttributes(_path, FileAttributes.Normal);
        Directory.Delete(_directory, true);
    }

    private SettingsStore StoreWithAutostart(bool enabled)
    {
        var store = new SettingsStore(_path);
        store.ApplyUpdate(s => s.StartWithWindows = enabled);
        _autostart.Manager.Repair(enabled);
        return store;
    }

    private string? Update(SettingsStore store, SettingsDto dto, out string? error, bool? shown = null) =>
        SettingsUpdate.Apply(store, dto, _autostart.Manager, shown ?? store.Current.StartWithWindows, out error);

    private static object? EntryFor(bool enabled) => enabled ? TestAutostart.ExpectedEntry : null;

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void AutostartThatWindowsRefuses_IsReportedAndNothingIsSaved(bool enable)
    {
        var store = StoreWithAutostart(!enable);
        string before = File.ReadAllText(_path);
        int notifications = 0;
        store.Changed += _ => notifications++;
        _autostart.RefuseEntryChanges();
        Assert.AreEqual("autostart", Update(store, new SettingsDto { StartWithWindows = enable, Language = "en-US" }, out _));
        Assert.AreEqual(!enable, store.Current.StartWithWindows);
        Assert.AreEqual(before, File.ReadAllText(_path));
        Assert.AreEqual(0, notifications);
        Assert.AreEqual(EntryFor(!enable), _autostart.Entry);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void AutostartThatWindowsAccepts_IsSaved(bool enable)
    {
        var store = StoreWithAutostart(!enable);
        Assert.IsNull(Update(store, new SettingsDto { StartWithWindows = enable }, out var error), error);
        Assert.AreEqual(enable, new SettingsStore(_path).Load().StartWithWindows);
        Assert.AreEqual(EntryFor(enable), _autostart.Entry);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void OtherSettings_CanBeSavedWhileWindowsRefusesAutostartChanges(bool autostart)
    {
        var store = StoreWithAutostart(!autostart);
        store.ApplyUpdate(s => s.StartWithWindows = autostart); // The entry does not match, and cannot be repaired.
        _autostart.RefuseEntryChanges();
        // The Panel always sends every field, also the unchanged ones.
        var dto = new SettingsDto
        {
            StartWithWindows = autostart, Language = "zh-CN", WorkMode = "lowResource", IdleDisconnectSeconds = 30, Enable48V = true,
            EnableEFX = true, ReapplyOnReconnect = false, PhantomPowerConsent = true, AlwaysOnTop = true,
            TrayIcon = "usbVolume",
        };
        Assert.IsNull(Update(store, dto, out var error), error);
        var saved = new SettingsStore(_path).Load();
        Assert.AreEqual(autostart, saved.StartWithWindows);
        Assert.AreEqual("zh-CN", saved.Language);
        Assert.AreEqual(WorkMode.LowResource, saved.Mode);
        Assert.AreEqual(30, saved.IdleDisconnectSeconds);
        Assert.IsTrue(saved.Startup.Enable48V && saved.Startup.EnableEFX && saved.Startup.PhantomPowerConsent && saved.Panel.AlwaysOnTop);
        Assert.IsFalse(saved.Startup.ReapplyOnReconnect);
        Assert.AreEqual("usbVolume", saved.TrayIcon.Name);

        _autostart.AllowChanges();
        Assert.IsNull(Update(store, dto, out error), error);
        Assert.AreEqual(EntryFor(autostart), _autostart.Entry, "An entry that no longer matches is repaired.");
    }

    [TestMethod]
    [DataRow(true)] // The window was opened before the change in Task Manager.
    [DataRow(false)]
    public void OtherSettings_DoNotUndoTheChoiceMadeInTaskManager(bool shown)
    {
        var store = StoreWithAutostart(true);
        _autostart.Block();
        Assert.IsNull(Update(store, new SettingsDto { StartWithWindows = shown, AlwaysOnTop = true }, out var error, shown), error);
        Assert.AreEqual(TestAutostart.Blocked, _autostart.Note);
        Assert.IsTrue(new SettingsStore(_path).Load() is { StartWithWindows: true, Panel.AlwaysOnTop: true },
            "The saved choice stays, so that turning it on again in Task Manager is enough.");
    }

    [TestMethod]
    public void TurningAutostartOn_AlsoWorksAfterItWasTurnedOffInTaskManager()
    {
        var store = StoreWithAutostart(true);
        _autostart.Block();
        Assert.IsNull(Update(store, new SettingsDto { StartWithWindows = true }, out var error, shown: false), error);
        Assert.IsTrue(_autostart.WindowsStartsTheProgram);
        Assert.IsTrue(store.Current.StartWithWindows);
    }

    [TestMethod]
    [DataRow("turbo", null, null, null, "workMode='turbo'")]
    [DataRow(null, "xx-YY", null, null, "language='xx-YY'")]
    [DataRow(null, null, -1, null, "idleDisconnectSeconds=-1")]
    [DataRow(null, null, null, "usbSend", "trayIcon='usbSend'")]
    public void InvalidSetting_IsReportedAndNotEvenAutostartIsChanged(string? mode, string? language, int? idleSeconds, string? trayIcon, string expected)
    {
        var store = StoreWithAutostart(false);
        string before = File.ReadAllText(_path);
        var dto = new SettingsDto { StartWithWindows = true, WorkMode = mode, Language = language, IdleDisconnectSeconds = idleSeconds, TrayIcon = trayIcon };
        Assert.AreEqual("bad_settings", Update(store, dto, out var error));
        StringAssert.Contains(error, expected);
        Assert.AreEqual(before, File.ReadAllText(_path));
        Assert.IsNull(_autostart.Entry);
    }

    [TestMethod]
    public void FailedSave_RestoresTheAutostartEntry()
    {
        var store = StoreWithAutostart(false);
        _autostart.Block();
        File.SetAttributes(_path, FileAttributes.ReadOnly);
        Assert.AreEqual("settings_save", Update(store, new SettingsDto { StartWithWindows = true }, out var error));
        Assert.IsFalse(string.IsNullOrEmpty(error));
        Assert.IsFalse(store.Current.StartWithWindows);
        Assert.IsNull(_autostart.Entry);
        Assert.AreEqual(TestAutostart.Blocked, _autostart.Note);

        _autostart.Entry = "left over";
        Assert.AreEqual("settings_save", Update(store, new SettingsDto { StartWithWindows = false }, out _));
        Assert.AreEqual("left over", _autostart.Entry, "Nothing was saved, so nothing is repaired either.");
    }
}
