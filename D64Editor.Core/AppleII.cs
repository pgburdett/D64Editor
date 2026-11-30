namespace D64Editor.Core;

/// <summary>
///     Read-only Apple II 5.25" 16-sector (DOS 3.3 / ProDOS / Apple CP/M) capture scanner for
///     raw GCR tracks made by a Commodore drive. The 1571 mechanism is close enough to record
///     Apple 6-and-2 bits, but its byte clock is not Apple's self-clocking byte clock, so the
///     scan tries all eight bit rotations of every raw track. GCR tables and sector de-nibbling
///     follow MAME's ap2_dsk.cpp and flopimg.cpp.
/// </summary>
public static class AppleII
{
    public const int SectorSize = 256;
    public const int SectorsPerTrack = 16;
    public const int AddressPrologue16 = 0x96;
    public const int AddressPrologue13 = 0xB5;
    public const int DataPrologue = 0xAD;

    private static readonly byte[] Gcr6Forward =
    {
        0x96, 0x97, 0x9A, 0x9B, 0x9D, 0x9E, 0x9F, 0xA6,
        0xA7, 0xAB, 0xAC, 0xAD, 0xAE, 0xAF, 0xB2, 0xB3,
        0xB4, 0xB5, 0xB6, 0xB7, 0xB9, 0xBA, 0xBB, 0xBC,
        0xBD, 0xBE, 0xBF, 0xCB, 0xCD, 0xCE, 0xCF, 0xD3,
        0xD6, 0xD7, 0xD9, 0xDA, 0xDB, 0xDC, 0xDD, 0xDE,
        0xDF, 0xE5, 0xE6, 0xE7, 0xE9, 0xEA, 0xEB, 0xEC,
        0xED, 0xEE, 0xEF, 0xF2, 0xF3, 0xF4, 0xF5, 0xF6,
        0xF7, 0xF9, 0xFA, 0xFB, 0xFC, 0xFD, 0xFE, 0xFF
    };

    private static readonly byte[] Gcr6Backward = BuildBackward();
    private static readonly bool[] Gcr6Valid = BuildValid();

    // MAME's bit_swap table for the low two bits of the 6-and-2 encoding.
    private static readonly int[] BitSwap = { 0, 2, 1, 3 };

    private static readonly int[] DosSkew =
    {
        0x00, 0x07, 0x0E, 0x06, 0x0D, 0x05, 0x0C, 0x04,
        0x0B, 0x03, 0x0A, 0x02, 0x09, 0x01, 0x08, 0x0F
    };

    private static readonly int[] ProdosSkew =
    {
        0x00, 0x08, 0x01, 0x09, 0x02, 0x0A, 0x03, 0x0B,
        0x04, 0x0C, 0x05, 0x0D, 0x06, 0x0E, 0x07, 0x0F
    };

    private static byte[] BuildBackward()
    {
        var table = new byte[256];
        for (var i = 0; i < Gcr6Forward.Length; i++) table[Gcr6Forward[i]] = (byte)i;
        return table;
    }

    private static bool[] BuildValid()
    {
        var table = new bool[256];
        foreach (var b in Gcr6Forward) table[b] = true;
        return table;
    }

    public sealed record AddressField(int Offset, int Volume, int Track, int Sector,
        bool ChecksumOk, bool PostambleOk, bool Sane, bool SixteenSector, string Context);

    public sealed record DecodedSector(int Track, int Sector, byte[] Data,
        bool ChecksumOk, bool PostambleOk, int Shift);

    public sealed record TrackScan(
        int Track,
        int Shift,
        int Address16Count,
        int Address13Count,
        int DataPrologueCount,
        int EpilogueCount,
        int GoodAddressCount,
        int SaneAddressCount,
        IReadOnlyList<AddressField> Addresses,
        IReadOnlyList<DecodedSector> Sectors,
        string Detail,
        int Score = 0)
    {
        public int GoodSectorCount => Sectors.Count(s => s.ChecksumOk);
        public int MappedSectorCount => Sectors.Count(s => s.ChecksumOk && s.Track >= 1 && s.Track <= 35 && s.Sector >= 0 && s.Sector < SectorsPerTrack);
    }

    private static byte At(byte[] bytes, int index)
    {
        if (bytes.Length == 0) return 0;
        index %= bytes.Length;
        if (index < 0) index += bytes.Length;
        return bytes[index];
    }

    private static byte[] Slice(byte[] bytes, int start, int count)
    {
        var result = new byte[count];
        for (var i = 0; i < count; i++) result[i] = At(bytes, start + i);
        return result;
    }

