using EmuHelp.HelperBase;
using EmuHelp.Logging;
using JHelper.Common.ProcessInterop;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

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

    internal static bool VerboseLogging = false;
    internal static int ProbeOffset = -1;
    internal static string? ProbeBytes = null;
    private bool anchorLogged;

    protected static void Verbose(string message)
    {
        if (VerboseLogging)
            Log.Info(message);
    }

    private int rejectedLogged;
    private const int MAX_TEMPLATES = 3;
    private const int CHUNK_SIZE = 16;
    private bool templatesTried;
    private int[] pointerScores = Array.Empty<int>();

    private void LogRejected(MemoryPage page, IntPtr hit, string reason)
    {
        if (!VerboseLogging || rejectedLogged >= 3)
            return;

        rejectedLogged++;
        Verbose($"       rejected hit in region 0x{page.BaseAddress.ToString("X")} (0x{(long)page.RegionSize:X} bytes, {page.Type}), header at region+0x{(long)hit - HEADER_LOGO - (long)page.BaseAddress:X}: {reason}");
    }

    private const int MIN_RAM_POINTERS = 1000;
    private const int MAX_CANDIDATES = 64;
    private static readonly TimeSpan SCAN_INTERVAL = TimeSpan.FromSeconds(2);
    private DateTime lastScan = DateTime.MinValue;
    private IntPtr[] candidates = Array.Empty<IntPtr>();
    private ulong[][] snapshots = Array.Empty<ulong[]>();
    private readonly byte[] scratch = new byte[MAINRAM_SIZE];
    private readonly HashSet<uint> pointerSet = new();
    private const int PAGE_SIZE = 0x1000;
    private const int PAGE_COUNT = MAINRAM_SIZE / PAGE_SIZE;

    protected bool FindMainRAMFromHeader(ProcessMemory process)
    {
        if (DateTime.Now - lastScan < SCAN_INTERVAL)
            return false;
        lastScan = DateTime.Now;

        if (candidates.Length > 0)
            return ResolveCandidates(process);

        List<IntPtr> found = ScanForCandidates(process);

        if (VerboseLogging && !anchorLogged && ProbeBytes is not null && ProbeOffset >= 0)
        {
            anchorLogged = true;

            try
            {
                LogAnchorMatches(process);
            }
            catch (Exception e)
            {
                Verbose($"  => ProbeBytes could not be used ({e.GetType().Name}): write it as hex bytes separated by spaces, e.g. \"E5 9F 10 04\"");
            }
        }

        found = DropShiftedCopies(found);

        if (found.Count == 0)
            return false;

        if (found.Count == 1)
        {
            MainRAM = found[0];
            return true;
        }

        Verbose($"  => Found {found.Count} possible copies of main RAM, looking for the live one...");
        candidates = found.ToArray();
        templatesTried = false;
        pointerScores = Enumerable.Repeat(-1, candidates.Length).ToArray();
        snapshots = new ulong[candidates.Length][];
        TakeSnapshots(process);
        return false;
    }

    private static List<IntPtr> DropShiftedCopies(List<IntPtr> list)
    {
        return list.Where(c => !list.Any(o => (long)o > (long)c && (long)o - (long)c < MAINRAM_SIZE)).ToList();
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

                regionAccepted++;
                if (found.Count >= MAX_CANDIDATES)
                    continue;

                Verbose($"  => Candidate main RAM at 0x{ram.ToString("X")} (region of 0x{size:X} bytes, type {page.Type}, RAM at region+0x{(long)ram - (long)page.BaseAddress:X})");
                found.Add(ram);
            }

            Verbose($"     scanned region 0x{page.BaseAddress.ToString("X")} (0x{size:X} bytes, {page.Type}, {page.Protect}): {regionHits} logo hits, {regionAccepted} accepted");
        }

        Verbose($"  => Scan took {watch.ElapsedMilliseconds} ms: {regions} regions, {logoHits} logo hits, rejected: {badRange} range, {badCrc} checksum, {badCode} game code, {badAlign} alignment; {found.Count} kept");
        return found;
    }

    private void LogAnchorMatches(ProcessMemory process)
    {
        ScanPattern anchor = new(ProbeBytes!);
        byte[] logo = LOGO_SIGNATURE.Split(' ').Select(b => Convert.ToByte(b, 16)).ToArray();
        int logged = 0;

        foreach (MemoryPage page in process.MemoryPages)
        {
            long size = (long)page.RegionSize;
            if (size < MAINRAM_SIZE || size > MAX_REGION_SIZE
                || page.State != MemoryState.MEM_COMMIT
                || (page.Protect != MemoryProtection.PAGE_READWRITE
                    && page.Protect != MemoryProtection.PAGE_EXECUTE_READWRITE))
                continue;

            foreach (IntPtr hit in process.ScanAll(anchor, page.BaseAddress, (int)size))
            {
                IntPtr ram = hit - ProbeOffset;
                bool headerHere = process.ReadArray(logo.Length, ram + HEADER_OFFSET + HEADER_LOGO, out byte[] bytes)
                    && bytes.SequenceEqual(logo);

                Verbose($"  => Probe bytes found at 0x{hit.ToString("X")} (region 0x{page.BaseAddress.ToString("X")}, 0x{size:X} bytes, {page.Type}): implied RAM base 0x{ram.ToString("X")}, header copy at the end of that RAM: {(headerHere ? "yes" : "no")}");

                if (++logged >= 40)
                    return;
            }
        }

        Verbose($"  => Probe bytes: {logged} match(es) in the process");
    }

    private void ExpandFromTemplates(ProcessMemory process)
    {
        int[] templates = Enumerable.Range(0, candidates.Length)
            .Where(i => snapshots[i] is not null && pointerScores[i] >= MIN_RAM_POINTERS)
            .OrderByDescending(i => pointerScores[i])
            .Take(MAX_TEMPLATES)
            .ToArray();

        List<IntPtr> added = new();
        byte[] data = new byte[MAINRAM_SIZE];

        foreach (int t in templates)
        {
            if (!process.ReadArray(candidates[t], data.AsSpan()))
                continue;

            List<int> offsets = PickChunkOffsets(data);
            if (offsets.Count == 0)
                continue;

            byte[][] chunks = offsets.Select(o => Slice(data, o)).ToArray();
            ScanPattern pattern = new(string.Join(" ", chunks[0].Select(b => b.ToString("X2"))));

            foreach (MemoryPage page in process.MemoryPages)
            {
                long size = (long)page.RegionSize;
                if (size < MAINRAM_SIZE || size > MAX_REGION_SIZE
                    || page.State != MemoryState.MEM_COMMIT
                    || (page.Protect != MemoryProtection.PAGE_READWRITE
                        && page.Protect != MemoryProtection.PAGE_EXECUTE_READWRITE))
                    continue;

                foreach (IntPtr hit in process.ScanAll(pattern, page.BaseAddress, (int)size))
                {
                    IntPtr ram = hit - offsets[0];

                    if (((long)ram & 3) != 0
                        || (long)ram < (long)page.BaseAddress
                        || (long)ram + MAINRAM_SIZE > (long)page.BaseAddress + size
                        || candidates.Contains(ram) || added.Contains(ram))
                        continue;

                    int matches = 1;
                    for (int k = 1; k < chunks.Length; k++)
                        if (process.ReadArray(CHUNK_SIZE, ram + offsets[k], out byte[] other) && other.SequenceEqual(chunks[k]))
                            matches++;

                    if (chunks.Length > 1 && matches < 2)
                        continue;

                    added.Add(ram);
                    Verbose($"  => Copy of RAM found by content at 0x{ram.ToString("X")} (matches template 0x{candidates[t].ToString("X")}, region 0x{page.BaseAddress.ToString("X")}, type {page.Type})");

                    if (added.Count >= MAX_CANDIDATES)
                        break;
                }

                if (added.Count >= MAX_CANDIDATES)
                    break;
            }
        }

        Verbose($"  => Template search: {templates.Length} template(s), {added.Count} additional copy(ies) found");

        if (added.Count == 0)
            return;

        int old = candidates.Length;
        Array.Resize(ref candidates, old + added.Count);
        Array.Resize(ref snapshots, old + added.Count);
        Array.Resize(ref pointerScores, old + added.Count);

        for (int i = 0; i < added.Count; i++)
        {
            candidates[old + i] = added[i];
            pointerScores[old + i] = -1;
        }

        TakeSnapshots(process);
    }

    private static byte[] Slice(byte[] data, int offset)
    {
        byte[] chunk = new byte[CHUNK_SIZE];
        Array.Copy(data, offset, chunk, 0, CHUNK_SIZE);
        return chunk;
    }

    private static List<int> PickChunkOffsets(byte[] data)
    {
        int[][] bands = { new[] { 0x4000, 0x20000 }, new[] { 0x20000, 0x60000 }, new[] { 0x60000, 0x100000 } };
        List<int> offsets = new();

        foreach (int[] band in bands)
        {
            for (int o = band[0]; o < band[1]; o += 0x40)
            {
                HashSet<byte> distinct = new();
                for (int j = 0; j < CHUNK_SIZE; j++)
                    distinct.Add(data[o + j]);

                if (distinct.Count >= 12)
                {
                    offsets.Add(o);
                    break;
                }
            }
        }

        return offsets;
    }

    private bool ReadAndHash(ProcessMemory process, IntPtr address, ulong[] hashes)
    {
        if (!process.ReadArray(address, scratch.AsSpan()))
            return false;

        Span<ulong> words = MemoryMarshal.Cast<byte, ulong>(scratch.AsSpan());
        const int wordsPerPage = PAGE_SIZE / 8;

        for (int page = 0; page < PAGE_COUNT; page++)
        {
            ulong hash = 14695981039346656037UL;
            int start = page * wordsPerPage;

            for (int j = 0; j < wordsPerPage; j++)
                hash = (hash ^ words[start + j]) * 1099511628211UL;

            hashes[page] = hash;
        }

        return true;
    }

    private int CountPointers()
    {
        Span<uint> dwords = MemoryMarshal.Cast<byte, uint>(scratch.AsSpan());
        pointerSet.Clear();

        for (int i = 0; i < dwords.Length; i++)
        {
            uint value = dwords[i];
            if ((value & 0xFFC00000) == 0x02000000)
                pointerSet.Add(value);
        }

        return pointerSet.Count;
    }

    private void TakeSnapshots(ProcessMemory process)
    {
        for (int i = 0; i < candidates.Length; i++)
        {
            if (snapshots[i] is not null || pointerScores[i] >= 0)
                continue;

            ulong[] hashes = new ulong[PAGE_COUNT];
            if (!ReadAndHash(process, candidates[i], hashes))
            {
                pointerScores[i] = 0;
                continue;
            }

            snapshots[i] = hashes;
            pointerScores[i] = CountPointers();

            Verbose($"  => Candidate 0x{candidates[i].ToString("X")}: {pointerScores[i]} distinct RAM pointers"
                + (ProbeOffset >= 0 && ProbeOffset + 4 <= MAINRAM_SIZE ? $", 32-bit value at probe = {BitConverter.ToUInt32(scratch, ProbeOffset):X8}" : "")
                + (pointerScores[i] < MIN_RAM_POINTERS ? " (too few, ignored)" : ""));
        }
    }

    private bool IsEligible(int i) => snapshots[i] is not null && pointerScores[i] >= MIN_RAM_POINTERS;

    private bool ResolveCandidates(ProcessMemory process)
    {
        List<int> qualifying = new();
        ulong[] current = new ulong[PAGE_COUNT];

        for (int i = 0; i < candidates.Length; i++)
        {
            if (!IsEligible(i))
                continue;

            ulong[] old = snapshots[i];
            if (!ReadAndHash(process, candidates[i], current))
            {
                snapshots[i] = null!;
                continue;
            }

            int changedPages = 0;
            for (int page = 0; page < PAGE_COUNT; page++)
                if (current[page] != old[page])
                    changedPages++;

            Verbose($"  => Candidate 0x{candidates[i].ToString("X")}: {changedPages} of {PAGE_COUNT} pages changed, {pointerScores[i]} distinct RAM pointers");

            if (changedPages > 0 && changedPages < PAGE_COUNT / 4)
                qualifying.Add(i);
        }

        int bestIndex = -1;
        int bestScore = -1;

        foreach (int i in qualifying)
        {
            bool shifted = qualifying.Any(j => (long)candidates[j] > (long)candidates[i] && (long)candidates[j] - (long)candidates[i] < MAINRAM_SIZE);

            if (!shifted && pointerScores[i] > bestScore)
            {
                bestScore = pointerScores[i];
                bestIndex = i;
            }
        }

        if (!Enumerable.Range(0, candidates.Length).Any(IsEligible))
        {
            ResetCandidates();
            return false;
        }

        if (bestIndex < 0)
        {
            if (!templatesTried)
            {
                templatesTried = true;
                ExpandFromTemplates(process);
            }

            return false;
        }

        MainRAM = candidates[bestIndex];
        ResetCandidates();
        return true;
    }

    private void ResetCandidates()
    {
        candidates = Array.Empty<IntPtr>();
        snapshots = Array.Empty<ulong[]>();
        pointerScores = Array.Empty<int>();
        templatesTried = false;
    }

    private static bool IsGameCodeChar(byte b) => (b >= (byte)'0' && b <= (byte)'9') || (b >= (byte)'A' && b <= (byte)'Z');
}
