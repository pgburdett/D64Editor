using System.Text;

namespace D64Editor.Core;

/// <summary>
///     Offline scanner for V-MAX 3/4 sectors stored in raw G64 tracks.
///     V-MAX sectors do not use CBM DOS sync/header blocks; they start with a run
///     of $49 bytes terminated by $EE, followed by 3:4 VGR-encoded data and a
///     high-bit-clear end-of-sector byte. The decoded stream begins with $60 RTS,
///     a file number, a flagged sector number, a size byte, a parity byte, then
///     the scrambled/packed payload.
/// </summary>
public static class VmaxScan
{
    public sealed record SectorInfo(
        int Track, int Offset, int Header49Bytes, int DataBytes, byte EndMarker,
        byte Rts, byte FileNumber, byte Sector, byte Size, byte Parity,
        byte NextTrackRaw, byte NextTrack, bool Last, bool ParityOk, byte[] Decoded);

    public sealed record TrackInfo(
        int Track, int Bytes, int Headers, int SectorsDecoded, string[] Flags);

    public sealed record Report(
        string Path, IReadOnlyList<TrackInfo> Tracks, IReadOnlyList<SectorInfo> Sectors, string Text);

    // From Revolution-V vgr-encode.asm. Index = 6-bit value, value = GCR byte.
    private static readonly byte[] VgrTable =
    {
        0xF7, 0xF6, 0xF4, 0xF5, 0xF3, 0xF2, 0xEF, 0xEE,
        0xEC, 0xED, 0xEA, 0xEB, 0xE9, 0xE7, 0xE6, 0xE4,
        0xE5, 0xDE, 0xDC, 0xDD, 0xD9, 0xDB, 0xD3, 0xD7,
        0xDF, 0xCF, 0xCE, 0xCC, 0xCD, 0xCB, 0xCA, 0xC9,
        0xBE, 0xBC, 0xB2, 0xBD, 0xB9, 0xB4, 0xBB, 0xBA,
        0xB6, 0xB7, 0xB5, 0xAF, 0xAD, 0xAE, 0xAC, 0xAB,
        0xA7, 0x9F, 0x9E, 0x9D, 0x9B, 0x97, 0xAA, 0xA9,
        0x9C, 0x99, 0x93, 0x92, 0x96, 0xA6, 0xA4, 0xA5
    };

    private static readonly int[] VgrDecode = BuildDecode();

    private static int[] BuildDecode()
    {
        var map = new int[256];
        Array.Fill(map, -1);
        for (var i = 0; i < VgrTable.Length; i++) map[VgrTable[i]] = i;
        return map;
    }

    private static bool TryDecodeQuad(byte g0, byte g1, byte g2, byte g3, out byte b3, out byte b2, out byte b1)
    {
        b3 = b2 = b1 = 0;
        var v0 = VgrDecode[g0];
        var v1 = VgrDecode[g1];
        var v2 = VgrDecode[g2];
        var v3 = VgrDecode[g3];
        if (v0 < 0 || v1 < 0 || v2 < 0 || v3 < 0) return false;
        b1 = (byte)(v1 ^ (v0 << 2));
        b2 = (byte)(v2 ^ (v0 << 4));
        b3 = (byte)(v3 ^ (v0 << 6));
        return true;
    }

    private static (int Offset, int Header49Bytes, int DataStart) FindNextHeader(byte[] raw, int from)
    {
        for (var i = from; i + 2 < raw.Length; i++)
        {
            if (raw[i] != 0x49 || raw[i + 1] != 0x49) continue;
            var p = i;
            while (p < raw.Length && raw[p] == 0x49) p++;
            if (p < raw.Length && raw[p] == 0xEE) return (i, i == p ? 0 : p - i, p + 1);
        }
        return (-1, 0, -1);
    }

    private static (byte[] Decoded, int DataBytes, byte EndMarker, bool Clean) DecodeSector(byte[] raw, int start)
    {
        var decoded = new List<byte>();
        var p = start;
        var clean = true;
        while (p + 4 <= raw.Length && decoded.Count < 0x118)
        {
            if ((raw[p] & 0x80) == 0) break;
            if (!TryDecodeQuad(raw[p], raw[p + 1], raw[p + 2], raw[p + 3], out var b3, out var b2, out var b1))
            {
                clean = false;
                break;
            }
            // Revolution-V stores plane3, plane2, plane1 per quad.
            decoded.Add(b3);
            decoded.Add(b2);
            decoded.Add(b1);
            p += 4;
        }
        var end = p < raw.Length ? raw[p] : (byte)0;
        if (p + 4 > raw.Length) clean = false;
        return (decoded.ToArray(), p - start, end, clean);
    }

    private static bool ParityOk(byte[] decoded, byte parity)
    {
        if (decoded.Length < 6) return false;
        var p = 0;
        for (var i = 0; i < decoded.Length; i++)
        {
            if (i == 4) continue;
            p ^= decoded[i];
        }
        return p == parity;
    }

