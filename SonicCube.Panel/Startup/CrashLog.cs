using System.IO;

namespace SonicCube.Panel.Startup;

/// <summary>Appends crash reports to a file, keeping at most that file and one older one.</summary>
internal sealed class CrashLog(string path, long maxBytes = 1024 * 1024)
{
    private readonly object _sync = new();

    internal string OlderPath { get; } = Path.ChangeExtension(path, ".old.log");

    public void Write(string source, Exception? exception)
    {
        try
        {
            lock (_sync)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var current = new FileInfo(path);
                if (current.Exists && current.Length >= maxBytes) File.Move(path, OlderPath, overwrite: true);
                File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {source}: {exception}\n\n");
            }
        }
        catch
        {
            // Reporting a crash must never cause another one.
        }
    }
}
