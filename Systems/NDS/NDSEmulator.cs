using EmuHelp.HelperBase;
using EmuHelp.Logging;
using JHelper.Common.ProcessInterop;
using System;
using System.Collections.Generic;
using System.Linq;

namespace EmuHelp.Systems.NDS;

public abstract class NDSEmulator : Emulator
{
    public IntPtr MainRAM { get; protected set; }

    internal const int MAINRAM_SIZE = 0x400000;
    internal const int HEADER_OFFSET = 0x3FFE00;

    private const int HEADER_GAMECODE = 0x0C;
    private const int HEADER_LOGO = 0xC0;
    private const int HEADER_LOGO_CRC = 0x15C;

    // First bytes of the Nintendo logo, identical on every GBA / DS cartridge.
    private const string LOGO_SIGNATURE = "24 FF AE 51 69 9A A2 21 3D 84 82 0A";

    private const long MAX_REGION_SIZE = 0x7FFFF000;

    // Troubleshooting aid, off by default.
    internal static bool VerboseLogging = false;
    internal static int ProbeOffset = -1;

    protected static void Verbose(string message)
    {
        if (VerboseLogging)
            Log.Info(message);
    }

    private int rejectedLogged;

    private void LogRejected(MemoryPage page, IntPtr hit, string reason)
    {
        if (!VerboseLogging || rejectedLogged >= 3)
            return;

        rejectedLogged++;
        Verbose($"       rejected hit in region 0x{page.BaseAddress.ToString("X")} (0x{(long)page.RegionSize:X} bytes, {page.Type}), header at region+0x{(long)hit - HEADER_LOGO - (long)page.BaseAddress:X}: {reason}");
    }

    private const int MAX_CANDIDATES = 24;
    private const int MAX_CANDIDATES_PER_REGION = 4;

    private static readonly TimeSpan SCAN_INTERVAL = TimeSpan.FromSeconds(2);
    private DateTime lastScan = DateTime.MinValue;

    private IntPtr[] candidates = Array.Empty<IntPtr>();
    private byte[][] snapshots = Array.Empty<byte[]>();

    protected bool FindMainRAMFromHeader(ProcessMemory process)
    {
        if (DateTime.Now - lastScan < SCAN_INTERVAL)
            return false;
        lastScan = DateTime.Now;

        if (candidates.Length > 0)
            return ResolveCandidates(process);

        List<IntPtr> found = ScanForCandidates(process);

        found.RemoveAll(c => found.Contains(c + 0x380));

        if (found.Count == 0)
            return false;

        if (found.Count == 1)
        {
            MainRAM = found[0];
            return true;
        }

        Verbose($"  => Found {found.Count} possible copies of main RAM, looking for the live one...");
        candidates = found.ToArray();
        snapshots = new byte[candidates.Length][];
        TakeSnapshots(process);
        return false;
    }

