using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using D64Editor.Core;

if (args.Length is < 2 or > 8)
{
    Console.Error.WriteLine("usage: archive-audit <source-dir> <report.csv> [--max-depth N] [--temp-root DIR] [--failed-dir DIR]");
    Console.Error.WriteLine("default max depth: 8; default temp root: a unique directory under TMPDIR");
    return 2;
}

string source = Path.GetFullPath(args[0]);
string report = Path.GetFullPath(args[1]);
int maxDepth = 8;
string? tempRootOverride = null;
string? failedDir = null;

for (int i = 2; i < args.Length; i++)
{
    if (args[i] == "--max-depth" && i + 1 < args.Length)
    {
        if (!int.TryParse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture, out maxDepth) || maxDepth < 1)
        {
            Console.Error.WriteLine("--max-depth must be a positive integer");
            return 2;
        }
    }
    else if (args[i] == "--temp-root" && i + 1 < args.Length)
    {
        tempRootOverride = Path.GetFullPath(args[++i]);
    }
    else if (args[i] == "--failed-dir" && i + 1 < args.Length)
    {
        failedDir = Path.GetFullPath(args[++i]);
    }
    else
    {
        Console.Error.WriteLine($"unknown argument: {args[i]}");
        return 2;
    }
}

if (!Directory.Exists(source))
{
    Console.Error.WriteLine($"source directory not found: {source}");
    return 2;
}

string? reportParent = Path.GetDirectoryName(report);
if (!string.IsNullOrEmpty(reportParent)) Directory.CreateDirectory(reportParent);

