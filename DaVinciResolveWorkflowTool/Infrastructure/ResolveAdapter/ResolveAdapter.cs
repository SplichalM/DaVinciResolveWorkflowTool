using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

namespace DaVinciResolveWorkflowTool.Infrastructure.ResolveAdapter;

public sealed record ResolveLibrarySwitch(string Current, string Required);
internal sealed record ResolveWorkingPaths(string? Cache, string? Gallery, string? Proxy, string? Optimized, bool ProxyKnown)
{
    internal ResolveWorkingPaths WithVerifiedDatabaseFallback(string sourceDatabase, ResolveSnapshotSourceProof? proof, CancellationToken token)
    {
        if (!string.IsNullOrWhiteSpace(Cache) && !string.IsNullOrWhiteSpace(Gallery) &&
            !string.IsNullOrWhiteSpace(Proxy)) return this;
        var expected = ArchiveMoveSafety.SnapshotDatabaseHash(sourceDatabase, proof)
            ?? throw new IOException("Cannot verify the saved project database for working folder fallback.");
        var paths = ProjectSnapshot.Read(sourceDatabase, token, ProjectSetup.TryReadPaths, expectedSha256: expected)
            ?? throw new IOException("Could not read the saved project working folders.");
        token.ThrowIfCancellationRequested();
        static string? Prefer(string? api, string? saved) => string.IsNullOrWhiteSpace(api) ? saved : api;
        return this with { Cache = Prefer(Cache, paths.Cache), Gallery = Prefer(Gallery, paths.Gallery),
            Proxy = Prefer(Proxy, paths.Proxy), ProxyKnown = true };
    }

    internal ProjectArchiverDataModel Apply(ProjectArchiverDataModel project, bool includeProxy)
    {
        if (!Path.IsPathFullyQualified(Cache ?? "") || !Path.IsPathFullyQualified(Gallery ?? "") ||
            (Proxy != null && !Path.IsPathFullyQualified(Proxy)) ||
            (Optimized != null && !Path.IsPathFullyQualified(Optimized)))
            throw new IOException("Resolve did not expose verified absolute working folder paths.");
        if (includeProxy && !ProxyKnown && !string.IsNullOrEmpty(project.OfflineProxyPath))
            throw new IOException("Resolve did not expose the configured proxy working folder. Refresh or check Project Settings.");
        // Never reuse a stale offline path as an execution source.
        return project with { OfflineCachePath = Cache, OfflineGalleryPath = Gallery,
            OfflineProxyPath = Proxy, OfflineOptimizedPath = Optimized };
    }
}
internal sealed record ResolveClipBinding(string? Id, string[] Bin, string Name, string Source, string Proxy, string[] Attributes);
internal sealed record ResolveFusionBinding(string Key, string Source);
internal sealed record ResolveSnapshotSourceProof(string? BeforeExport, string? AfterExport, string? AfterClose);
internal sealed record ResolveSnapshot(string[] Media, string[] Proxies, ResolveClipBinding[]? ClipBindings = null,
    ResolveWorkingPaths? WorkingPaths = null, ResolveFusionBinding[]? FusionBindings = null, string[]? DependencyWarnings = null,
    string[]? SupplementalFiles = null, ResolveSnapshotSourceProof? SourceProof = null)
{
    internal ProjectArchiverDataModel ApplyWorkingPaths(ProjectArchiverDataModel project, bool includeProxy, bool required) =>
        WorkingPaths != null ? WorkingPaths.Apply(project, includeProxy) :
        required ? throw new IOException("Resolve did not return current project working folders.") : project;
}
internal interface IArchiveResolve
{
    Task<ResolveSnapshot> SnapshotAsync(string name, string id, string snapshot, CancellationToken token);
    Task<string?> RelinkAsync(string name, string id, string resolveName, string snapshot, string output,
        string cache, string proxy, string optimized, string gallery, Dictionary<string, string> media, Dictionary<string, string> proxies,
        bool includeProxy, ResolveClipBinding[]? clipBindings, ResolveFusionBinding[]? fusionBindings, Dictionary<string, string> fusion, Dictionary<string, string> manualMedia, Action? manualStarted, CancellationToken token);
    Task RemoveIsolatedAsync(string name, string id, string scratch, string? expectedDatabaseHash, CancellationToken token);
    Task CloseForMoveAsync(CancellationToken token) => Task.CompletedTask;
}

