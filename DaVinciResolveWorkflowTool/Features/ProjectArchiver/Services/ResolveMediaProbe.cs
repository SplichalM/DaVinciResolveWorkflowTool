using System;
using System.Diagnostics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

internal static class ResolveMediaProbe
{
    // Connects only to the existing instance. No project/library opening or saving.
    private const string Script = """
import sys, os, json
api = os.environ.get('RESOLVE_SCRIPT_API', '')
if not api and os.name == 'nt':
    api = os.path.join(os.environ.get('PROGRAMDATA', r'C:\ProgramData'), 'Blackmagic Design', 'DaVinci Resolve', 'Support', 'Developer', 'Scripting')
if api: sys.path.insert(0, os.path.join(api, 'Modules'))
import DaVinciResolveScript as dvr
r = dvr.scriptapp('Resolve')
if not r: sys.exit(1)
m = r.GetProjectManager()
p = m.GetCurrentProject()
if not p: sys.exit(1)
pid, name, db = p.GetUniqueId(), p.GetName(), m.GetCurrentDatabase()
if pid.replace('-', '').strip('{}').lower() != sys.argv[1].replace('-', '').strip('{}').lower() or name != sys.argv[2]: sys.exit(1)
paths, complete, count = set(), True, 0
stack = [p.GetMediaPool().GetRootFolder()]
while stack:
    f = stack.pop()
    clips, children = f.GetClipList(), f.GetSubFolderList()
    if not isinstance(clips, list) or not isinstance(children, list): sys.exit(1)
    stack.extend(children)
    for c in clips:
        count += 1
        if count > 20000: sys.exit(1)
        props = c.GetClipProperty()
        if not isinstance(props, dict): complete = False; continue
        if not props.get('File Path'): continue
        path = props.get('Proxy Media Path')
        status = props.get('Proxy')
        if path: paths.add(path)
        elif status != 'None': complete = False
q = m.GetCurrentProject()
if not q or q.GetUniqueId() != pid or m.GetCurrentDatabase() != db: sys.exit(1)
value = {'ProjectId':pid, 'Name':name, 'CacheRoot':p.GetSetting('perfCacheClipsLocation'), 'ProxyPaths':sorted(paths), 'ProxyComplete':complete}
output = json.dumps(value)
if len(output) > 2000000: sys.exit(1)
print(output)
""";
    internal static async Task<RuntimeMedia?> ReadAsync(string id, string name, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo(OperatingSystem.IsWindows() ? "py" : "python3")
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        if (OperatingSystem.IsWindows()) process.StartInfo.ArgumentList.Add("-3");
        process.StartInfo.ArgumentList.Add("-c"); process.StartInfo.ArgumentList.Add(Script);
        process.StartInfo.ArgumentList.Add(id); process.StartInfo.ArgumentList.Add(name);
        try
        {
            process.Start();
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var json = await output; await error;
            return process.ExitCode == 0 && json.Length <= 2000000 ? JsonSerializer.Deserialize<RuntimeMedia>(json) : null;
        }
        catch (OperationCanceledException) { if (token.IsCancellationRequested) throw; return null; }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or JsonException or System.IO.IOException) { return null; }
        finally { try { if (!process.HasExited) process.Kill(); } catch (InvalidOperationException) { } }
    }
}
