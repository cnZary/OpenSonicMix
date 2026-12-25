using SonicCube.Tray;
using SonicCube.Tray.Localization;

namespace SonicCube.Protocol.Tests;

[TestClass]
public sealed class PanelLauncherTests
{
    [TestMethod]
    [DataRow(false, TrayStrings.Key.ErrPanelMissing)]
    [DataRow(true, TrayStrings.Key.ErrPanelStart)]
    public void PanelThatCannotBeStarted_IsExplained(bool exists, TrayStrings.Key expected)
    {
        string folder = Directory.CreateTempSubdirectory("soniccube-test-").FullName;
        try
        {
            // Nobody can run a file while another program has locked it, so nothing starts here.
            using var locked = exists ? new FileStream(Path.Combine(folder, "SonicCube.Panel.exe"), FileMode.CreateNew, FileAccess.Write, FileShare.None) : null;
            Assert.AreEqual(expected, PanelLauncher.Start(folder));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