public sealed class ResolveAdapter : IArchiveResolve
{
    private readonly string libraryPath;
    private readonly Dictionary<string, string> sourceFolders;
    private Dictionary<string, string>? expectedDatabase;
    private readonly Dictionary<string, ResolveWorkingPaths> expectedWorkingPaths = new(StringComparer.Ordinal);
    public ResolveAdapter(string library, IEnumerable<ProjectArchiverDataModel> projects)
    {
        if (!Path.IsPathFullyQualified(library)) throw new IOException("Set the Resolve Project Files Folder first.");
        libraryPath = Path.GetFullPath(library);
        sourceFolders = projects.ToDictionary(p => p.Id, p => p.ProjectFileFolder, StringComparer.Ordinal);
    }
    private string SourceFolder(string id) => sourceFolders.TryGetValue(id, out var folder) ? folder :
        throw new IOException("The Resolve project's source folder is unknown.");
    private sealed record Response(bool Success, string? Error, string[]? Media, string[]? Proxies,
        ResolveClipBinding[]? ClipBindings, string? Warning, Dictionary<string, string>? Database,
        bool SwitchRequired = false, string? CurrentDatabaseName = null, ResolveWorkingPaths? WorkingPaths = null,
        ResolveFusionBinding[]? FusionBindings = null, string[]? DependencyWarnings = null, string[]? SupplementalFiles = null,
        ResolveSnapshotSourceProof? SourceProof = null);

    internal async Task<bool> PrepareArchiveLibraryAsync(Func<ResolveLibrarySwitch, Task<bool>>? confirm, CancellationToken token)
    {
        var status = await RunAsync(new { Action = "check_library", LibraryPath = libraryPath, ExpectedDatabase = expectedDatabase }, token);
        RequireDatabase(status);
        return await ConfirmAndPrepareLibraryAsync(
            status.SwitchRequired ? new ResolveLibrarySwitch(status.CurrentDatabaseName ?? "Unknown", expectedDatabase!["DbName"]) : null,
            confirm, async allowSwitch =>
            {
                var response = await RunAsync(new { Action = "prepare_library", LibraryPath = libraryPath,
                    ExpectedDatabase = expectedDatabase, AllowSwitch = allowSwitch }, token);
                RequireDatabase(response);
            }, token);
    }

    internal static async Task<bool> ConfirmAndPrepareLibraryAsync(ResolveLibrarySwitch? change,
        Func<ResolveLibrarySwitch, Task<bool>>? confirm, Func<bool, Task> prepare, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (change != null && (confirm == null || !await confirm(change))) return false;
        token.ThrowIfCancellationRequested();
        await prepare(change != null);
        return true;
    }
    async Task<ResolveSnapshot> IArchiveResolve.SnapshotAsync(string name, string id, string snapshot, CancellationToken token)
    {
        var result = await RunAsync(new { Action = "snapshot", SourceName = name, Id = id, Snapshot = snapshot,
            LibraryPath = libraryPath, SourceFolder = SourceFolder(id), ExpectedDatabase = expectedDatabase }, token);
        RequireDatabase(result);
        var workingPaths = result.WorkingPaths ?? throw new IOException("Resolve did not return working folders.");
        // Preserve the actual API values for the later native safety recheck. The fallback
        // is used only for planning/copying, never as proof that an API setter exists.
        expectedWorkingPaths.Add(id, workingPaths);
        workingPaths = workingPaths.WithVerifiedDatabaseFallback(Path.Combine(SourceFolder(id), "Project.db"), result.SourceProof, token);
        return new(result.Media ?? throw new IOException("Resolve did not list media."),
            result.Proxies ?? throw new IOException("Resolve did not list proxy media."),
            result.ClipBindings ?? throw new IOException("Resolve did not list per-clip media bindings."), workingPaths,
            result.FusionBindings ?? throw new IOException("Resolve did not scan Fusion dependencies."),
            result.DependencyWarnings ?? throw new IOException("Resolve did not report dependency limitations."),
            result.SupplementalFiles ?? throw new IOException("Resolve did not scan supplemental files."), result.SourceProof);
    }
    async Task<string?> IArchiveResolve.RelinkAsync(string name, string id, string resolveName, string snapshot, string output,
        string cache, string proxy, string optimized, string gallery, Dictionary<string, string> media, Dictionary<string, string> proxies,
        bool includeProxy, ResolveClipBinding[]? clipBindings, ResolveFusionBinding[]? fusionBindings, Dictionary<string, string> fusion, Dictionary<string, string> manualMedia, Action? manualStarted, CancellationToken token)
    {
        var result = await RunAsync(new { Action = "relink", SourceName = name, Id = id, ResolveName = resolveName, Snapshot = snapshot,
            Output = output, CacheFolder = cache, ProxyFolder = proxy, OptimizedFolder = optimized, GalleryFolder = gallery, Media = media,
            Proxies = proxies, IncludeProxy = includeProxy, ClipBindings = clipBindings ?? throw new IOException("Original clip identities are unavailable."),
            FusionBindings = fusionBindings ?? throw new IOException("Original Fusion dependencies are unavailable."), Fusion = fusion, ManualMedia = manualMedia,
            LibraryPath = libraryPath, SourceFolder = SourceFolder(id), ExpectedDatabase = expectedDatabase }, token, manualStarted);
        RequireDatabase(result);
        return result.Warning;
    }
    async Task IArchiveResolve.RemoveIsolatedAsync(string name, string id, string scratch, string? expectedDatabaseHash, CancellationToken token) =>
        RequireDatabase(await RunAsync(new { Action = "remove_isolated", SourceName = name, Id = id, Scratch = scratch, ExpectedDatabaseHash = expectedDatabaseHash,
            ExpectedWorkingPaths = expectedWorkingPaths.TryGetValue(id, out var working) ? working :
                throw new IOException("Original working settings have not been verified."),
            LibraryPath = libraryPath, SourceFolder = SourceFolder(id), ExpectedDatabase = expectedDatabase }, token));

