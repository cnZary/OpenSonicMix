using System.Text.Json;

namespace SonicCube.Tray.Settings;

/// <summary>
/// 配置加载/保存,目录 %AppData%\SonicCubePanel\settings.json。
/// 保留未知字段以外的语义;保存时序列化全部已知字段。
/// </summary>
public sealed class SettingsStore
{
    public static string ConfigDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SonicCubePanel");

    public static string SettingsPath { get; } = Path.Combine(ConfigDir, "settings.json");
    public static string LogsDir { get; } = Path.Combine(ConfigDir, "logs");

    private readonly object _sync = new();
    private readonly string _settingsPath;
    private AppSettings _current = new();
    public AppSettings Current => Volatile.Read(ref _current);

    // True while the file on disk holds settings that were neither loaded nor backed up.
    private bool _diskUnread;

    /// <summary>
    /// Why the saved settings could not be used, or null if they were. Loading happens before the
    /// logger starts, so the caller has to report it.
    /// </summary>
    public string? LoadWarning { get; private set; }

    public SettingsStore(string? settingsPath = null) => _settingsPath = settingsPath ?? SettingsPath;

    /// <summary>配置变更事件(保存后触发)。</summary>
    public event Action<AppSettings>? Changed;

    public AppSettings Load()
    {
        lock (_sync)
        {
            LoadWarning = null;
            _diskUnread = File.Exists(_settingsPath);
            if (!_diskUnread) return Current;
            try
            {
                var json = File.ReadAllText(_settingsPath);
                var s = JsonSerializer.Deserialize(json, SettingsJsonContext.Default.AppSettings)
                    ?? throw new JsonException("内容为 null");
                Volatile.Write(ref _current, s);
                _diskUnread = false;
            }
            catch (Exception ex)
            {
                LoadWarning = $"读取配置失败,使用默认值: {ex.Message}";
                try { LoadWarning += $" 原文件已备份为 {BackUpUnreadFile()}"; }
                catch (Exception backupError) { LoadWarning += $" 备份失败,保存前将重试: {backupError.Message}"; }
            }
        }
        return Current;
    }

    /// <summary>
    /// Copies the unusable file aside. The name comes from its modification time, so restarting with
    /// the same damaged file does not pile up copies.
    /// </summary>
    private string BackUpUnreadFile()
    {
        string stamp = File.GetLastWriteTime(_settingsPath)
            .ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        string backup = Path.ChangeExtension(_settingsPath, $".damaged-{stamp}.json");
        File.Copy(_settingsPath, backup, overwrite: true);
        _diskUnread = false;
        return Path.GetFileName(backup);
    }

    public void Save() => TryApplyUpdate(_ => { }, out _);

    /// <summary>应用来自 IPC 的部分更新(仅更新提供的字段),保存并广播。</summary>
    public void ApplyUpdate(Action<AppSettings> mutate) => TryApplyUpdate(mutate, out _);

    /// <summary>先克隆与持久化，再发布新快照；失败不改变内存状态或发送成功通知。</summary>
    public bool TryApplyUpdate(Action<AppSettings> mutate, out string? error)
    {
        AppSettings next;
        lock (_sync)
        {
            string? temporaryPath = null;
            try
            {
                // Never replace settings that could not be read until a copy of them exists.
                if (_diskUnread && File.Exists(_settingsPath)) BackUpUnreadFile();
                next = JsonSerializer.Deserialize(JsonSerializer.Serialize(Current, SettingsJsonContext.Default.AppSettings),
                    SettingsJsonContext.Default.AppSettings)!;
                mutate(next);
                var directory = Path.GetDirectoryName(Path.GetFullPath(_settingsPath))!;
                Directory.CreateDirectory(directory);
                temporaryPath = Path.Combine(directory, $".settings-{Guid.NewGuid():N}.tmp");
                File.WriteAllText(temporaryPath, JsonSerializer.Serialize(next, SettingsJsonContext.Default.AppSettings));
                File.Move(temporaryPath, _settingsPath, overwrite: true);
                Volatile.Write(ref _current, next);
                error = null;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Logging.Logger.Error("Settings", $"保存配置失败: {ex.Message}");
                return false;
            }
            finally
            {
                if (temporaryPath is not null)
                    try { File.Delete(temporaryPath); } catch { }
            }
        }
        Changed?.Invoke(next);
        return true;
    }
}
