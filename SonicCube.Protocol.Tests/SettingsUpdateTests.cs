using SonicCube.Shared.Ipc;
using SonicCube.Tray.Settings;

namespace SonicCube.Protocol.Tests;

[TestClass]
public sealed class SettingsUpdateTests
{
    private readonly List<bool> _autostartCalls = new();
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
        if (File.Exists(_path)) File.SetAttributes(_path, FileAttributes.Normal);
        Directory.Delete(_directory, true);
    }

    private SettingsStore StoreWithAutostart(bool enabled)
    {
        var store = new SettingsStore(_path);
        store.ApplyUpdate(s => s.StartWithWindows = enabled);
        return store;
    }

    private bool Allowed(bool enable) { _autostartCalls.Add(enable); return true; }
    private bool Refused(bool enable) { _autostartCalls.Add(enable); return false; }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void AutostartThatWindowsRefuses_IsReportedAndNothingIsSaved(bool enable)
    {
        var store = StoreWithAutostart(!enable);
        string before = File.ReadAllText(_path);
        int notifications = 0;
        store.Changed += _ => notifications++;
        Assert.AreEqual("autostart", SettingsUpdate.Apply(store, new SettingsDto { StartWithWindows = enable, Language = "en-US" }, Refused, out _));
        Assert.AreEqual(!enable, store.Current.StartWithWindows);
        Assert.AreEqual(before, File.ReadAllText(_path));
        Assert.AreEqual(0, notifications);
        CollectionAssert.AreEqual(new[] { enable }, _autostartCalls);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void AutostartThatWindowsAccepts_IsSaved(bool enable)
    {
        var store = StoreWithAutostart(!enable);
        Assert.IsNull(SettingsUpdate.Apply(store, new SettingsDto { StartWithWindows = enable }, Allowed, out var error), error);
        Assert.AreEqual(enable, new SettingsStore(_path).Load().StartWithWindows);
        CollectionAssert.AreEqual(new[] { enable }, _autostartCalls);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void OtherSettings_CanBeSavedWhileWindowsRefusesAutostartChanges(bool autostart)
    {
        var store = StoreWithAutostart(autostart);
        // The Panel always sends every field, also the unchanged ones.
        var dto = new SettingsDto
        {
            StartWithWindows = autostart, Language = "zh-CN", WorkMode = "lowResource", IdleDisconnectSeconds = 30, Enable48V = true,
            EnableEFX = true, ReapplyOnReconnect = false, PhantomPowerConsent = true, AlwaysOnTop = true,
        };
        Assert.IsNull(SettingsUpdate.Apply(store, dto, Refused, out var error), error);
        var saved = new SettingsStore(_path).Load();
        Assert.AreEqual(autostart, saved.StartWithWindows);
        Assert.AreEqual("zh-CN", saved.Language);
        Assert.AreEqual(WorkMode.LowResource, saved.Mode);
        Assert.AreEqual(30, saved.IdleDisconnectSeconds);
        Assert.IsTrue(saved.Startup.Enable48V && saved.Startup.EnableEFX && saved.Startup.PhantomPowerConsent && saved.Panel.AlwaysOnTop);
        Assert.IsFalse(saved.Startup.ReapplyOnReconnect);
        CollectionAssert.AreEqual(new[] { autostart }, _autostartCalls, "An entry that no longer matches is repaired.");
    }

    [TestMethod]
    [DataRow("turbo", null, null, "workMode='turbo'")]
    [DataRow(null, "xx-YY", null, "language='xx-YY'")]
    [DataRow(null, null, -1, "idleDisconnectSeconds=-1")]
    public void InvalidSetting_IsReportedAndNotEvenAutostartIsChanged(string? mode, string? language, int? idleSeconds, string expected)
    {
        var store = StoreWithAutostart(false);
        string before = File.ReadAllText(_path);
        var dto = new SettingsDto { StartWithWindows = true, WorkMode = mode, Language = language, IdleDisconnectSeconds = idleSeconds };
        Assert.AreEqual("bad_settings", SettingsUpdate.Apply(store, dto, Allowed, out var error));
        StringAssert.Contains(error, expected);
        Assert.AreEqual(before, File.ReadAllText(_path));
        Assert.IsEmpty(_autostartCalls);
    }

    [TestMethod]
    public void FailedSave_RestoresTheAutostartEntry()
    {
        var store = StoreWithAutostart(false);
        File.SetAttributes(_path, FileAttributes.ReadOnly);
        Assert.AreEqual("settings_save", SettingsUpdate.Apply(store, new SettingsDto { StartWithWindows = true }, Allowed, out var error));
        Assert.IsFalse(string.IsNullOrEmpty(error));
        Assert.IsFalse(store.Current.StartWithWindows);
        CollectionAssert.AreEqual(new[] { true, false }, _autostartCalls);

        _autostartCalls.Clear();
        Assert.AreEqual("settings_save", SettingsUpdate.Apply(store, new SettingsDto { Language = "en-US" }, Allowed, out _));
        Assert.IsEmpty(_autostartCalls);
    }
}