    private static byte[] Rotate(byte[] raw, int shift)
    {
        var result = new byte[raw.Length];
        for (var i = 0; i < raw.Length; i++)
            result[i] = shift == 0
                ? raw[i]
                : (byte)((raw[i] << shift) | (raw[(i + 1) % raw.Length] >> (8 - shift)));
        return result;
    }

    private static byte DecodeGcr4(byte e0, byte e1) =>
        (byte)(((e0 << 1) & 0xAA) | (e1 & 0x55));

    private static bool PostambleOk(byte[] post) => post.Length >= 2 && post[0] == 0xDE && post[1] == 0xAA;

    private static AddressField DecodeAddress(byte[] bytes, int offset, bool sixteen)
    {
        var field = Slice(bytes, offset + 3, 11);
        var vol = DecodeGcr4(field[0], field[1]);
        var track = DecodeGcr4(field[2], field[3]);
        var sector = DecodeGcr4(field[4], field[5]);
        var checksum = DecodeGcr4(field[6], field[7]);
        var checksumOk = (vol ^ track ^ sector ^ checksum) == 0;
        return new AddressField(offset, vol, track, sector, checksumOk,
            PostambleOk(field.AsSpan(8, 3).ToArray()),
            checksumOk && track >= 1 && track <= 35 && sector < SectorsPerTrack,
            sixteen, Convert.ToHexString(field));
    }

    private static DecodedSector? DecodeData(byte[] bytes, int prologueOffset, int track, int sector, int shift)
    {
        var encoded = Slice(bytes, prologueOffset + 3, 343);
        var postamble = Slice(bytes, prologueOffset + 346, 3);
        var low = new byte[0x56];
        var high = new byte[256];
        byte expected = 0;
        var valid = true;
        for (var i = 0; i < low.Length; i++)
        {
            if (!Gcr6Valid[encoded[i]]) valid = false;
            var code = Gcr6Backward[encoded[i]];
            expected ^= code;
            low[i] = code;
        }
        for (var i = 0; i < high.Length; i++)
        {
            if (!Gcr6Valid[encoded[0x56 + i]]) valid = false;
            var code = Gcr6Backward[encoded[0x56 + i]];
            expected ^= code;
            high[i] = code;
        }
        if (!Gcr6Valid[encoded[342]]) valid = false;
        var actual = Gcr6Backward[encoded[342]];

        var data = new byte[SectorSize];
        for (var i = 0; i < 0x56; i++)
            data[i] = (byte)((high[i] << 2) | BitSwap[low[i] & 0x03]);
        for (var i = 0; i < 0x56; i++)
            data[i + 0x56] = (byte)((high[i + 0x56] << 2) | BitSwap[(low[i] >> 2) & 0x03]);
        for (var i = 0; i < 0x54; i++)
            data[i + 0xAC] = (byte)((high[i + 0xAC] << 2) | BitSwap[(low[i] >> 4) & 0x03]);

        return new DecodedSector(track, sector, data, valid && expected == actual,
            PostambleOk(postamble), shift);
    }

    /// <summary>Scan one raw track at every byte alignment (bit rotation).</summary>
    public static IReadOnlyList<TrackScan> ScanTrackAll(int track, byte[] raw)
    {
        var candidates = new List<TrackScan>();
        for (var shift = 0; shift < 8; shift++)
        {
            var bytes = Rotate(raw, shift);
            var addresses = new List<AddressField>();
            var dataPrologues = new List<int>();
            var epilogues = 0;
            for (var i = 0; i < bytes.Length; i++)
            {
                if (At(bytes, i) == 0xD5 && At(bytes, i + 1) == 0xAA)
                {
                    var kind = At(bytes, i + 2);
                    if (kind == DataPrologue) dataPrologues.Add(i);
                    else if (kind == AddressPrologue16 || kind == AddressPrologue13)
                        addresses.Add(DecodeAddress(bytes, i, kind == AddressPrologue16));
                }
                if (At(bytes, i) == 0xDE && At(bytes, i + 1) == 0xAA && At(bytes, i + 2) == 0xEB) epilogues++;
            }

            var sectors = new List<DecodedSector>();
            foreach (var dataOffset in dataPrologues)
            {
                var address = addresses.Where(a => a.Offset < dataOffset)
                    .OrderByDescending(a => a.Offset).FirstOrDefault();
                if (address is null) continue;
                var decoded = DecodeData(bytes, dataOffset,
                    address.Sane ? address.Track : -1,
                    address.Sane ? address.Sector : -1, shift);
                if (decoded is not null) sectors.Add(decoded);
            }

            var address16 = addresses.Count(a => a.SixteenSector);
            var address13 = addresses.Count(a => !a.SixteenSector);
            var goodAddresses = addresses.Count(a => a.SixteenSector && a.ChecksumOk);
            var saneAddresses = addresses.Count(a => a.SixteenSector && a.Sane);
            var goodSectors = sectors.Count(s => s.ChecksumOk);
            var mappedSectors = sectors.Count(s => s.ChecksumOk && s.Track >= 1 && s.Track <= 35 &&
                                                   s.Sector >= 0 && s.Sector < SectorsPerTrack);
            var score = mappedSectors * 1000 + goodSectors * 100 + saneAddresses * 10 +
                        goodAddresses * 5 + dataPrologues.Count + epilogues;
            var detail = $"shift={shift}: {address16} 16-sector address fields " +
                         $"({goodAddresses} checksum-good, {saneAddresses} sane), " +
                         $"{address13} 13-sector address fields, {dataPrologues.Count} data prologues, " +
                         $"{epilogues} epilogues, {goodSectors} checksum-good data sectors " +
                         $"({mappedSectors} mapped)";
            candidates.Add(new TrackScan(track, shift, address16, address13,
                dataPrologues.Count, epilogues, goodAddresses, saneAddresses,
                addresses, sectors, detail, score));
        }
        return candidates;
    }

