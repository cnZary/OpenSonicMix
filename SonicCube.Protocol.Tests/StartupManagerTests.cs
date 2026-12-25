using System.Runtime.Versioning;

namespace SonicCube.Protocol.Tests;

[TestClass]
[SupportedOSPlatform("windows")]
public sealed class StartupManagerTests
{
    private readonly TestAutostart _autostart = new();

    [TestCleanup]
    public void Cleanup() => _autostart.Dispose();

    [TestMethod]
    public void Entry_IsAddedCorrectedAndRemoved()
    {
        Assert.IsNotNull(_autostart.Manager.Change(true));
        Assert.AreEqual(TestAutostart.ExpectedEntry, _autostart.Entry);
        _autostart.Entry = @"""C:\old folder\SonicCube.Tray.exe""";
        _autostart.Manager.Repair(true); // The program was moved.
        Assert.AreEqual(TestAutostart.ExpectedEntry, _autostart.Entry);
        Assert.IsNotNull(_autostart.Manager.Change(false));
        Assert.IsNull(_autostart.Entry);
        Assert.IsNotNull(_autostart.Manager.Change(false), "Already removed.");
        _autostart.Manager.Repair(true);
        Assert.AreEqual(TestAutostart.ExpectedEntry, _autostart.Entry);
        _autostart.Manager.Repair(false);
        Assert.IsNull(_autostart.Entry);
    }

    [TestMethod]
    [DataRow(null, false)]
    [DataRow("", false)]
    [DataRow("020000000000000000000000", false)]
    [DataRow("060000000000000000000000", false)]
    [DataRow(TestAutostart.Blocked, true)]
    [DataRow("07000000A7A7306789ECDA01", true)]
    public void BlockInTaskManager_IsRecognized(string? note, bool blocked)
    {
        if (note is not null) _autostart.Note = note;
        Assert.AreEqual(blocked, _autostart.Manager.IsBlocked);
    }

    [TestMethod]
    public void Block_IsOnlyRemovedWhenTheUserTurnsAutostartOn()
    {
        _autostart.Block();
        _autostart.Manager.Repair(true);
        Assert.AreEqual(TestAutostart.ExpectedEntry, _autostart.Entry);
        Assert.AreEqual(TestAutostart.Blocked, _autostart.Note, "Starting the program must not undo the choice made in Task Manager.");
        Assert.IsNotNull(_autostart.Manager.Change(false));
        Assert.AreEqual(TestAutostart.Blocked, _autostart.Note);

        Assert.IsNotNull(_autostart.Manager.Change(true));
        Assert.IsFalse(_autostart.Manager.IsBlocked);
        Assert.IsTrue(_autostart.WindowsStartsTheProgram);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Undo_RestoresWhatWasThereBefore(bool enable)
    {
        const string oldEntry = @"""C:\old folder\SonicCube.Tray.exe""";
        _autostart.Entry = oldEntry;
        _autostart.Block();
        var undo = _autostart.Manager.Change(enable);
        Assert.AreNotEqual(oldEntry, _autostart.Entry);
        undo!();
        Assert.AreEqual(oldEntry, _autostart.Entry);
        Assert.AreEqual(TestAutostart.Blocked, _autostart.Note);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void RefusedChange_IsReported(bool enable)
    {
        Assert.IsNotNull(_autostart.Manager.Change(!enable));
        object? before = _autostart.Entry;
        _autostart.RefuseEntryChanges();
        Assert.IsNull(_autostart.Manager.Change(enable));
        Assert.AreEqual(before, _autostart.Entry);
        Assert.IsNotNull(_autostart.Manager.Change(!enable), "Nothing needs to change, so nothing can be refused.");
        _autostart.Manager.Repair(enable);
        Assert.AreEqual(before, _autostart.Entry);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void PartlyRefusedChange_ChangesNothing(bool refuseEntry)
    {
        _autostart.Block();
        if (refuseEntry) _autostart.RefuseEntryChanges(); else _autostart.RefuseNoteChanges();
        Assert.IsNull(_autostart.Manager.Change(true));
        Assert.IsNull(_autostart.Entry);
        Assert.AreEqual(TestAutostart.Blocked, _autostart.Note);
    }

    [TestMethod]
    public void MissingKey_OnlyMattersForAdding()
    {
        var manager = _autostart.WithoutKeys;
        Assert.IsFalse(manager.IsBlocked);
        Assert.IsNull(manager.Change(true));
        Assert.IsNotNull(manager.Change(false));
    }
}
