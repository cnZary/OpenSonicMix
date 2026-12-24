using System.IO;
using SonicCube.Panel.Startup;

namespace SonicCube.Panel.Tests;

[TestClass]
public sealed class CrashLogTests
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "soniccube-crash-" + Guid.NewGuid().ToString("N"));

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    [TestMethod]
    public void Write_CreatesTheFolderAndAppendsReports()
    {
        string path = Path.Combine(_folder, "panel_crash.log");
        var log = new CrashLog(path);
        log.Write("Dispatcher", new InvalidOperationException("first"));
        log.Write("Task", null);
        string text = File.ReadAllText(path);
        StringAssert.Contains(text, "Dispatcher: System.InvalidOperationException: first");
        StringAssert.Contains(text, "Task: ");
        Assert.IsFalse(File.Exists(log.OlderPath));
    }

    [TestMethod]
    public void Write_KeepsOnlyOneOlderFileAndTheNewestReports()
    {
        const int limit = 2000;
        string path = Path.Combine(_folder, "panel_crash.log");
        var log = new CrashLog(path, limit);
        for (int i = 0; i < 300; i++) log.Write("Dispatcher", new InvalidOperationException($"crash {i}."));

        CollectionAssert.AreEquivalent(new[] { path, log.OlderPath }, Directory.GetFiles(_folder));
        Assert.AreEqual("panel_crash.old.log", Path.GetFileName(log.OlderPath));
        foreach (string file in Directory.GetFiles(_folder))
            Assert.IsLessThan(limit + 200L, new FileInfo(file).Length, file);
        StringAssert.Contains(File.ReadAllText(path), "crash 299.");
    }

    [TestMethod]
    public void Write_FromSeveralThreadsLosesNothing()
    {
        string path = Path.Combine(_folder, "panel_crash.log");
        var log = new CrashLog(path);
        Parallel.For(0, 200, i => log.Write("Task", new InvalidOperationException($"crash {i}.")));
        string text = File.ReadAllText(path);
        for (int i = 0; i < 200; i++) StringAssert.Contains(text, $"crash {i}.");
    }

    [TestMethod]
    public void Write_IgnoresAnUnusableFile()
    {
        string path = Path.Combine(_folder, "panel_crash.log");
        Directory.CreateDirectory(path); // A folder with the log's name cannot be written.
        new CrashLog(path).Write("Startup", new InvalidOperationException("crash"));
        Assert.IsTrue(Directory.Exists(path));
    }
}