    /// <summary>Scan one raw track and return the best-scoring byte alignment.</summary>
    public static TrackScan ScanTrack(int track, byte[] raw) =>
        ScanTrackAll(track, raw).OrderByDescending(s => s.Score).FirstOrDefault()
        ?? new TrackScan(track, 0, 0, 0, 0, 0, 0, 0,
            Array.Empty<AddressField>(), Array.Empty<DecodedSector>(), "no fields found");

    /// <summary>Build a 35-track physical-sector image from decoded sectors.</summary>
    public static byte[] BuildPhysicalImage(IEnumerable<TrackScan> scans)
    {
        var image = new byte[35 * SectorsPerTrack * SectorSize];
        var best = new Dictionary<(int Track, int Sector), DecodedSector>();
        foreach (var scan in scans)
        {
            if (scan.Track is < 1 or > 35) continue;
            foreach (var sector in scan.Sectors.Where(s => s.ChecksumOk && s.Track == scan.Track && s.Sector < SectorsPerTrack))
            {
                var key = (scan.Track, sector.Sector);
                if (!best.TryGetValue(key, out var prior) || (sector.PostambleOk && !prior.PostambleOk))
                    best[key] = sector;
            }
        }
        foreach (var ((track, sector), decoded) in best)
        {
            var offset = ((track - 1) * SectorsPerTrack + sector) * SectorSize;
            Array.Copy(decoded.Data, 0, image, offset, SectorSize);
        }
        return image;
    }

    /// <summary>Reorder a physical-sector image into DOS 3.3 or ProDOS logical order.</summary>
    public static byte[] Reorder(byte[] physical, bool prodos)
    {
        var result = new byte[physical.Length];
        var skew = prodos ? ProdosSkew : DosSkew;
        var perTrack = SectorsPerTrack * SectorSize;
        for (var t = 0; t < physical.Length / perTrack; t++)
        {
            for (var physicalSector = 0; physicalSector < SectorsPerTrack; physicalSector++)
            {
                var logical = skew[physicalSector];
                Array.Copy(physical, t * perTrack + physicalSector * SectorSize,
                    result, t * perTrack + logical * SectorSize, SectorSize);
            }
        }
        return result;
    }

    /// <summary>Heuristic filesystem identification from the boot sector of a logical image.</summary>
    public static string Identify(byte[] logical)
    {
        if (logical.Length < SectorSize) return "unknown";
        static bool Has(byte[] data, int offset, string text)
        {
            if (offset < 0 || offset + text.Length > data.Length) return false;
            for (var i = 0; i < text.Length; i++)
                if (data[offset + i] != (byte)text[i]) return false;
            return true;
        }
        if (Has(logical, 0x103, "PRODOS") || Has(logical, 0x121, "PRODOS") || Has(logical, 0x3A, "PRODOS"))
            return "ProDOS";
        if (Has(logical, 0x118, "COPYRIGHT (C) 1979, DIGITAL RESEARCH"))
            return "Apple CP/M (PCPI)";
        byte[] cpmBoot = { 0xA2, 0x55, 0xA9, 0x00, 0x9D, 0x00, 0x0D, 0xCA };
        if (logical.AsSpan(0x100, cpmBoot.Length).SequenceEqual(cpmBoot)) return "Apple CP/M";
        byte[] dosBoot = { 0xA2, 0x02, 0x8E, 0x52 };
        if (logical.AsSpan(0x100, dosBoot.Length).SequenceEqual(dosBoot)) return "Apple DOS 3.3";
        return "unknown";
    }
}
