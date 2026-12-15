using EmuHelp.HelperBase;
using EmuHelp.Logging;
using EmuHelp.Systems.NDS;
using EmuHelp.Systems.NDS.Emulators;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

public class NintendoDS : NDS { }

public class Nintendods : NDS { }

public class NintendoDs : NDS { }

public class NDS : HelperBase
{
    private const uint MAINRAM_START = 0x02000000;
    private const uint MAINRAM_END = 0x03000000;
    private const uint MAINRAM_MASK = 0x003FFFFF;

    private readonly HashSet<ulong> warnedAddresses = new();

    private NDSEmulator? emulator
    {
        get => (NDSEmulator?)emulatorClass;
        set => emulatorClass = value;
    }

    public NDS()
#if LIVESPLIT
        : this(true) { }

    public NDS(bool generateCode)
        : base(generateCode)
#else
        : base()
#endif
    {
        Log.Info("  => NDS Helper started");
    }

    private static readonly string[] fixedProcessNames =
    {
        "melonDS.exe",
        "NO$GBA.EXE",
        "EmuHawk.exe",
    };

    internal override string[] ProcessNames
    {
        get
        {
            List<string> names = new(fixedProcessNames);

            foreach (Process p in Process.GetProcesses())
            {
                try
                {
                    if (p.ProcessName.StartsWith("desmume", StringComparison.OrdinalIgnoreCase))
                        names.Add(p.ProcessName + ".exe");
                }
                catch { }
                finally { p.Dispose(); }
            }

            return names.ToArray();
        }
    }

    private bool TryMapAddress(ulong address, out IntPtr realAddress)
    {
        realAddress = default;

        if (emulator is null || emulator.MainRAM == IntPtr.Zero)
            return false;

        if (address >= MAINRAM_START && address < MAINRAM_END)
        {
            realAddress = (IntPtr)((ulong)emulator.MainRAM + (address & MAINRAM_MASK));
            return true;
        }

        return false;
    }

    public override bool TryGetRealAddress(ulong address, out IntPtr realAddress)
    {
        if (TryMapAddress(address, out realAddress))
            return true;

        if (emulator is not null && emulator.MainRAM != IntPtr.Zero && warnedAddresses.Add(address))
        {
            string hint = address < MAINRAM_MASK + 1
                ? $" If 0x{address:X} is an offset from a RAM viewer, the address to use is 0x{MAINRAM_START + address:X8}."
                : "";
            Log.Info($"  => Address 0x{address:X} is outside main RAM (0x{MAINRAM_START:X8} - 0x{MAINRAM_END - 1:X8}), so it will read as 0.{hint}");
        }

        return false;
    }

    protected override bool ResolvePath(out IntPtr finalAddress, ulong baseAddress, params int[] offsets)
    {
        finalAddress = default;

        if (emulatorProcess is null || !TryGetRealAddress(baseAddress, out finalAddress))
            return false;

        ulong current = baseAddress;

        foreach (int offset in offsets)
        {
            if (!emulatorProcess.Read(finalAddress, out uint pointer))
                return false;

            ulong next = (ulong)((long)pointer + offset);

            if (!TryMapAddress(next, out finalAddress))
            {
                if (warnedAddresses.Add(next ^ ((ulong)pointer << 32) ^ current))
                    Log.Info($"  => Pointer path broken: the pointer at 0x{current:X8} holds 0x{pointer:X8}, and 0x{pointer:X8} + 0x{offset:X} is outside main RAM" + (pointer == 0 ? " (the pointer is null)" : ""));
                return false;
            }

            current = next;
        }

        return true;
    }

    internal override Emulator? AttachEmuClass()
    {
        if (emulatorProcess is null)
            return null;

        string name = emulatorProcess.ProcessName;

        if (name.StartsWith("desmume", StringComparison.OrdinalIgnoreCase))
            return new DeSmuME();

        return name.ToLowerInvariant() switch
        {
            "melonds.exe" => new MelonDS(),
            "no$gba.exe" => new NoCashGBA(),
            "emuhawk.exe" => new EmuHawk(),
            _ => null,
        };
    }
}
