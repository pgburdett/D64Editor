using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using D64Editor.Core;

if (args.Length is < 2 or > 4)
{
    Console.Error.WriteLine("usage: printdirs <source-dir> <output-file> [max-archives] [max-direct-images]");
    Console.Error.WriteLine("       limits: -1 means unlimited (default)");
    return 2;
}

int maxArchives = args.Length > 2 && int.TryParse(args[2], out var ma) ? ma : -1;
int maxDirectImages = args.Length > 3 && int.TryParse(args[3], out var md) ? md : -1;
if (maxArchives < -1 || maxDirectImages < -1)
{
    Console.Error.WriteLine("limits must be -1 (unlimited) or a non-negative number");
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
var supportedImages = new HashSet<string>(
    new[] { ".d64", ".d71", ".d81", ".d80", ".d82", ".dnp", ".g64", ".nib" },
    StringComparer.OrdinalIgnoreCase);
const int MaxArchiveDepth = 8;
const int MaxLoggedErrors = 500;

string? parent = Path.GetDirectoryName(output);
if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

using var writer = new StreamWriter(output, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

var tempRoot = Path.Combine(Path.GetTempPath(), "d64e-printdirs-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempRoot);

var state = new State
{
    Output = writer,
    SourceRoot = source,
    TempRoot = tempRoot,
    SupportedImages = supportedImages,
    MaxArchives = maxArchives,
    MaxDirectImages = maxDirectImages,
    Stopwatch = Stopwatch.StartNew()
};

try
{
    ProcessDirectoryTree(source, "", 0, state);
}
finally
{
    try { Directory.Delete(tempRoot, recursive: true); } catch { }
}

AppendSummary(state.Output, state);

writer.Flush();

Console.WriteLine($"archives: {state.Archives} processed ({state.NestedArchives} nested), {state.ArchiveFailures} failed" +
                  (state.MaxArchives >= 0 ? $" [limit {state.MaxArchives}, skipped {state.ArchiveLimitSkipped}]" : ""));
Console.WriteLine($"images: {state.DirectImages} direct, {state.ArchiveImages} in archives, {state.SkippedImages} skipped" +
                  (state.MaxDirectImages >= 0 ? $" [direct limit {state.MaxDirectImages}]" : ""));
Console.WriteLine($"directory errors: {state.DirectoryErrors}");
Console.WriteLine($"output: {output}");
Console.WriteLine($"bytes: {new FileInfo(output).Length}");
return 0;

static void ProcessDirectoryTree(string dir, string displayPrefix, int archiveDepth, State state)
{
    string[] files;
    string[] dirs;
    try
    {
        // Materialize before recursing: a malformed archive entry can create a directory name
        // that cannot be reopened through the decoded string, which would otherwise abort the run.
        files = Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
        dirs = Directory.EnumerateDirectories(dir, "*", SearchOption.TopDirectoryOnly)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
    }
    catch (Exception ex)
    {
        state.DirectoryErrors++;
        if (state.DirectoryErrors <= MaxLoggedErrors)
            Console.Error.WriteLine($"directory error: {dir}: {ex.Message}");
        return;
    }

    foreach (var path in files)
    {
        var display = displayPrefix + Path.GetFileName(path);
        ProcessFile(path, display, archiveDepth, state);
    }

    foreach (var sub in dirs)
    {
        ProcessDirectoryTree(sub, displayPrefix + Path.GetFileName(sub) + "/", archiveDepth, state);
    }
}

static void ProcessFile(string path, string displayPath, int archiveDepth, State state)
{
    if (LooksLikeDiskImage(path, state.SupportedImages))
    {
        if (state.MaxDirectImages >= 0 && state.DirectImages >= state.MaxDirectImages) return;
        EmitImage(path, displayPath, archiveDepth, state);
        return;
    }

    if (!IsArchive(path)) return;

    if (state.MaxArchives >= 0 && state.Archives >= state.MaxArchives)
    {
        state.ArchiveLimitSkipped++;
        return;
    }

    if (archiveDepth >= MaxArchiveDepth)
    {
        RecordArchiveError(state, $"{displayPath}: archive depth limit {MaxArchiveDepth} reached");
        return;
    }

    var outDir = Path.Combine(state.TempRoot, $"a{state.ArchiveCounter++:D5}");
    Directory.CreateDirectory(outDir);

    try
    {
        bool ok;
        try
        {
            ok = ExtractArchiveTo(path, outDir);
        }
        catch (Exception ex)
        {
            ok = false;
            if (state.ArchiveFailures <= MaxLoggedErrors)
                Console.Error.WriteLine($"archive error: {displayPath}: {ex.Message}");
        }

        if (!ok)
        {
            RecordArchiveError(state, $"{displayPath}: could not extract");
            return;
        }

        state.Archives++;
        if (archiveDepth > 0) state.NestedArchives++;
        MaybeReportProgress(state);

        // Extracted files keep the archive chain in the display name: outer.zip!/sub/inner.d64.
        ProcessDirectoryTree(outDir, displayPath + "!/", archiveDepth + 1, state);
    }
    finally
    {
        // Always remove partial/full extraction output. Leaving failed partials behind filled /tmp
        // and turned a few bad archives into a cascade of "No space left on device" failures.
        try { Directory.Delete(outDir, recursive: true); } catch { }
    }
}

static void RecordArchiveError(State state, string message)
{
    state.ArchiveFailures++;
    if (state.ArchiveFailures > MaxLoggedErrors) return;

    state.ArchiveErrors.Add(message);
    Console.Error.WriteLine("skipped archive: " + message);
    if (state.ArchiveFailures == MaxLoggedErrors)
        Console.Error.WriteLine($"additional archive failures will be counted but not logged");
}

static void EmitImage(string path, string displayPath, int archiveDepth, State state)
{
    var listing = LoadListing(path);
    if (listing is null)
    {
        state.SkippedImages++;
        Console.Error.WriteLine($"skipped (unreadable/unsupported): {displayPath}");
        return;
    }

    state.Output.Write(FormatFileBlockWithDetails(state.SourceRoot, displayPath,
        listing.Value.Result, listing.Value.Details));
    state.Output.WriteLine();

    if (archiveDepth == 0) state.DirectImages++;
    else state.ArchiveImages++;
    MaybeReportProgress(state);
}

static void MaybeReportProgress(State state)
{
    var images = state.DirectImages + state.ArchiveImages;
    if (state.Archives - state.LastProgressArchives < 1000 &&
        images - state.LastProgressImages < 5000) return;

    state.LastProgressArchives = state.Archives;
    state.LastProgressImages = images;
    Console.Error.WriteLine(
        $"progress: {state.Stopwatch.Elapsed:hh\\:mm\\:ss} " +
        $"archives={state.Archives} (nested={state.NestedArchives}, failed={state.ArchiveFailures}) " +
        $"images={images} (direct={state.DirectImages}, archive={state.ArchiveImages}, " +
        $"skipped={state.SkippedImages})");
}

static bool LooksLikeDiskImage(string path, HashSet<string> supportedImages)
{
    var ext = Path.GetExtension(path).ToLowerInvariant();
    if (!supportedImages.Contains(ext)) return false;

    // macOS Interface Builder files also use .nib. Only MNIB captures are Commodore disk images.
    if (ext == ".nib") return HasAsciiSignature(path, "MNIB-1541-RAW");
    return true;
}

static bool HasAsciiSignature(string path, string signature)
{
    try
    {
        using var fs = File.OpenRead(path);
        var buffer = new byte[signature.Length];
        var read = fs.Read(buffer, 0, buffer.Length);
        return read == buffer.Length &&
               Encoding.ASCII.GetString(buffer).Equals(signature, StringComparison.OrdinalIgnoreCase);
    }
    catch
    {
        return false;
    }
}

static bool HasBinarySignature(string path, params byte[] signature)
{
    try
    {
        using var fs = File.OpenRead(path);
        var buffer = new byte[signature.Length];
        var read = fs.Read(buffer, 0, buffer.Length);
        return read == buffer.Length && buffer.SequenceEqual(signature);
    }
    catch
    {
        return false;
    }
}

static bool IsArchive(string path)
{
    if (ArchiveExtract.LooksLikeArchive(path)) return true;

    var ext = Path.GetExtension(path).ToLowerInvariant();
    // Some C64 collections use .gz for non-gzip files (for example LNX program dumps).
    if (ext == ".gz") return HasBinarySignature(path, 0x1F, 0x8B);
    if (ext is ".7z" or ".rar" or ".arc") return true;

    if (ext == ".prg")
    {
        try { return LegacyArchives.IsLhaSfx(File.ReadAllBytes(path)); }
        catch { return false; }
    }

    return false;
}

static bool ExtractArchiveTo(string path, string outDir)
{
    Directory.CreateDirectory(outDir);
    var lower = path.ToLowerInvariant();

    if (lower.EndsWith(".gz") && !lower.EndsWith(".tar.gz")) return ExtractGzip(path, outDir);

    if (lower.EndsWith(".7z") || lower.EndsWith(".rar"))
        return RunTool("7z", outDir, "x", "-y", $"-o{outDir}", path);

    if (lower.EndsWith(".arc"))
    {
        if (RunTool("unar", outDir, "-f", "-o", outDir, "-D", path)) return true;
        return RunTool("7z", outDir, "x", "-y", $"-o{outDir}", path);
    }

    // Core handles zip/tar/tar.gz/tgz/lha/lzh/arj and C64 LHA SFX PRGs.
    try
    {
        ArchiveExtract.Extract(path, outDir, imagesOnly: false);
        return true;
    }
    catch
    {
        return false;
    }
}

static bool ExtractGzip(string path, string outDir)
{
    using var ms = new MemoryStream();
    using (var input = File.OpenRead(path))
    using (var gzip = new GZipStream(input, CompressionMode.Decompress))
        gzip.CopyTo(ms);

    var bytes = ms.ToArray();
    var innerName = "inner" + GuessGzipInnerExtension(path, bytes);
    File.WriteAllBytes(Path.Combine(outDir, innerName), bytes);
    return true;
}

static string GuessGzipInnerExtension(string path, byte[] bytes)
{
    if (bytes.Length >= 262 && Encoding.ASCII.GetString(bytes, 257, 5).StartsWith("ustar", StringComparison.OrdinalIgnoreCase))
        return ".tar";
    if (StartsWithAscii(bytes, "GCR-1541")) return ".g64";
    if (StartsWithAscii(bytes, "MNIB-1541")) return ".nib";
    if (StartsWithAscii(bytes, "C64 tape image file")) return ".t64";

    var name = Path.GetFileName(path);
    if (name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)) name = name[..^3];

    foreach (var ext in new[] { ".d64", ".d71", ".d81", ".d80", ".d82", ".dnp", ".g64", ".nib", ".t64", ".tar" })
    {
        var idx = name.LastIndexOf(ext, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) continue;

        var tail = name[(idx + ext.Length)..];
        if (tail.Length == 0 || tail.All(c => c == '-' || Uri.IsHexDigit(c))) return ext;
    }

    return DiskFormats.IsD64Size(bytes.Length) ? ".d64" : ".bin";
}

static bool StartsWithAscii(byte[] bytes, string text) =>
    bytes.Length >= text.Length &&
    Encoding.ASCII.GetString(bytes, 0, text.Length).Equals(text, StringComparison.OrdinalIgnoreCase);

static bool RunTool(string tool, string workDir, params string[] args)
{
    var exe = FindTool(tool);
    if (exe is null)
    {
        Console.Error.WriteLine($"tool not found: {tool}");
        return false;
    }

    var psi = new ProcessStartInfo(exe)
    {
        WorkingDirectory = workDir,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true
    };
    foreach (var arg in args) psi.ArgumentList.Add(arg);

    var process = Process.Start(psi);
    if (process is null) return false;
    using (process)
    {
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            var detail = (stdout + stderr).Trim();
            if (detail.Length > 400) detail = detail[..400] + "...";
            Console.Error.WriteLine($"{tool} failed (exit {process.ExitCode}): {detail}");
            return false;
        }
    }
    return true;
}

static string? FindTool(string name)
{
    var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
    foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
    {
        foreach (var candidate in new[] { name, name + ".exe" })
        {
            var full = Path.Combine(dir, candidate);
            if (File.Exists(full)) return full;
        }
    }
    return null;
}

static void AppendSummary(TextWriter sb, State state)
{
    var dashes = new string('-', 78);
    sb.WriteLine();
    sb.WriteLine(dashes);
    sb.WriteLine("-- DIRECTORY EXPORT SUMMARY --");
    sb.WriteLine(dashes);
    sb.WriteLine($"direct disk images: {state.DirectImages}");
    sb.WriteLine($"disk images in archives: {state.ArchiveImages}");
    sb.WriteLine($"archives processed: {state.Archives} ({state.NestedArchives} nested)");
    if (state.MaxDirectImages >= 0) sb.WriteLine($"direct image limit: {state.MaxDirectImages}");
    if (state.MaxArchives >= 0)
        sb.WriteLine($"archive limit: {state.MaxArchives} ({state.ArchiveLimitSkipped} skipped by limit)");
    sb.WriteLine($"skipped disk images: {state.SkippedImages}");
    sb.WriteLine($"failed archives: {state.ArchiveFailures}");
    sb.WriteLine($"directory errors: {state.DirectoryErrors}");
    if (state.ArchiveErrors.Count > 0)
    {
        sb.WriteLine("archive problems:");
        foreach (var error in state.ArchiveErrors) sb.WriteLine("  " + error);
    }
}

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

sealed class State
{
    public required TextWriter Output { get; init; }
    public required string SourceRoot { get; init; }
    public required string TempRoot { get; init; }
    public required HashSet<string> SupportedImages { get; init; }
    public int MaxArchives;
    public int MaxDirectImages;
    public int ArchiveLimitSkipped;
    public int DirectImages;
    public int ArchiveImages;
    public int SkippedImages;
    public int Archives;
    public int NestedArchives;
    public int ArchiveFailures;
    public int DirectoryErrors;
    public int ArchiveCounter;
    public int LastProgressArchives;
    public int LastProgressImages;
    public Stopwatch Stopwatch { get; init; } = Stopwatch.StartNew();
    public List<string> ArchiveErrors { get; } = new();
}
