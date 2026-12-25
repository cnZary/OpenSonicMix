using SonicCube.Tray.Settings;

namespace SonicCube.Protocol.Tests;

[TestClass]
public sealed class SettingsStoreTests
{
    private string _directory = null!;

    [TestInitialize]
    public void Initialize() => _directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "SonicCube-settings-" + Guid.NewGuid().ToString("N"))).FullName;

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_directory, true);

    [TestMethod]
    public void SuccessfulUpdate_PersistsBeforePublishingAndDoesNotMutatePreviousSnapshot()
    {
        var path = Path.Combine(_directory, "settings.json");
        var store = new SettingsStore(path);
        var previous = store.Current;
        int notifications = 0;
        store.Changed += updated =>
        {
            notifications++;
            Assert.AreSame(updated, store.Current);
            var saved = new SettingsStore(path).Load();
            Assert.AreEqual("zh-CN", saved.Language);
            Assert.IsTrue(saved.Startup.EnableEFX);
            Assert.AreEqual(WorkMode.LowResource, saved.Mode);
        };
        Assert.IsTrue(store.TryApplyUpdate(s => { s.Language = "zh-CN"; s.Startup.EnableEFX = true; s.Mode = WorkMode.LowResource; }, out var error), error);
        Assert.AreEqual(1, notifications);
        Assert.AreEqual("auto", previous.Language);
        Assert.IsFalse(previous.Startup.EnableEFX);
        Assert.AreEqual(WorkMode.FastConnection, previous.Mode);
        Assert.IsEmpty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [TestMethod]
    public void WriteFailure_PreservesSettingsAndDoesNotNotifySuccess()
    {
        var blockedDirectory = Path.Combine(_directory, "blocked");
        File.WriteAllText(blockedDirectory, "This file prevents creating the settings directory.");
        var store = new SettingsStore(Path.Combine(blockedDirectory, "settings.json"));
        var previous = store.Current;
        int notifications = 0;
        store.Changed += _ => notifications++;
        Assert.IsFalse(store.TryApplyUpdate(s => { s.Startup.Enable48V = true; s.Mode = WorkMode.LowResource; }, out var error));
        Assert.IsFalse(string.IsNullOrWhiteSpace(error));
        Assert.AreSame(previous, store.Current);
        Assert.IsFalse(store.Current.Startup.Enable48V);
        Assert.AreEqual(WorkMode.FastConnection, store.Current.Mode);
        Assert.AreEqual(0, notifications);
        store.Save(); // Compatibility entry point must not send a success notification either.
        Assert.AreEqual(0, notifications);
    }

    [TestMethod]
    public void MutationFailure_PreservesDiskAndDeeplyNestedPreviousValues()
    {
        var path = Path.Combine(_directory, "settings.json");
        var store = new SettingsStore(path);
        store.Save();
        string before = File.ReadAllText(path);
        Assert.IsFalse(store.TryApplyUpdate(s => { s.Panel.AlwaysOnTop = true; s.Startup.PhantomPowerConsent = true; throw new IOException("injected failure"); }, out var error));
        Assert.AreEqual("injected failure", error);
        Assert.IsFalse(store.Current.Panel.AlwaysOnTop);
        Assert.IsFalse(store.Current.Startup.PhantomPowerConsent);
        Assert.AreEqual(before, File.ReadAllText(path));
    }

    [TestMethod]
    public void FailedPersistence_CanBeRetriedAfterStorageRecovers()
    {
        var blockedDirectory = Path.Combine(_directory, "retry");
        File.WriteAllText(blockedDirectory, "block directory creation");
        var path = Path.Combine(blockedDirectory, "settings.json");
        var store = new SettingsStore(path);
        int notifications = 0;
        store.Changed += _ => notifications++;
        Assert.IsFalse(store.TryApplyUpdate(s => s.Language = "en", out _));
        Assert.AreEqual("auto", store.Current.Language);
        File.Delete(blockedDirectory);
        Assert.IsTrue(store.TryApplyUpdate(s => s.Language = "en", out var error), error);
        Assert.AreEqual("en", store.Current.Language);
        Assert.AreEqual("en", new SettingsStore(path).Load().Language);
        Assert.AreEqual(1, notifications);
    }

    [TestMethod]
    [DataRow("""{"language":"zh-CN","startWithWindows":true,}""")]
    [DataRow("""{"language":"zh-CN","startup":{"enable48V":tr""")]
    [DataRow("null")]
    [DataRow("")]
    public void DamagedFile_IsBackedUpBeforeDefaultsReplaceIt(string damaged)
    {
        var path = Path.Combine(_directory, "settings.json");
        File.WriteAllText(path, damaged);
        var store = new SettingsStore(path);
        Assert.AreEqual("auto", store.Load().Language);
        string backup = Directory.GetFiles(_directory, "settings.damaged-*.json").Single();
        Assert.AreEqual(damaged, File.ReadAllText(backup));
        StringAssert.Contains(store.LoadWarning, Path.GetFileName(backup));

        // Restarting with the same damaged file must not pile up copies.
        new SettingsStore(path).Load();
        Assert.HasCount(1, Directory.GetFiles(_directory, "settings.damaged-*.json"));

        Assert.IsTrue(store.TryApplyUpdate(s => s.Panel.AlwaysOnTop = true, out var error), error);
        Assert.AreEqual(damaged, File.ReadAllText(backup));
        var reopened = new SettingsStore(path);
        Assert.IsTrue(reopened.Load().Panel.AlwaysOnTop);
        Assert.IsNull(reopened.LoadWarning);
    }

    [TestMethod]
    [DataRow("language")]
    [DataRow("workMode")]
    [DataRow("startup")]
    [DataRow("panel")]
    [DataRow("logging")]
    public void NullSetting_GetsItsDefaultAndTheOthersAreKept(string name)
    {
        var path = Path.Combine(_directory, "settings.json");
        var json = System.Text.Json.Nodes.JsonNode.Parse("""
            {
              "language": "zh-CN", "startWithWindows": true, "workMode": "lowResource", "idleDisconnectSeconds": 30,
              "startup": { "enable48V": true }, "panel": { "alwaysOnTop": true }, "logging": { "maxFiles": 3 }
            }
            """)!;
        json[name] = null;
        File.WriteAllText(path, json.ToJsonString());

        var store = new SettingsStore(path);
        store.Load();
        Check(store);
        Assert.IsTrue(store.TryApplyUpdate(s => s.Startup.EnableEFX = true, out var error), error);
        var reopened = new SettingsStore(path);
        reopened.Load();
        Check(reopened);
        Assert.IsTrue(reopened.Current.Startup.EnableEFX);
        Assert.HasCount(1, Directory.GetFiles(_directory), "The file is readable, so there is nothing to back up.");

        void Check(SettingsStore loaded)
        {
            Assert.IsNull(loaded.LoadWarning);
            var settings = loaded.Current;
            Assert.IsTrue(settings.StartWithWindows);
            Assert.AreEqual(30, settings.IdleDisconnectSeconds);
            Assert.AreEqual(name == "language" ? "auto" : "zh-CN", settings.Language);
            Assert.AreEqual(name == "workMode" ? WorkMode.FastConnection : WorkMode.LowResource, settings.Mode);
            Assert.AreEqual(name != "startup", settings.Startup.Enable48V);
            Assert.AreEqual(name != "panel", settings.Panel.AlwaysOnTop);
            Assert.AreEqual(name == "logging" ? 5 : 3, settings.Logging.MaxFiles);
        }
    }

    [TestMethod]
    public void UnreadableFile_IsNotOverwrittenUntilItCanBeBackedUp()
    {
        const string original = """{"language":"zh-CN"}""";
        var path = Path.Combine(_directory, "settings.json");
        File.WriteAllText(path, original);
        var store = new SettingsStore(path);
        // Delete sharing lets the file be replaced while it cannot be read.
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Delete))
        {
            Assert.AreEqual("auto", store.Load().Language);
            Assert.IsNotNull(store.LoadWarning);
            Assert.IsFalse(store.TryApplyUpdate(s => s.Panel.AlwaysOnTop = true, out _));
            Assert.IsFalse(store.Current.Panel.AlwaysOnTop);
        }
        Assert.AreEqual(original, File.ReadAllText(path));
        Assert.IsTrue(store.TryApplyUpdate(s => s.Panel.AlwaysOnTop = true, out var error), error);
        Assert.AreEqual(original, File.ReadAllText(Directory.GetFiles(_directory, "settings.damaged-*.json").Single()));
    }

    [TestMethod]
    public void MissingOrValidFile_ReportsNothingAndCreatesNoBackup()
    {
        var path = Path.Combine(_directory, "settings.json");
        var store = new SettingsStore(path);
        store.Load();
        Assert.IsNull(store.LoadWarning);
        store.Save();
        store.Load();
        Assert.IsNull(store.LoadWarning);
        Assert.HasCount(1, Directory.GetFiles(_directory));
    }
}