bool ownsTempRoot = tempRootOverride is null;
string tempRoot = tempRootOverride ?? Path.Combine(Path.GetTempPath(), "d64e-archive-audit-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempRoot);

TextWriter? manifest = null;
if (failedDir is not null)
{
    Directory.CreateDirectory(failedDir);
    manifest = new StreamWriter(Path.Combine(failedDir, "manifest.csv"), append: false,
        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    manifest.WriteLine("saved_path,display_path,status,reason_category,reason,kind,source_path");
}

using (manifest)
{
var state = new State
{
    SourceRoot = source,
    TempRoot = tempRoot,
    MaxDepth = maxDepth,
    FailedDir = failedDir,
    Manifest = manifest,
    Stopwatch = Stopwatch.StartNew()
};

using (var writer = new StreamWriter(report, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
{
    state.Output = writer;
    writer.WriteLine("source_path,display_path,chain,kind,depth,status,reason_category,reason,handler,tool_exit_code,size,extracted_files,duration_ms");
    try
    {
        await ProcessDirectoryTreeAsync(source, "", 0, state);
    }
    finally
    {
        try { writer.Flush(); } catch { }
        if (ownsTempRoot)
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}

state.Stopwatch.Stop();
string summaryPath = report + ".summary.txt";
WriteSummary(summaryPath, state);

Console.WriteLine($"archives: {state.ArchivesOk} ok, {state.ArchivesFailed} failed, {state.DepthLimit} at depth limit");
Console.WriteLine($"skipped archive-like files: {state.SkippedCandidates}");
Console.WriteLine($"directory errors: {state.DirectoryErrors}");
Console.WriteLine($"nested archives: {state.NestedArchives}");
Console.WriteLine($"report: {report}");
Console.WriteLine($"summary: {summaryPath}");
Console.WriteLine($"elapsed: {state.Stopwatch.Elapsed:hh\\:mm\\:ss}");
Console.WriteLine($"saved failed archives: {state.SavedCount}" + (failedDir is null ? "" : $" in {failedDir}"));
return 0;
}

static async Task ProcessDirectoryTreeAsync(string dir, string displayPrefix, int archiveDepth, State state)
{
    string[] files;
    string[] dirs;
    try
    {
        files = Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
        dirs = Directory.EnumerateDirectories(dir, "*", SearchOption.TopDirectoryOnly)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
    }
    catch (Exception ex)
    {
        state.DirectoryErrors++;
        RecordRow(state, dir, displayPrefix.TrimEnd('/'), "directory", archiveDepth, "error",
            "directory-unreadable", Describe(ex), "filesystem", null, -1, null, 0);
        Console.Error.WriteLine($"directory error: {dir}: {ex.Message}");
        MaybeReportProgress(state);
        return;
    }

    foreach (string path in files)
    {
        string displayPath = displayPrefix + Path.GetFileName(path);
        await ProcessFileAsync(path, displayPath, archiveDepth, state);
    }

    foreach (string sub in dirs)
    {
        await ProcessDirectoryTreeAsync(sub, displayPrefix + Path.GetFileName(sub) + "/", archiveDepth, state);
    }
}

static async Task ProcessFileAsync(string path, string displayPath, int archiveDepth, State state)
{
    var classification = ClassifyArchive(path);
    if (classification.Kind is null)
    {
        if (classification.Reason is not null)
        {
            RecordRow(state, path, displayPath, "candidate", archiveDepth, "skipped",
                "not-an-archive-candidate", classification.Reason, "signature-check", null,
                FileSize(path), null, 0);
            state.SkippedCandidates++;
            MaybeReportProgress(state);
        }
        return;
    }

    if (archiveDepth >= state.MaxDepth)
    {
        string reason = $"archive depth limit {state.MaxDepth} reached";
        RecordRow(state, path, displayPath, classification.Kind, archiveDepth, "depth-limit",
            "depth-limit", reason, "none", null, FileSize(path), null, 0);
        state.DepthLimit++;
        IncrementCategory(state, "depth-limit");
        Console.Error.WriteLine($"depth limit: {displayPath}");
        SaveFailedArchive(state, path, displayPath, "depth-limit", "depth-limit", reason, classification.Kind);
        MaybeReportProgress(state);
        return;
    }

    string outDir = Path.Combine(state.TempRoot, $"a{state.ArchiveCounter++:D06}");
    var sw = Stopwatch.StartNew();
    ExtractionResult result;
    try
    {
        Directory.CreateDirectory(outDir);
        result = await ExtractArchiveDetailedAsync(path, outDir);
    }
    catch (Exception ex)
    {
        result = new ExtractionResult(false, classification.Kind, "unexpected-error", Describe(ex), null, 0);
    }

    sw.Stop();
    if (result.Ok)
    {
        state.ArchivesOk++;
        if (archiveDepth > 0) state.NestedArchives++;
        IncrementHandler(state, result.Handler);
    }
    else
    {
        state.ArchivesFailed++;
        IncrementCategory(state, result.Category);
    }

    RecordRow(state, path, displayPath, classification.Kind, archiveDepth,
        result.Ok ? "ok" : "failed", result.Ok ? "ok" : result.Category, result.Reason,
        result.Handler, result.ExitCode, FileSize(path), result.ExtractedFiles, sw.ElapsedMilliseconds);

    if (!result.Ok)
    {
        Console.Error.WriteLine($"archive failed: {displayPath}: {result.Category}: {result.Reason}");
        SaveFailedArchive(state, path, displayPath, "failed", result.Category, result.Reason, classification.Kind);
        MaybeReportProgress(state);
    }

    try
    {
        if (result.Ok)
            await ProcessDirectoryTreeAsync(outDir, displayPath + "!/", archiveDepth + 1, state);
    }
    finally
    {
        try { Directory.Delete(outDir, recursive: true); } catch { }
    }

    MaybeReportProgress(state);
}

static (string? Kind, string? Reason) ClassifyArchive(string path)
{
    string lower = path.ToLowerInvariant();
    string ext = Path.GetExtension(lower);

    if (ArchiveExtract.LooksLikeArchive(path))
    {
        if (lower.EndsWith(".tar.gz")) return ("tar.gz", null);
        if (lower.EndsWith(".zip")) return ("zip", null);
        if (lower.EndsWith(".tar")) return ("tar", null);
        if (lower.EndsWith(".tgz")) return ("tgz", null);
        if (lower.EndsWith(".lha")) return ("lha", null);
        if (lower.EndsWith(".lzh")) return ("lzh", null);
        if (lower.EndsWith(".arj")) return ("arj", null);
    }

    if (ext == ".gz")
    {
        if (!HasBinarySignature(path, 0x1F, 0x8B))
            return (null, "extension is .gz but gzip magic 1f 8b is missing");
        return ("gzip", null);
    }

    if (ext is ".7z" or ".rar" or ".arc") return (ext[1..], null);

    if (ext == ".prg")
    {
        try
        {
            return LegacyArchives.IsLhaSfx(File.ReadAllBytes(path)) ? ("lha-sfx", null) : (null, null);
        }
        catch (Exception ex)
        {
            return (null, $"could not check C64 LHA SFX signature: {Describe(ex)}");
        }
    }

    return (null, null);
}

static async Task<ExtractionResult> ExtractArchiveDetailedAsync(string path, string outDir)
{
    string lower = path.ToLowerInvariant();

    if (lower.EndsWith(".tar.gz") || lower.EndsWith(".tgz"))
    {
        ToolResult tool = await RunToolAsync("tar", outDir, "-xzf", path, "-C", outDir);
        return ToResult(tool, "tar");
    }

    if (lower.EndsWith(".tar"))
    {
        ToolResult tool = await RunToolAsync("tar", outDir, "-xf", path, "-C", outDir);
        return ToResult(tool, "tar");
    }

    if (lower.EndsWith(".gz"))
    {
        return await ExtractGzipCliAsync(path, outDir);
    }

    if (lower.EndsWith(".zip"))
    {
        // .NET ZipArchive rejects older ZIP methods such as Implode even though Info-ZIP unzip
        // handles them. Use unzip only; do not substitute another tool.
        ToolResult tool = await RunToolAsync("unzip", outDir, "-o", "-d", outDir, path);
        return ToResult(tool, "unzip");
    }

    if (lower.EndsWith(".7z") || lower.EndsWith(".rar"))
    {
        ToolResult tool = await RunToolAsync("7z", outDir, "x", "-y", $"-o{outDir}", path);
        return ToResult(tool, "7z");
    }

    if (lower.EndsWith(".arc"))
    {
        ToolResult tool = await RunToolAsync("unar", outDir, "-f", "-o", outDir, "-D", path);
        return ToResult(tool, "unar");
    }

    if (lower.EndsWith(".lha") || lower.EndsWith(".lzh"))
    {
        ToolResult tool = await RunToolAsync("lha", outDir, "xf", path);
        return ToResult(tool, "lha");
    }

    if (lower.EndsWith(".prg"))
    {
        // C64 SFX PRGs need the embedded LHA carved out first; extraction itself still uses lha only.
        try
        {
            int count = LegacyArchives.ExtractLha(path, outDir);
            return new ExtractionResult(true, "lha", "ok", "", null, count);
        }
        catch (Exception ex)
        {
            string reason = Describe(ex);
            return new ExtractionResult(false, "lha", CategorizeReason(reason), reason, null, 0);
        }
    }

    if (lower.EndsWith(".arj"))
    {
        ToolResult tool = await RunToolAsync("arj", outDir, "x", "-y", path);
        return ToResult(tool, "arj");
    }

    return new ExtractionResult(false, "unknown", "unsupported-format-or-method",
        $"Unsupported archive type: {path}", null, 0);
}

static ExtractionResult ToResult(ToolResult tool, string handler)
{
    if (tool.Ok)
        return new ExtractionResult(true, handler, "ok", "", tool.ExitCode, tool.ExtractedFiles);

    // Some archives extract usable content but report member CRC/data warnings (unzip exit 2).
    // Keep the warning in the report but treat as usable so nested contents are audited.
    if (handler == "unzip" && tool.ExitCode == 2 && tool.ExtractedFiles > 0)
        return new ExtractionResult(true, handler, "warning", tool.Reason, tool.ExitCode, tool.ExtractedFiles);

    return new ExtractionResult(false, handler, CategorizeReason(tool.Reason), tool.Reason, tool.ExitCode, 0);
}

static async Task<ExtractionResult> ExtractGzipCliAsync(string path, string outDir)
{
    string temp = Path.Combine(outDir, "inner.tmp");
    ToolToFileResult result = await RunToolToFileAsync("gzip", temp, outDir, "-dc", path);
    if (!result.Ok)
        return new ExtractionResult(false, "gzip", CategorizeReason(result.Reason), result.Reason, result.ExitCode, 0);

    try
    {
        byte[] bytes = File.ReadAllBytes(temp);
        string innerName = "inner" + GuessGzipInnerExtension(path, bytes);
        File.Move(temp, Path.Combine(outDir, innerName), overwrite: true);
        return new ExtractionResult(true, "gzip", "ok", "", result.ExitCode, 1);
    }
    catch (Exception ex)
    {
        string reason = Describe(ex);
        return new ExtractionResult(false, "gzip", CategorizeReason(reason), reason, result.ExitCode, 0);
    }
}

static string GuessGzipInnerExtension(string path, byte[] bytes)
{
    if (bytes.Length >= 262 && Encoding.ASCII.GetString(bytes, 257, 5).StartsWith("ustar", StringComparison.OrdinalIgnoreCase))
        return ".tar";
    if (StartsWithAscii(bytes, "GCR-1541")) return ".g64";
    if (StartsWithAscii(bytes, "MNIB-1541")) return ".nib";
    if (StartsWithAscii(bytes, "C64 tape image file")) return ".t64";

    string name = Path.GetFileName(path);
    if (name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)) name = name[..^3];
    foreach (string ext in new[] { ".d64", ".d71", ".d81", ".d80", ".d82", ".dnp", ".g64", ".nib", ".t64", ".tar" })
    {
        int idx = name.LastIndexOf(ext, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) continue;
        string tail = name[(idx + ext.Length)..];
        if (tail.Length == 0 || tail.All(c => c == '-' || Uri.IsHexDigit(c))) return ext;
    }

    return DiskFormats.IsD64Size(bytes.Length) ? ".d64" : ".bin";
}

static bool StartsWithAscii(byte[] bytes, string text) =>
    bytes.Length >= text.Length &&
    Encoding.ASCII.GetString(bytes, 0, text.Length).Equals(text, StringComparison.OrdinalIgnoreCase);

static bool HasBinarySignature(string path, params byte[] signature)
{
    try
    {
        using var fs = File.OpenRead(path);
        var buffer = new byte[signature.Length];
        int read = fs.Read(buffer, 0, buffer.Length);
        return read == buffer.Length && buffer.SequenceEqual(signature);
    }
    catch
    {
        return false;
    }
}

static async Task<ToolResult> RunToolAsync(string tool, string workDir, params string[] args)
{
    string? exe = FindTool(tool);
    if (exe is null)
        return new ToolResult(false, null, $"tool not found: {tool}", 0);

    var psi = new ProcessStartInfo(exe)
    {
        WorkingDirectory = workDir,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true
    };
    foreach (string arg in args) psi.ArgumentList.Add(arg);

    using var process = Process.Start(psi);
    if (process is null)
        return new ToolResult(false, null, $"could not start {tool}", 0);

    process.StandardInput.Close();
    Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
    Task<string> stderrTask = process.StandardError.ReadToEndAsync();

    if (!process.WaitForExit(600_000))
    {
        try { process.Kill(entireProcessTree: true); } catch { }
        process.WaitForExit();
        string output = await stdoutTask + " " + await stderrTask;
        return new ToolResult(false, process.ExitCode, $"{tool} timed out after 10 minutes: {NormalizeReason(output)}", 0);
    }

    string stdout = await stdoutTask;
    string stderr = await stderrTask;
    string detail = NormalizeReason(stdout + " " + stderr);
    int extracted = CountFiles(workDir);
    if (process.ExitCode != 0)
        return new ToolResult(false, process.ExitCode, $"{tool} failed (exit {process.ExitCode}): {detail}", extracted);

    return new ToolResult(true, process.ExitCode, "", extracted);
}

static async Task<ToolToFileResult> RunToolToFileAsync(string tool, string outputPath, string workDir, params string[] args)
{
    string? exe = FindTool(tool);
    if (exe is null)
        return new ToolToFileResult(false, null, $"tool not found: {tool}");

    var psi = new ProcessStartInfo(exe)
    {
        WorkingDirectory = workDir,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true
    };
    foreach (string arg in args) psi.ArgumentList.Add(arg);

    using var process = Process.Start(psi);
    if (process is null)
        return new ToolToFileResult(false, null, $"could not start {tool}");

    using var output = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
    process.StandardInput.Close();
    Task copyTask = process.StandardOutput.BaseStream.CopyToAsync(output);
    Task<string> stderrTask = process.StandardError.ReadToEndAsync();

    if (!process.WaitForExit(600_000))
    {
        try { process.Kill(entireProcessTree: true); } catch { }
        process.WaitForExit();
        await copyTask;
        string stderr = await stderrTask;
        return new ToolToFileResult(false, process.ExitCode,
            $"{tool} timed out after 10 minutes: {NormalizeReason(stderr)}");
    }

    await copyTask;
    await output.FlushAsync();
    string errorText = await stderrTask;
    if (process.ExitCode != 0)
        return new ToolToFileResult(false, process.ExitCode,
            $"{tool} failed (exit {process.ExitCode}): {NormalizeReason(errorText)}");

    return new ToolToFileResult(true, process.ExitCode, "");
}

static string? FindTool(string name)
{
    string pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
    foreach (string dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
    {
        foreach (string candidate in new[] { name, name + ".exe" })
        {
            string full = Path.Combine(dir, candidate);
            if (File.Exists(full)) return full;
        }
    }
    return null;
}

static int CountFiles(string dir)
{
    try { return Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Length; }
    catch { return -1; }
}

static long FileSize(string path)
{
    try { return new FileInfo(path).Length; }
    catch { return -1; }
}

static string Describe(Exception ex)
{
    var messages = new List<string>();
    for (Exception? current = ex; current is not null; current = current.InnerException)
    {
        string message = current.Message.Trim();
        if (!string.IsNullOrEmpty(message) && !messages.Contains(message)) messages.Add(message);
    }
    return NormalizeReason(string.Join(" | ", messages));
}

static string NormalizeReason(string text)
{
    string normalized = text.Replace("\r", " ").Replace("\n", " ");
    while (normalized.Contains("  ", StringComparison.Ordinal))
        normalized = normalized.Replace("  ", " ", StringComparison.Ordinal);
    normalized = normalized.Trim();
    return normalized.Length <= 2000 ? normalized : normalized[..2000] + "...";
}

static string CategorizeReason(string reason)
{
    string s = NormalizeReason(reason).ToLowerInvariant();
    if (s.Contains("depth limit", StringComparison.Ordinal)) return "depth-limit";
    if (s.Contains("password", StringComparison.Ordinal) || s.Contains("encrypted", StringComparison.Ordinal))
        return "encrypted-or-password";
    if (s.Contains("no space left", StringComparison.Ordinal) || s.Contains("disk full", StringComparison.Ordinal))
        return "temp-disk-full";
    if (s.Contains("tool not found", StringComparison.Ordinal) || s.Contains("could not start", StringComparison.Ordinal)
        || s.Contains("requires 'lha'", StringComparison.Ordinal) || s.Contains("requires 'arj'", StringComparison.Ordinal))
        return "missing-tool";
    if (s.Contains("timed out", StringComparison.Ordinal) || s.Contains("timeout", StringComparison.Ordinal))
        return "timeout";
    if (s.Contains("crc", StringComparison.Ordinal) || s.Contains("checksum", StringComparison.Ordinal)
        || s.Contains("corrupt", StringComparison.Ordinal) || s.Contains("damaged", StringComparison.Ordinal)
        || s.Contains("truncated", StringComparison.Ordinal) || s.Contains("unexpected end", StringComparison.Ordinal)
        || s.Contains("data error", StringComparison.Ordinal) || s.Contains("header error", StringComparison.Ordinal)
        || s.Contains("badzipfile", StringComparison.Ordinal))
        return "corrupt-or-truncated";
    if (s.Contains("unsupported", StringComparison.Ordinal) || s.Contains("unknown method", StringComparison.Ordinal)
        || s.Contains("cannot open", StringComparison.Ordinal) || s.Contains("not a zip", StringComparison.Ordinal)
        || s.Contains("invalid zip", StringComparison.Ordinal) || s.Contains("not a rar", StringComparison.Ordinal)
        || s.Contains("not a lha", StringComparison.Ordinal) || s.Contains("wrong signature", StringComparison.Ordinal)
        || s.Contains("unrecognized", StringComparison.Ordinal))
        return "unsupported-format-or-method";
    if (s.Contains("permission", StringComparison.Ordinal) || s.Contains("access denied", StringComparison.Ordinal))
        return "permission";
    if (s.Contains("path", StringComparison.Ordinal) || s.Contains("directory name", StringComparison.Ordinal)
        || s.Contains("invalid character", StringComparison.Ordinal))
        return "invalid-path";
    return "other";
}

static void IncrementCategory(State state, string category)
{
    lock (state.ReasonCounts)
        state.ReasonCounts[category] = state.ReasonCounts.GetValueOrDefault(category) + 1;
}

static void IncrementHandler(State state, string handler)
{
    lock (state.HandlerCounts)
        state.HandlerCounts[handler] = state.HandlerCounts.GetValueOrDefault(handler) + 1;
}

static void MaybeReportProgress(State state)
{
    long attempts = state.ArchivesOk + state.ArchivesFailed + state.DepthLimit + state.SkippedCandidates;
    if (attempts - state.LastProgressAttempts < 1000 &&
        state.Stopwatch.Elapsed - state.LastProgressTime < TimeSpan.FromSeconds(30)) return;

    state.LastProgressAttempts = attempts;
    state.LastProgressTime = state.Stopwatch.Elapsed;
    Console.Error.WriteLine(
        $"progress: {state.Stopwatch.Elapsed:hh\\:mm\\:ss} attempts={attempts} " +
        $"ok={state.ArchivesOk} failed={state.ArchivesFailed} depth={state.DepthLimit} " +
        $"skipped={state.SkippedCandidates} nested={state.NestedArchives}");
}

static void RecordRow(State state, string sourcePath, string displayPath, string kind, int depth,
    string status, string category, string reason, string handler, int? exitCode, long size,
    int? extractedFiles, long durationMs)
{
    state.Output.Write(Csv(sourcePath));
    state.Output.Write(',');
    state.Output.Write(Csv(displayPath));
    state.Output.Write(',');
    state.Output.Write(Csv(displayPath));
    state.Output.Write(',');
    state.Output.Write(Csv(kind));
    state.Output.Write(',');
    state.Output.Write(depth.ToString(CultureInfo.InvariantCulture));
    state.Output.Write(',');
    state.Output.Write(Csv(status));
    state.Output.Write(',');
    state.Output.Write(Csv(category));
    state.Output.Write(',');
    state.Output.Write(Csv(NormalizeReason(reason)));
    state.Output.Write(',');
    state.Output.Write(Csv(handler));
    state.Output.Write(',');
    state.Output.Write(exitCode?.ToString(CultureInfo.InvariantCulture) ?? "");
    state.Output.Write(',');
    state.Output.Write(size.ToString(CultureInfo.InvariantCulture));
    state.Output.Write(',');
    state.Output.Write(extractedFiles?.ToString(CultureInfo.InvariantCulture) ?? "");
    state.Output.Write(',');
    state.Output.Write(durationMs.ToString(CultureInfo.InvariantCulture));
    state.Output.WriteLine();
}

static void SaveFailedArchive(State state, string sourcePath, string displayPath, string status,
    string category, string reason, string kind)
{
    if (state.FailedDir is null || state.Manifest is null) return;

    string subDir = Path.Combine(state.FailedDir, status);
    string dest = Path.Combine(subDir, SafeFileName(displayPath));
    try
    {
        Directory.CreateDirectory(subDir);
        File.Copy(sourcePath, dest, overwrite: true);
        state.SavedCount++;

        lock (state.Manifest)
        {
            state.Manifest.Write(Csv(dest));
            state.Manifest.Write(',');
            state.Manifest.Write(Csv(displayPath));
            state.Manifest.Write(',');
            state.Manifest.Write(Csv(status));
            state.Manifest.Write(',');
            state.Manifest.Write(Csv(category));
            state.Manifest.Write(',');
            state.Manifest.Write(Csv(reason));
            state.Manifest.Write(',');
            state.Manifest.Write(Csv(kind));
            state.Manifest.Write(',');
            state.Manifest.Write(Csv(sourcePath));
            state.Manifest.WriteLine();
            state.Manifest.Flush();
        }
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"could not save failed archive {displayPath}: {Describe(ex)}");
    }
}

static string SafeFileName(string displayPath)
{
    string normalized = displayPath.Replace('\\', '/').Replace("!/", "__");
    var chars = normalized.Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or ' ' ? c : '_').ToArray();
    string name = new string(chars).Trim().Trim('.');
    if (name.Length > 160) name = name[..160];
    string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(displayPath)))[..12].ToLowerInvariant();
    string ext = Path.GetExtension(normalized);
    if (string.IsNullOrEmpty(ext) || ext.Length > 12) ext = ".bin";
    return name + "-" + hash + ext;
}

static string Csv(string? value)
{
    if (string.IsNullOrEmpty(value)) return "";
    if (value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0) return value;
    return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}

static void WriteSummary(string path, State state)
{
    using var writer = new StreamWriter(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    writer.WriteLine("ARCHIVE AUDIT SUMMARY");
    writer.WriteLine($"source: {state.SourceRoot}");
    writer.WriteLine($"max-depth: {state.MaxDepth}");
    writer.WriteLine($"elapsed: {state.Stopwatch.Elapsed:hh\\:mm\\:ss}");
    writer.WriteLine($"archives ok: {state.ArchivesOk}");
    writer.WriteLine($"archives failed: {state.ArchivesFailed}");
    writer.WriteLine($"depth-limit: {state.DepthLimit}");
    writer.WriteLine($"skipped candidates: {state.SkippedCandidates}");
    writer.WriteLine($"directory errors: {state.DirectoryErrors}");
    writer.WriteLine($"nested archives: {state.NestedArchives}");
    writer.WriteLine($"saved failed archives: {state.SavedCount}");
    if (!string.IsNullOrEmpty(state.FailedDir)) writer.WriteLine($"failed archive dir: {state.FailedDir}");
    writer.WriteLine();

    writer.WriteLine("reason counts:");
    foreach (var pair in state.ReasonCounts.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        writer.WriteLine($"  {pair.Key}: {pair.Value}");

    writer.WriteLine();
    writer.WriteLine("handler counts (successful extractions):");
    foreach (var pair in state.HandlerCounts.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        writer.WriteLine($"  {pair.Key}: {pair.Value}");
}

internal sealed class State
{
    public TextWriter Output { get; set; } = TextWriter.Null;
    public required string SourceRoot { get; init; }
    public required string TempRoot { get; init; }
    public required int MaxDepth { get; init; }
    public required Stopwatch Stopwatch { get; init; }
    public string? FailedDir { get; init; }
    public TextWriter? Manifest { get; init; }

    public int ArchiveCounter { get; set; }
    public long ArchivesOk { get; set; }
    public long ArchivesFailed { get; set; }
    public long DepthLimit { get; set; }
    public long SkippedCandidates { get; set; }
    public long DirectoryErrors { get; set; }
    public long NestedArchives { get; set; }
    public long SavedCount { get; set; }
    public long LastProgressAttempts { get; set; }
    public TimeSpan LastProgressTime { get; set; }
    public Dictionary<string, long> ReasonCounts { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, long> HandlerCounts { get; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed record ExtractionResult(bool Ok, string Handler, string Category, string Reason, int? ExitCode, int ExtractedFiles);

internal sealed record ToolResult(bool Ok, int? ExitCode, string Reason, int ExtractedFiles);

internal sealed record ToolToFileResult(bool Ok, int? ExitCode, string Reason);
