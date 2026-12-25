using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;
using SonicCube.Tray.Startup;

namespace SonicCube.Protocol.Tests;

/// <summary>Uses registry keys of its own, which Windows forgets on restart, and never the real autostart entries.</summary>
[SupportedOSPlatform("windows")]
internal sealed class TestAutostart : IDisposable
{
    private const string ValueName = "SonicCube.Tray";
    private readonly string _path = @"Software\SonicCube-test-" + Guid.NewGuid().ToString("N");
    private readonly RegistryKey _root, _run, _approved;
    private readonly RegistryAccessRule _readOnly = new(WindowsIdentity.GetCurrent().User!, RegistryRights.SetValue, AccessControlType.Deny);

    public TestAutostart()
    {
        _root = Registry.CurrentUser.CreateSubKey(_path, writable: true, RegistryOptions.Volatile);
        _run = _root.CreateSubKey("Run", writable: true, RegistryOptions.Volatile);
        _approved = _root.CreateSubKey("Approved", writable: true, RegistryOptions.Volatile);
        Manager = new StartupManager(_path + @"\Run", _path + @"\Approved");
    }

    public StartupManager Manager { get; }

    /// <summary>What a computer looks like where these keys were never created.</summary>
    public StartupManager WithoutKeys => new(_path + @"\missing", _path + @"\missing");

    public static string ExpectedEntry => $"\"{Environment.ProcessPath}\"";

    public object? Entry
    {
        get => _run.GetValue(ValueName);
        set => _run.SetValue(ValueName, value!);
    }

    /// <summary>What Task Manager noted, as text; null if it has not noted anything.</summary>
    public string? Note
    {
        get => _approved.GetValue(ValueName) is byte[] bytes ? Convert.ToHexString(bytes) : null;
        set => _approved.SetValue(ValueName, Convert.FromHexString(value!), RegistryValueKind.Binary);
    }

    /// <summary>What Task Manager writes when an entry is turned off: also when that was.</summary>
    public const string Blocked = "0300000025F55DC54CABDB01";
    public void Block() => Note = Blocked;
    public void Allow() => Note = "020000000000000000000000";

    public bool WindowsStartsTheProgram => Equals(Entry, ExpectedEntry) && Note is null or "020000000000000000000000";

    public void RefuseEntryChanges() => AddRule(_run);
    public void RefuseNoteChanges() => AddRule(_approved);

    private void AddRule(RegistryKey key)
    {
        var security = key.GetAccessControl();
        security.AddAccessRule(_readOnly);
        key.SetAccessControl(security);
    }

    public void AllowChanges()
    {
        foreach (var key in new[] { _run, _approved })
        {
            var security = key.GetAccessControl();
            security.RemoveAccessRule(_readOnly);
            key.SetAccessControl(security);
        }
    }

    public void Dispose()
    {
        AllowChanges();
        _run.Dispose();
        _approved.Dispose();
        _root.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(_path, throwOnMissingSubKey: false);
    }
}