    Task IArchiveResolve.CloseForMoveAsync(CancellationToken token) => CloseResolveForMoveAsync(token);

    internal static async Task CloseResolveForMoveAsync(CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new IOException("Resolve shutdown for Move is only verified on Windows.");
        var session = Process.GetCurrentProcess().SessionId;
        var processes = Process.GetProcessesByName("Resolve");
        try
        {
            foreach (var process in processes)
            {
                token.ThrowIfCancellationRequested();
                if (process.HasExited) continue;
                if (process.SessionId != session) throw new IOException("Another Resolve session is running; original files retained.");
                // The user saved work before Move; request an ordinary application exit, never Kill().
                if (!process.CloseMainWindow() && !process.HasExited)
                    throw new IOException("Resolve could not be closed safely. Close Resolve, then Continue.");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                try { await process.WaitForExitAsync(timeout.Token); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                { throw new IOException("Resolve is still running. Close it, then Continue."); }
            }
        }
        finally { foreach (var process in processes) process.Dispose(); }
        var remaining = Process.GetProcessesByName("Resolve");
        try { if (remaining.Any(p => !p.HasExited)) throw new IOException("Resolve restarted during Move. Original files retained."); }
        finally { foreach (var process in remaining) process.Dispose(); }
    }

    private void RequireDatabase(Response response)
    {
        var database = response.Database ?? throw new IOException("The Resolve library identity could not be verified.");
        if (expectedDatabase != null && (database.Count != expectedDatabase.Count ||
            database.Any(p => !expectedDatabase.TryGetValue(p.Key, out var value) || value != p.Value)))
            throw new IOException("The Resolve project library changed during archiving.");
        expectedDatabase ??= database;
    }

    private static string WindowsScriptLibrary()
    {
        const string relative = @"Program Files\Blackmagic Design\DaVinci Resolve\fusionscript.dll";
        var standard = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Blackmagic Design", "DaVinci Resolve", "fusionscript.dll");
        foreach (var process in Process.GetProcessesByName("Resolve"))
        {
            using (process)
            {
                try
                {
                    if (process.MainModule?.FileName is string executable &&
                        Path.GetDirectoryName(executable) is string directory &&
                        File.Exists(Path.Combine(directory, "fusionscript.dll")))
                        return Path.Combine(directory, "fusionscript.dll");
                }
                catch (System.ComponentModel.Win32Exception) { }
                catch (InvalidOperationException) { }
            }
        }
        if (File.Exists(standard)) return standard;
        return DriveInfo.GetDrives().Where(d => d.IsReady).Select(d => Path.Combine(d.RootDirectory.FullName, relative))
            .FirstOrDefault(File.Exists) ?? standard;
    }

    private static async Task<string> ReadOutputAsync(StreamReader reader, Action? manualStarted, CancellationToken token)
    {
        var output = new StringBuilder();
        bool reported = false;
        while (await reader.ReadLineAsync(token) is string line)
        {
            if (line == "ARCHIVE_PROGRESS:ManualRelink" && !reported)
            {
                reported = true;
                manualStarted?.Invoke();
            }
            output.AppendLine(line);
        }
        return output.ToString();
    }

    private static async Task<Response> RunAsync(object request, CancellationToken token, Action? manualStarted = null)
    {
        token.ThrowIfCancellationRequested();
        var script = Path.Combine(AppContext.BaseDirectory, "ResolveArchive.py");
        if (!File.Exists(script)) throw new IOException("Resolve integration script is missing.");
        var python = Environment.GetEnvironmentVariable("DAVINCI_RESOLVE_PYTHON");
        var info = new ProcessStartInfo(python ?? (OperatingSystem.IsWindows() ? "py" : "python3"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false)
        };
        if (python == null && OperatingSystem.IsWindows()) info.ArgumentList.Add("-3");
        info.ArgumentList.Add(script);
        var api = Environment.GetEnvironmentVariable("RESOLVE_SCRIPT_API") ?? (OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "Blackmagic Design", "DaVinci Resolve", "Support", "Developer", "Scripting")
            : OperatingSystem.IsMacOS() ? "/Library/Application Support/Blackmagic Design/DaVinci Resolve/Developer/Scripting"
            : "/opt/resolve/Developer/Scripting");
        var library = Environment.GetEnvironmentVariable("RESOLVE_SCRIPT_LIB") ?? (OperatingSystem.IsWindows()
            ? WindowsScriptLibrary()
            : OperatingSystem.IsMacOS() ? "/Applications/DaVinci Resolve/DaVinci Resolve.app/Contents/Libraries/Fusion/fusionscript.so"
            : "/opt/resolve/libs/Fusion/fusionscript.so");
        info.Environment["RESOLVE_SCRIPT_API"] = api;
        info.Environment["RESOLVE_SCRIPT_LIB"] = library;
        info.Environment["PYTHONPATH"] = Path.Combine(api, "Modules") + Path.PathSeparator + (Environment.GetEnvironmentVariable("PYTHONPATH") ?? "");
        info.Environment["PYTHONIOENCODING"] = "utf-8";
        var executable = Path.Combine(AppContext.BaseDirectory, "DaVinciResolveWorkflowTool" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        var reader = File.Exists(executable) ? new[] { executable } : new[] { "dotnet", typeof(ResolveAdapter).Assembly.Location };
        info.Environment["WORKFLOW_TOOL_PATH_READER"] = JsonSerializer.Serialize(reader);
        var (output, error) = await RunProcessAsync(info, JsonSerializer.Serialize(request), token, manualStarted, TimeSpan.FromMinutes(15));
        var line = output.Split('\n').LastOrDefault(s => s.StartsWith("ARCHIVE_RESULT:", StringComparison.Ordinal));
        if (line == null) throw new IOException("Resolve scripting failed: " + error.Trim());
        var response = JsonSerializer.Deserialize<Response>(line["ARCHIVE_RESULT:".Length..].Trim());
        if (response?.Success != true) throw new IOException(response?.Error ?? "Invalid Resolve response.");
        return response;
    }

    internal static async Task<(string Output, string Error)> RunProcessAsync(ProcessStartInfo info, string request,
        CancellationToken cancellation, Action? manualStarted, TimeSpan limit)
    {
        // User cancellation is checked before invoking Resolve, never by killing an active native request.
        // The caller records the response/cleanup receipts, then observes the request at the next boundary.
        cancellation.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new IOException("Python could not start.");
        using var timeout = new CancellationTokenSource(limit);
        try
        {
            var stdout = ReadOutputAsync(process.StandardOutput, manualStarted, timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.StandardInput.WriteLineAsync(request.AsMemory(), timeout.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            return (await stdout, await stderr);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            // Only the watchdog stops our helper; Resolve itself is never terminated. A timed-out
            // native result is unknown, even if the Python subprocess has now exited.
            if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); }
            throw new IOException("Resolve scripting timed out. Native results are unverified; inspect recovery before retrying.");
        }
    }
}
