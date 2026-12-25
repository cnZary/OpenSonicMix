using System.Text.RegularExpressions;
using SonicCube.Tray.Logging;

namespace SonicCube.Protocol.Tests;

/// <summary>The logger is shared by the whole process, so nothing else may run at the same time.</summary>
[TestClass]
[DoNotParallelize]
public sealed class LoggerTests
{
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(5)]
    public void Rotation_KeepsTheNewestFilesUpToTheLimit(int maxFiles)
    {
        string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "SonicCube-log-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            // Earlier versions kept one file too many, and the limit may have been higher before.
            for (int i = 1; i <= 7; i++) File.WriteAllText(Path.Combine(directory, $"tray.{i}.log"), "old");
            File.WriteAllText(Path.Combine(directory, "tray.notes.log"), "not a log of the Tray");

            const int count = 60; // About 600 KB: enough to fill nine files of the smallest size.
            Logger.Start(directory, maxFileSizeBytes: 0, maxFiles);
            for (int i = 0; i < count; i++) Logger.Info("Test", $"#{i}# " + new string('x', 10_000));
            Logger.Stop();

            string[] expected = Enumerable.Range(0, maxFiles).Select(i => i == 0 ? "tray.log" : $"tray.{i}.log").Append("tray.notes.log").Order().ToArray();
            CollectionAssert.AreEqual(expected, Directory.GetFiles(directory).Select(Path.GetFileName).Order().ToArray());

            // From the oldest file to the newest one there must be no gap, up to the last message.
            var numbers = Enumerable.Range(0, maxFiles).Reverse()
                .SelectMany(i => Regex.Matches(File.ReadAllText(Path.Combine(directory, i == 0 ? "tray.log" : $"tray.{i}.log")), @"#(\d+)#"))
                .Select(match => int.Parse(match.Groups[1].Value)).ToArray();
            CollectionAssert.AreEqual(Enumerable.Range(count - numbers.Length, numbers.Length).ToArray(), numbers);
            Assert.IsGreaterThan((maxFiles - 1) * 5, numbers.Length);
        }
        finally
        {
            Logger.Stop();
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    [DataRow("tray.log", FileShare.ReadWrite)]
    [DataRow("tray.1.log", FileShare.Read)]
    [DataRow("tray.3.log", FileShare.Read)]
    public void FileThatAnotherProgramKeepsOpen_IsMovedLaterWithoutLosingAnything(string open, FileShare share)
    {
        string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "SonicCube-log-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string log = Path.Combine(directory, "tray.log");
            for (int i = 1; i <= 4; i++) File.WriteAllText(Path.Combine(directory, $"tray.{i}.log"), $"old {i}");
            int count = 0;
            void Write(int messages)
            {
                for (int i = 0; i < messages; i++) Logger.Info("Test", $"#{count++}# " + new string('x', 10_000));
            }

            Logger.Start(directory, maxFileSizeBytes: 0, maxFiles: 5);
            Write(1);
            WaitForMessage(log, 0);
            // Without FileShare.Delete, the file can be neither moved nor replaced.
            using (new FileStream(Path.Combine(directory, open), FileMode.Open, FileAccess.Read, share))
            {
                Write(15); // Enough for several attempts.
                WaitForMessage(log, count - 1);
                Logger.Stop();
                Logger.Start(directory, maxFileSizeBytes: 0, maxFiles: 5);
                Write(10);
                WaitForMessage(log, count - 1);
            }
            Write(7);
            Logger.Stop();

            // As if the files had been moved once: only the oldest one is gone.
            Assert.HasCount(5, Directory.GetFiles(directory));
            for (int i = 1; i <= 3; i++) Assert.AreEqual($"old {i}", File.ReadAllText(Path.Combine(directory, $"tray.{i + 1}.log")));
            string moved = File.ReadAllText(Path.Combine(directory, "tray.1.log")), current = File.ReadAllText(log);
            CollectionAssert.AreEqual(Enumerable.Range(0, count).ToArray(),
                Regex.Matches(moved + current, @"#(\d+)#").Select(match => int.Parse(match.Groups[1].Value)).ToArray());
            Assert.IsLessThanOrEqualTo(64 * 1024, current.Length);
        }
        finally
        {
            Logger.Stop();
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public void FileThatStaysOpenInAnotherProgram_DoesNotLetTheLogGrowForever()
    {
        string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "SonicCube-log-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string log = Path.Combine(directory, "tray.log"), old = Path.Combine(directory, "tray.1.log");
            File.WriteAllText(old, "old");
            using (new FileStream(old, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Logger.Start(directory, maxFileSizeBytes: 0, maxFiles: 2);
                for (int i = 0; i < 100; i++) // About 1 MB
                {
                    Logger.Info("Test", $"#{i}# " + new string('x', 10_000));
                    if (i % 10 != 9) continue;
                    WaitForMessage(log, i);
                    // Two files of 64 KB, and the 64 KB between two attempts.
                    Assert.IsLessThanOrEqualTo(3 * 64 * 1024, new FileInfo(log).Length);
                }
                Logger.Stop();
            }
            Assert.AreEqual("old", File.ReadAllText(old));
        }
        finally
        {
            Logger.Stop();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void WaitForMessage(string file, int number)
    {
        bool written = SpinWait.SpinUntil(() =>
        {
            Thread.Sleep(20);
            if (!File.Exists(file)) return false;
            using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            return reader.ReadToEnd().Contains($"#{number}#");
        }, TimeSpan.FromSeconds(5));
        Assert.IsTrue(written, $"Message {number} is not in the log.");
    }

    [TestMethod]
    [DataRow(1, 64 * 1024)]
    [DataRow(3, 64 * 1024)]
    [DataRow(3, 200 * 1024)] // The limit was higher before.
    public void FileThatIsAlreadyFullAtStart_LosesNoMessage(int maxFiles, int oldSize)
    {
        string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "SonicCube-log-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string log = Path.Combine(directory, "tray.log"), old = new('o', oldSize);
            File.WriteAllText(log, old);

            Logger.Start(directory, maxFileSizeBytes: 0, maxFiles);
            for (int i = 0; i < 3; i++) Logger.Info("Test", $"#{i}#");
            Logger.Stop();

            CollectionAssert.AreEqual(new[] { "#0#", "#1#", "#2#" }, Regex.Matches(File.ReadAllText(log), @"#\d+#").Select(match => match.Value).ToArray());
            Assert.HasCount(Math.Min(maxFiles, 2), Directory.GetFiles(directory));
            if (maxFiles > 1) Assert.AreEqual(old, File.ReadAllText(Path.Combine(directory, "tray.1.log")));
        }
        finally
        {
            Logger.Stop();
            Directory.Delete(directory, recursive: true);
        }
    }
}
