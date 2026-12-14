using EmuHelp.Logging;
using JHelper.Common.ProcessInterop;
using System;

namespace EmuHelp.Systems.NDS.Emulators;

internal class NoCashGBA : NDSEmulator
{
    internal NoCashGBA()
        : base()
    {
        Log.Info("  => Attached to emulator: NO$GBA");
    }

    public override bool FindRAM(ProcessMemory process)
    {
        if (!FindMainRAMFromHeader(process))
            return false;

        Log.Info($"  => Main RAM address found at 0x{MainRAM.ToString("X")}");
        return true;
    }

    public override bool KeepAlive(ProcessMemory process)
    {
        return process.Read<byte>(MainRAM, out _);
    }
}
