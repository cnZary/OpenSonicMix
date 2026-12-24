using SonicCube.Protocol.Models;

namespace SonicCube.Protocol.Commands;

/// <summary>
/// Allowlist for parameter writes requested over IPC. Anything not listed is rejected, so a local
/// client cannot reach system commands such as the firmware-upgrade jump or send out-of-range values.
/// </summary>
public static class ParameterGuard
{
    public static bool IsAllowed(uint fullAddress, int value)
    {
        int location = CommandAddress.LocationOf(fullAddress);
        return CommandAddress.TypeOf(fullAddress) switch
        {
            CommandAddress.Inverse or CommandAddress.HpfSwitch or CommandAddress.LowCut
                or CommandAddress.SoloSwitch or CommandAddress.Loopback => location < 2 && IsSwitch(value),
            CommandAddress.MuteSwitch => location < 4 && IsSwitch(value),
            CommandAddress.FxModuleEnable => FxCatalog.GetModule(location) is not null && IsSwitch(value),
            CommandAddress.FxAlgorithm => FxCatalog.FindAlgorithm(location, value) is not null,
            CommandAddress.DspRecSwitch or CommandAddress.Mono or CommandAddress.Phantom48V
                or CommandAddress.Efx or CommandAddress.Monitor or CommandAddress.OnAir
                or CommandAddress.MasterMute => location == 0 && IsSwitch(value),
            CommandAddress.CommandReset => location == 0 && value == 0,
            _ => false,
        };
    }

    public static bool IsAllowed(uint fullAddress, float value)
    {
        int location = CommandAddress.LocationOf(fullAddress);
        return CommandAddress.TypeOf(fullAddress) switch
        {
            CommandAddress.VolumePot => location < 4 && InRange(value, -51f, 10f),
            CommandAddress.Phase => location < 2 && InRange(value, -50f, 50f),
            CommandAddress.Send => location < 2 && InRange(value, 0f, 1f),
            _ => false,
        };
    }

    /// <summary>
    /// Accepts a value that is valid for any algorithm of the module. The active algorithm is not
    /// checked because an algorithm change may still be queued ahead of this write.
    /// </summary>
    public static bool IsFxParameterAllowed(int module, int paramIndex, float value)
    {
        if (FxCatalog.GetModule(module) is not { } definition) return false;
        foreach (var algorithm in definition.Algorithms)
            foreach (var parameter in algorithm.Params)
                if (parameter.AlgId == paramIndex && InRange(value, parameter.Min, parameter.Max)) return true;
        return false;
    }

    private static bool IsSwitch(int value) => value is 0 or 1;

    // NaN fails both comparisons and is rejected with the other out-of-range values.
    private static bool InRange(float value, float min, float max) => value >= min && value <= max;
}
