using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;
using SonicCube.Tray.Startup;

namespace SonicCube.Protocol.Tests;

/// <summary>Uses a registry key of its own, which Windows forgets on restart, and never the real autostart entries.</summary>
[TestClass]
[SupportedOSPlatform("windows")]
public sealed class StartupManagerTests
{
    private const string ValueName = "SonicCube.Tray";
    private readonly string _path = @"Software\SonicCube-test-" + Guid.NewGuid().ToString("N");
    private RegistryKey _key = null!;

    [TestInitialize]
    public void Initialize() => _key = Registry.CurrentUser.CreateSubKey(_path, writable: true, RegistryOptions.Volatile);

    [TestCleanup]
    public void Cleanup()
    {
        _key.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(_path, throwOnMissingSubKey: false);
    }

    [TestMethod]
    public void Entry_IsAddedCorrectedAndRemoved()
    {
        string expected = $"\"{Environment.ProcessPath}\"";
        Assert.IsTrue(StartupManager.Apply(true, _path));
        Assert.AreEqual(expected, _key.GetValue(ValueName));
        _key.SetValue(ValueName, @"""C:\old folder\SonicCube.Tray.exe""");
        Assert.IsTrue(StartupManager.Apply(true, _path), "The program was moved.");
        Assert.AreEqual(expected, _key.GetValue(ValueName));
        Assert.IsTrue(StartupManager.Apply(false, _path));
        Assert.IsNull(_key.GetValue(ValueName));
        Assert.IsTrue(StartupManager.Apply(false, _path), "Already removed.");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void RefusedChange_IsReported(bool enable)
    {
        Assert.IsTrue(StartupManager.Apply(!enable, _path));
        object? before = _key.GetValue(ValueName);
        var rule = new RegistryAccessRule(WindowsIdentity.GetCurrent().User!, RegistryRights.SetValue, AccessControlType.Deny);
        var security = _key.GetAccessControl();
        security.AddAccessRule(rule);
        _key.SetAccessControl(security);
        try
        {
            Assert.IsFalse(StartupManager.Apply(enable, _path));
            Assert.AreEqual(before, _key.GetValue(ValueName));
            Assert.IsTrue(StartupManager.Apply(!enable, _path), "Nothing needs to change, so nothing can be refused.");
        }
        finally
        {
            security.RemoveAccessRule(rule);
            _key.SetAccessControl(security);
        }
    }

    [TestMethod]
    public void MissingKey_OnlyMattersForAdding()
    {
        Assert.IsFalse(StartupManager.Apply(true, _path + @"\missing"));
        Assert.IsTrue(StartupManager.Apply(false, _path + @"\missing"));
    }
}
