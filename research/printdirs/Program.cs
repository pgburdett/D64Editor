using System.Text;
using D64Editor.Core;

if (args.Length != 2)
{
    Console.Error.WriteLine("usage: printdirs <source-dir> <output-file>");
    return 2;
}

string source = Path.GetFullPath(args[0]);
string output = Path.GetFullPath(args[1]);
if (!Directory.Exists(source))
{
    Console.Error.WriteLine($"source directory not found: {source}");
    return 2;
}

// Same image set as DiskBatch.PrintDirectories(), but case-insensitive because the
// shipped EnumerateFiles patterns are case-sensitive on Linux and miss *.D64 etc.
var supported = new HashSet<string>(
    new[] { ".d64", ".d71", ".d81", ".d80", ".d82", ".dnp", ".g64", ".nib" },
    StringComparer.OrdinalIgnoreCase);

var directories = Directory
    .EnumerateDirectories(source, "*", SearchOption.AllDirectories)
    .Prepend(source)
    .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
    .ToList();

var sb = new StringBuilder();
int images = 0;
int parsed = 0;
int skipped = 0;

foreach (var dir in directories)
{
    var paths = Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly)
        .Where(p => supported.Contains(Path.GetExtension(p)))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
        .ToList();

    foreach (var path in paths)
    {
        images++;
        var listing = LoadListing(path);
        if (listing is null)
        {
            skipped++;
            Console.Error.WriteLine($"skipped (unreadable/unsupported): {path}");
            continue;
        }

        string relPath = Path.GetRelativePath(dir, path);
        sb.Append(FormatFileBlockWithDetails(dir, relPath, listing.Value.Result, listing.Value.Details));
        sb.AppendLine();
        parsed++;
    }
}

string? parent = Path.GetDirectoryName(output);
if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
await File.WriteAllTextAsync(output, sb.ToString());

Console.WriteLine($"directories: {directories.Count} scanned");
Console.WriteLine($"images: {images} supported, {parsed} listed, {skipped} skipped");
Console.WriteLine($"output: {output}");
Console.WriteLine($"bytes: {new FileInfo(output).Length}");
return 0;

static Listing? LoadListing(string path)
{
    var ext = Path.GetExtension(path).ToLowerInvariant();
    try
    {
        switch (ext)
        {
            case ".d64":
            {
                var d64 = D64Image.Load(path);
                return new Listing(ToResult(d64.DiskName, d64.DiskId, d64.BlocksFree,
                        d64.Entries.Select(CatFromD64).ToList()),
                    d64.Entries.Select(e => new EntryDetail(
                        StartTs(e.StartTrack, e.StartSector),
                        SafeAddress(() => d64.GetAddressRange(e)))).ToList());
            }
            case ".d71":
            case ".d81":
            case ".d80":
            case ".d82":
            case ".dnp":
            {
                var info = CbmCatalog.Open(path);
                if (info is null) return null;
                return new Listing(ToResult(info.DiskName, info.DiskId, info.BlocksFree,
                        info.Entries.Select(CatFromCbm).ToList()),
                    info.Entries.Select(e => new EntryDetail(
                        StartTs(e.StartTrack, e.StartSector),
                        SafeAddress(() => ExclusiveRange(info.Export(e))))).ToList());
            }
            case ".g64":
            case ".nib":
            {
                byte[]? decoded = ext == ".g64"
                    ? G64Image.TryLoad(path)?.ToD64Bytes().Image
                    : NibImage.TryLoad(path)?.ToD64Bytes().Image;
                if (decoded is null || !DiskFormats.IsD64Size(decoded.Length)) return null;

                var tmp = Path.Combine(Path.GetTempPath(), "diraddr_" + Guid.NewGuid().ToString("N") + ".d64");
                try
                {
                    File.WriteAllBytes(tmp, decoded);
                    var d64 = D64Image.Load(tmp);
                    return new Listing(ToResult(d64.DiskName, d64.DiskId, d64.BlocksFree,
                            d64.Entries.Select(CatFromD64).ToList()),
                        d64.Entries.Select(e => new EntryDetail(
                            StartTs(e.StartTrack, e.StartSector),
                            SafeAddress(() => d64.GetAddressRange(e)))).ToList());
                }
                finally
                {
                    try { File.Delete(tmp); } catch { }
                }
            }
            default:
                return null;
        }
    }
    catch
    {
        return null;
    }
}

static CatEntry CatFromD64(D64FileEntry e) => new(e.FileName, e.SizeInBlocks, e.RawFileType,
    e.IsScratched, e.IsClosed, e.IsLocked);

static CatEntry CatFromCbm(CbmDirEntry e) => new(e.FileName, e.SizeInBlocks, e.RawFileType,
    e.IsScratched, e.IsClosed, e.IsLocked);

static string StartTs(int track, int sector) => $"T{track:D2}/S{sector:D2}";

static ImageDirectory.Result ToResult(string diskName, string diskId, int blocksFree, List<CatEntry> entries) =>
    new(diskName, diskId, blocksFree, entries);

static (ushort Start, ushort End) ExclusiveRange(byte[] bytes)
{
    if (bytes.Length < 2) return (0, 0);
    var start = (ushort)(bytes[0] | (bytes[1] << 8));
    var end = (ushort)(start + Math.Max(0, bytes.Length - 2));
    return (start, end);
}

static string SafeAddress(Func<(ushort Start, ushort End)> read)
{
    try
    {
        var (start, end) = read();
        if (start == 0 && end == 0) return "n/a";

        var hex = $"${start:X4}-${end:X4}";
        var dec = $"{start:D5}-{end:D5}";
        return $"{hex}  {dec}";
    }
    catch
    {
        return "n/a";
    }
}

static string FormatFileBlockWithDetails(string dir, string relPath, ImageDirectory.Result result,
    IReadOnlyList<EntryDetail> details)
{
    // Reuse the Core wrapper/header/footer formatting, inserting our extended entry lines
    // just before "N BLOCKS FREE.".
    var block = DirectoryFormatter.FormatFileBlock(dir, relPath, result.DiskName, result.DiskId,
        result.BlocksFree, Array.Empty<CatEntry>());
    var lines = block.Replace("\r\n", "\n").TrimEnd('\n').Split('\n').ToList();
    var insertAt = Math.Max(0, lines.Count - 1);

    for (var i = 0; i < result.Entries.Count; i++)
    {
        var detail = i < details.Count ? details[i] : new EntryDetail("n/a", "n/a");
        lines.Insert(insertAt + i, DirectoryFormatter.EntryLine(result.Entries[i])
            + "  " + detail.StartTs.PadRight(7)
            + "  " + detail.Addresses.PadLeft(24));
    }

    return string.Join('\n', lines) + "\n";
}

readonly record struct EntryDetail(string StartTs, string Addresses);

readonly record struct Listing(ImageDirectory.Result Result, List<EntryDetail> Details);
