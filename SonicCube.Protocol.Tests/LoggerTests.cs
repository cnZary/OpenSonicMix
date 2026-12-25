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
}