    // Revolution-V drv-analyse.asm: the loader's first block contains $55,$ED
    // followed by $6A for V-MAX 3 or $93 for V-MAX 4.
    private static string DetectLoaderVersion(byte[] raw)
    {
        var v3 = 0; var v4 = 0; var other = new List<string>();
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] != 0x55 || raw[(i + 1) % raw.Length] != 0xED) continue;
            var id = raw[(i + 2) % raw.Length];
            if (id == 0x6A) { v3++; if (v3 == 1) other.Add($"v3@{i:X4}"); }
            else if (id == 0x93) { v4++; if (v4 == 1) other.Add($"v4@{i:X4}"); }
            else if (other.Count < 8) other.Add($"{i:X4}:${id:X2}");
        }
        var parts = new List<string>();
        if (v3 > 0) parts.Add($"v3={v3}");
        if (v4 > 0) parts.Add($"v4={v4}");
        if (other.Count > 0) parts.Add("other " + string.Join(",", other));
        return parts.Count == 0 ? "unknown" : string.Join(" ", parts);
    }

    public static Report Analyze(string path, int fromTrack = 1, int toTrack = 42, string? extractDir = null)
    {
        var g64 = G64Image.TryLoad(path)
                  ?? throw new InvalidDataException("Not a valid G64 image.");

        var tracks = new List<TrackInfo>();
        var sectors = new List<SectorInfo>();
        var sb = new StringBuilder();
        sb.AppendLine($"V-MAX 3/4 scan: {path}");

        if (extractDir is not null) Directory.CreateDirectory(extractDir);

        foreach (var track in Enumerable.Range(fromTrack, toTrack - fromTrack + 1))
        {
            var raw = g64.GetWholeTrackData(track);
            if (raw is null) continue;

            if (track == 20)
                sb.AppendLine($"T20: loader signature {DetectLoaderVersion(raw)}");

            var trackSectors = new List<SectorInfo>();
            var headerRuns = 0;
            var pos = 0;
            while (true)
            {
                var (off, hdr49, dataStart) = FindNextHeader(raw, pos);
                if (off < 0) break;
                pos = dataStart;
                headerRuns++;

                var (decoded, dataBytes, end, clean) = DecodeSector(raw, dataStart);
                if (decoded.Length < 6 || !clean)
                {
                    sb.AppendLine($"T{track:00} @{off:X4}: {hdr49} x $49 + $EE, undecodable sector");
                    continue;
                }

                // Revolution-V stores (size + 2) quads; the encoder adds one
                // padding quad of $F7 before the end marker.
                var size = decoded[3];
                var used = Math.Min(decoded.Length, (size + 2) * 3);
                decoded = decoded.Take(used).ToArray();

                var sector = new SectorInfo(
                    track, off, hdr49, dataBytes, end,
                    decoded[0], decoded[1], (byte)(decoded[2] & 0x7F),
                    size, decoded[4], decoded[5], (byte)(decoded[5] & 0x7F),
                    (decoded[5] & 0x80) != 0,
                    ParityOk(decoded, decoded[4]), decoded);
                trackSectors.Add(sector);
                sectors.Add(sector);

                sb.AppendLine(
                    $"T{track:00} @{off:X4}: hdr={hdr49}x49+EE data={dataBytes} eos=${end:X2} " +
                    $"rts=${sector.Rts:X2} file=${sector.FileNumber:X2} " +
                    $"sec=${sector.Sector:X2} next=${sector.NextTrackRaw:X2}" +
                    $"({(sector.Last ? "last" : sector.NextTrack % 2 == 0 ? "T" + sector.NextTrack / 2 : "?")}) " +
                    $"size=${sector.Size:X2} parity=${sector.Parity:X2} " +
                    $"stored={decoded.Length} payload={Math.Max(0, decoded.Length - 6)} " +
                    $"parityOk={sector.ParityOk}");

                if (extractDir is not null)
                {
                    var name = $"t{track:00}-o{off:X4}-f{sector.FileNumber:X2}-s{sector.Sector:X2}";
                    var pathDec = Path.Combine(extractDir, name + ".dec");
                    File.WriteAllBytes(pathDec, decoded);
                    var payloadLen = Math.Max(0, decoded.Length - 6);
                    if (payloadLen > 0)
                        File.WriteAllBytes(Path.Combine(extractDir, name + ".payload"),
                            decoded.Skip(6).Take(payloadLen).ToArray());
                }
            }

            var flags = new List<string>();
            if (headerRuns == 0) flags.Add("no V-MAX headers");
            if (headerRuns > 0 && trackSectors.Count != headerRuns)
                flags.Add($"{trackSectors.Count}/{headerRuns} sectors decoded");
            if (trackSectors.Any(s => !s.ParityOk))
                flags.Add("bad sector parity");
            tracks.Add(new TrackInfo(track, raw.Length, headerRuns, trackSectors.Count, flags.ToArray()));

            if (headerRuns > 0)
                sb.AppendLine($"T{track:00}: {raw.Length} bytes, {headerRuns} header(s), {trackSectors.Count} decoded" +
                              (flags.Count > 0 ? "  [" + string.Join("; ", flags) + "]" : ""));
        }

        sb.AppendLine($"Scanned {tracks.Count} track(s); {sectors.Count} V-MAX sector(s) decoded.");
        return new Report(path, tracks, sectors, sb.ToString());
    }
}