    private List<IntPtr> ScanForCandidates(ProcessMemory process)
    {
        List<IntPtr> found = new();
        ScanPattern pattern = new(LOGO_SIGNATURE);

        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        int regions = 0, logoHits = 0, badRange = 0, badCrc = 0, badCode = 0, badAlign = 0;

        foreach (MemoryPage page in process.MemoryPages)
        {
            long size = (long)page.RegionSize;
            if (size < MAINRAM_SIZE)
                continue;

            if (size > MAX_REGION_SIZE
                || page.State != MemoryState.MEM_COMMIT
                || (page.Protect != MemoryProtection.PAGE_READWRITE
                    && page.Protect != MemoryProtection.PAGE_EXECUTE_READWRITE))
            {
                Verbose($"     skipped region 0x{page.BaseAddress.ToString("X")} (0x{size:X} bytes, {page.Type}, {page.State}, {page.Protect})");
                continue;
            }

            regions++;
            rejectedLogged = 0;
            int regionHits = 0, regionAccepted = 0;

            foreach (IntPtr hit in process.ScanAll(pattern, page.BaseAddress, (int)size))
            {
                logoHits++;
                regionHits++;
                IntPtr header = hit - HEADER_LOGO;
                IntPtr ram = header - HEADER_OFFSET;

                if ((long)ram < (long)page.BaseAddress
                    || (long)ram + MAINRAM_SIZE > (long)page.BaseAddress + size)
                {
                    badRange++;
                    LogRejected(page, hit, "RAM would not fit in the region");
                    continue;
                }

                if (!process.Read(hit + (HEADER_LOGO_CRC - HEADER_LOGO), out ushort crc) || crc != 0xCF56)
                {
                    badCrc++;
                    LogRejected(page, hit, $"logo checksum is {(process.Read(hit + (HEADER_LOGO_CRC - HEADER_LOGO), out ushort c) ? c.ToString("X4") : "unreadable")}");
                    continue;
                }

                if (!process.ReadArray(4, header + HEADER_GAMECODE, out byte[] code) || !code.All(IsGameCodeChar))
                {
                    badCode++;
                    LogRejected(page, hit, "invalid game code");
                    continue;
                }

                if (((long)ram & 3) != 0)
                {
                    badAlign++;
                    LogRejected(page, hit, "RAM base would be misaligned");
                    continue;
                }

                if (found.Contains(ram))
                    continue;

                if (++regionAccepted > MAX_CANDIDATES_PER_REGION || found.Count >= MAX_CANDIDATES)
                    continue;

                Verbose($"  => Candidate main RAM at 0x{ram.ToString("X")} (region of 0x{size:X} bytes, type {page.Type}, RAM at region+0x{(long)ram - (long)page.BaseAddress:X})");
                found.Add(ram);
            }

            Verbose($"     scanned region 0x{page.BaseAddress.ToString("X")} (0x{size:X} bytes, {page.Type}, {page.Protect}): {regionHits} logo hits, {regionAccepted} accepted");
        }

        Verbose($"  => Scan took {watch.ElapsedMilliseconds} ms: {regions} regions, {logoHits} logo hits, rejected: {badRange} range, {badCrc} checksum, {badCode} game code, {badAlign} alignment; {found.Count} kept");
        return found;
    }

    private void TakeSnapshots(ProcessMemory process)
    {
        for (int i = 0; i < candidates.Length; i++)
        {
            byte[] buffer = snapshots[i] ?? new byte[MAINRAM_SIZE];
            snapshots[i] = process.ReadArray(candidates[i], buffer.AsSpan()) ? buffer : null!;
        }
    }

    private bool ResolveCandidates(ProcessMemory process)
    {
        int bestIndex = -1;
        int bestScore = -1;
        byte[] current = new byte[MAINRAM_SIZE];
        HashSet<uint> pointers = new();

        for (int i = 0; i < candidates.Length; i++)
        {
            byte[]? old = snapshots[i];
            if (old is null || !process.ReadArray(candidates[i], current.AsSpan()))
            {
                snapshots[i] = null!;
                continue;
            }

            long changes = 0;
            for (int j = 0; j < MAINRAM_SIZE; j++)
                if (current[j] != old[j])
                    changes++;

            pointers.Clear();
            for (int j = 0; j < MAINRAM_SIZE; j += 4)
            {
                uint value = BitConverter.ToUInt32(current, j);
                if ((value & 0xFFC00000) == 0x02000000)
                    pointers.Add(value);
            }


            Verbose($"  => Candidate 0x{candidates[i].ToString("X")}: {changes} bytes changed, {pointers.Count} distinct RAM pointers"
                + (ProbeOffset >= 0 && ProbeOffset < MAINRAM_SIZE ? $", byte at probe = {current[ProbeOffset]:X2}" : ""));

            if (changes > 0 && changes < MAINRAM_SIZE / 4 && pointers.Count > bestScore)
            {
                bestScore = pointers.Count;
                bestIndex = i;
            }
        }

        if (snapshots.All(s => s is null))
        {
            ResetCandidates();
            return false;
        }

        if (bestIndex < 0)
        {
            return false;
        }

        MainRAM = candidates[bestIndex];
        ResetCandidates();
        return true;
    }

    private void ResetCandidates()
    {
        candidates = Array.Empty<IntPtr>();
        snapshots = Array.Empty<byte[]>();
    }

    private static bool IsGameCodeChar(byte b) => (b >= (byte)'0' && b <= (byte)'9') || (b >= (byte)'A' && b <= (byte)'Z');
}
