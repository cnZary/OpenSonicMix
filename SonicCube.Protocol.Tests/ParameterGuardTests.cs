using SonicCube.Protocol.Commands;
using SonicCube.Protocol.Models;

namespace SonicCube.Protocol.Tests;

[TestClass]
public sealed class ParameterGuardTests
{
    [TestMethod]
    [DataRow(CommandAddress.Inverse, 2)]
    [DataRow(CommandAddress.HpfSwitch, 2)]
    [DataRow(CommandAddress.LowCut, 2)]
    [DataRow(CommandAddress.SoloSwitch, 2)]
    [DataRow(CommandAddress.Loopback, 2)]
    [DataRow(CommandAddress.MuteSwitch, 4)]
    [DataRow(CommandAddress.FxModuleEnable, 5)]
    [DataRow(CommandAddress.DspRecSwitch, 1)]
    [DataRow(CommandAddress.Mono, 1)]
    [DataRow(CommandAddress.Phantom48V, 1)]
    [DataRow(CommandAddress.Efx, 1)]
    [DataRow(CommandAddress.Monitor, 1)]
    [DataRow(CommandAddress.OnAir, 1)]
    [DataRow(CommandAddress.MasterMute, 1)]
    public void Switches_AcceptOnlyKnownLocationsAndBinaryValues(uint address, int locations)
    {
        for (int i = 0; i < locations; i++)
        {
            uint full = CommandAddress.WithLocation(address, i);
            Assert.IsTrue(ParameterGuard.IsAllowed(full, 0));
            Assert.IsTrue(ParameterGuard.IsAllowed(full, 1));
            Assert.IsFalse(ParameterGuard.IsAllowed(full, 2));
            Assert.IsFalse(ParameterGuard.IsAllowed(full, -1));
            Assert.IsFalse(ParameterGuard.IsAllowed(full, 1f), "A switch must not accept a float payload.");
        }
        Assert.IsFalse(ParameterGuard.IsAllowed(CommandAddress.WithLocation(address, locations), 1));
        Assert.IsFalse(ParameterGuard.IsAllowed(CommandAddress.WithLocation(address, 255), 1));
    }

    [TestMethod]
    [DataRow(CommandAddress.SysCommandJump)]
    [DataRow(CommandAddress.FirmwareState)]
    [DataRow(CommandAddress.SoftwareState)]
    [DataRow(CommandAddress.Preset)]
    [DataRow(CommandAddress.Global)]
    [DataRow(CommandAddress.FxSlot)]
    [DataRow(CommandAddress.FxParameter)]
    [DataRow(CommandAddress.PickOut)]
    [DataRow(0xFFFFFFFFu)]
    public void SystemAndUnknownAddresses_AreRejected(uint address)
    {
        for (int location = 0; location < 256; location++)
        {
            uint full = CommandAddress.WithLocation(CommandAddress.TypeOf(address), location);
            Assert.IsFalse(ParameterGuard.IsAllowed(full, 0));
            Assert.IsFalse(ParameterGuard.IsAllowed(full, 1));
            Assert.IsFalse(ParameterGuard.IsAllowed(full, 0f));
        }
    }

    [TestMethod]
    public void FullReset_IsAllowedOnlyInTheFormThePanelSends()
    {
        Assert.IsTrue(ParameterGuard.IsAllowed(CommandAddress.CommandReset, 0));
        Assert.IsFalse(ParameterGuard.IsAllowed(CommandAddress.CommandReset, 1));
        Assert.IsFalse(ParameterGuard.IsAllowed(CommandAddress.WithLocation(CommandAddress.CommandReset, 1), 0));
    }

    [TestMethod]
    [DataRow(CommandAddress.VolumePot, 4, -51f, 10f)]
    [DataRow(CommandAddress.Phase, 2, -50f, 50f)]
    [DataRow(CommandAddress.Send, 2, 0f, 1f)]
    public void Floats_AreLimitedToTheControlRange(uint address, int locations, float min, float max)
    {
        for (int i = 0; i < locations; i++)
        {
            uint full = CommandAddress.WithLocation(address, i);
            foreach (float v in new[] { min, (min + max) / 2, max }) Assert.IsTrue(ParameterGuard.IsAllowed(full, v));
            foreach (float v in new[] { MathF.BitDecrement(min), MathF.BitIncrement(max), float.NaN,
                         float.PositiveInfinity, float.NegativeInfinity })
                Assert.IsFalse(ParameterGuard.IsAllowed(full, v));
            Assert.IsFalse(ParameterGuard.IsAllowed(full, 0), "A float parameter must not accept an int payload.");
        }
        Assert.IsFalse(ParameterGuard.IsAllowed(CommandAddress.WithLocation(address, locations), max));
    }

    [TestMethod]
    public void EveryCatalogAlgorithmAndParameterRange_IsAllowed()
    {
        foreach (var module in FxCatalog.Modules)
            foreach (var algorithm in module.Algorithms)
            {
                uint address = CommandAddress.WithLocation(CommandAddress.FxAlgorithm, module.ModuleId);
                Assert.IsTrue(ParameterGuard.IsAllowed(address, algorithm.FxId));
                foreach (var p in algorithm.Params)
                    foreach (float v in new[] { p.Min, p.Default, p.Max })
                        Assert.IsTrue(ParameterGuard.IsFxParameterAllowed(module.ModuleId, p.AlgId, v), $"{algorithm.DisplayName} {p.Name}={v}");
            }
    }

    [TestMethod]
    public void UnknownEffects_AreRejected()
    {
        Assert.IsFalse(ParameterGuard.IsAllowed(CommandAddress.FxAlgorithm, 0x7FFFFFFF));
        // Valid algorithm, wrong module.
        Assert.IsFalse(ParameterGuard.IsAllowed(CommandAddress.WithLocation(CommandAddress.FxAlgorithm, FxCatalog.ModuleComp), 0x0C000000));
        Assert.IsFalse(ParameterGuard.IsFxParameterAllowed(-1, 0, 0));
        Assert.IsFalse(ParameterGuard.IsFxParameterAllowed(5, 0, 0));
        Assert.IsFalse(ParameterGuard.IsFxParameterAllowed(FxCatalog.ModuleComp, 4, 0));
        Assert.IsFalse(ParameterGuard.IsFxParameterAllowed(FxCatalog.ModuleComp, -1, 0));
        Assert.IsFalse(ParameterGuard.IsFxParameterAllowed(FxCatalog.ModuleComp, 0, 101));
        Assert.IsFalse(ParameterGuard.IsFxParameterAllowed(FxCatalog.ModuleComp, 0, float.NaN));
    }
}
