"""Local DaVinci Resolve Studio bridge. JSON request/response, no shell commands."""
import json
import os
import re
import sys
import uuid
from collections import defaultdict

def require(value, message):
    if not value:
        raise RuntimeError(message)
    return value

def norm(path):
    return os.path.normcase(os.path.normpath(path))

def identity(project):
    return str(project.GetUniqueId()).replace("-", "").strip("{}").lower()

def wanted(request):
    return request["Id"].replace("-", "").strip("{}").lower()

def frames(path):
    if not path or not os.path.isabs(path):
        raise RuntimeError("Media has no absolute source path: " + str(path))
    match = re.fullmatch(r"(.*)\[(\d{1,8})-(\d{1,8})\](\.[^/\\]+)", path)
    if not match:
        if any(c in path for c in "[]%"):
            raise RuntimeError("Unsupported media sequence: " + path)
        return [norm(path)]
    prefix, first, last, ext = match.groups()
    if len(first) != len(last) or int(last) < int(first) or int(last) - int(first) > 100000:
        raise RuntimeError("Invalid media sequence: " + path)
    return [norm(prefix + str(i).zfill(len(first)) + ext) for i in range(int(first), int(last) + 1)]

def clips(project):
    pending = [require(project.GetMediaPool().GetRootFolder(), "Media Pool unavailable")]
    while pending:
        folder = pending.pop()
        pending.extend(folder.GetSubFolderList() or [])
        for clip in folder.GetClipList() or []:
            props = clip.GetClipProperty() or {}
            path = props.get("File Path", "")
            if path:
                yield clip, path, props.get("Proxy Media Path", "") or ""
            else:
                kind = str(props.get("Type", "")).lower()
                if not any(t in kind for t in ("timeline", "compound", "multicam", "fusion", "generator", "title", "adjustment", "nested")):
                    raise RuntimeError("Cannot verify source for Media Pool item: " + str(clip.GetName()))

def locate(pm, request):
    require(pm.GotoRootFolder(), "Could not open library root")
    pending = [()]
    matches = []
    while pending:
        route = pending.pop()
        require(pm.GotoRootFolder(), "Could not return to library root")
        for part in route:
            require(pm.OpenFolder(part), "Could not open project folder")
        if request["SourceName"] in (pm.GetProjectListInCurrentFolder() or []):
            matches.append(route)
        for folder in pm.GetFolderListInCurrentFolder() or []:
            pending.append(route + (folder,))
    require(len(matches) == 1, "Project name is missing or ambiguous in the currently connected Resolve library")
    require(pm.GotoRootFolder(), "Could not open library root")
    for part in matches[0]:
        require(pm.OpenFolder(part), "Could not open project folder")
    project = require(pm.LoadProject(request["SourceName"]), "Could not load original project")
    require(identity(project) == wanted(request), "Resolve project ID does not match the catalog; check the project library")
    return project

def check_current(pm, request, allow_source=False):
    current = pm.GetCurrentProject()
    if current and identity(current) == wanted(request) and not allow_source:
        raise RuntimeError("The original project was reopened during archiving; save and close it, then retry")
    if current and identity(current) != wanted(request):
        # A new empty project is harmless; do not close or overwrite another edit.
        if current.GetName() != "Untitled Project" or current.GetTimelineCount() != 0:
            raise RuntimeError("Save and close the currently open Resolve project, then retry")
        require(not list(clips(current)), "Close the currently open Resolve project")
    return current

def project_files(project):
    media, proxies = set(), set()
    for _, path, proxy in clips(project):
        media.update(frames(path))
        if proxy:
            proxies.update(frames(proxy))
    return sorted(media), sorted(proxies)

def mapped_path(source, mapping):
    entries = frames(source)
    targets = [mapping.get(norm(p)) for p in entries]
    require(all(targets), "No verified archive file for " + source)
    require(all(os.path.isfile(p) for p in targets), "Archive media is missing")
    if len(entries) == 1 and "[" not in source:
        return norm(targets[0])
    folder = os.path.dirname(targets[0])
    require(all(norm(os.path.dirname(p)) == norm(folder) for p in targets), "Sequence must remain in one directory")
    return norm(os.path.join(folder, os.path.basename(source)))

def path_map(request, key):
    return {norm(k): norm(v) for k, v in request[key].items()}

def update_settings(project, request):
    # The API names of working folder settings are exposed by GetSetting().
    settings = project.GetSetting() or {}
    for keys, target in [
        (("perfCacheClipsLocation", "cacheClipPath", "cacheFilesLocation", "cacheFileLocation"), request["CacheFolder"]),
        (("proxyMediaPath", "proxyMediaLocation", "proxyMediaFolder"), request["ProxyFolder"]),
        (("colorGalleryStillsLocation", "galleryStillsPath", "galleryStillLocation", "galleryStillsLocation"), request["GalleryFolder"])
    ]:
        key = next((name for name in settings if name.lower() in {k.lower() for k in keys}), None)
        if key:
            os.makedirs(target, exist_ok=True)
            require(project.SetSetting(key, target), "Could not update working folder: " + key)
            require(norm(project.GetSetting(key)) == norm(target), "Resolve did not retain the working folder: " + key)
            # Resolve may reset these settings when a DRP is imported.

def relink(pm, request):
    check_current(pm, request)
    require(pm.GotoRootFolder(), "Could not open Resolve library root")
    temp = "__ArchiveTransfer_" + uuid.uuid4().hex
    require(pm.CreateFolder(temp), "Could not create temporary Resolve folder")
    require(pm.OpenFolder(temp), "Could not open temporary Resolve folder")
    project = None
    verification = None
    try:
        # Import using the requested name only inside our private temporary folder.
        name = request["ResolveName"]
        require(pm.ImportProject(request["Snapshot"], name), "Could not import archive working copy")
        project = require(pm.LoadProject(name), "Could not load archive working copy")
        require(project.GetName() == name, "Resolve did not retain the requested project name")
        require(identity(project) != wanted(request), "Resolve did not create an independent project")
        media, proxy = path_map(request, "Media"), path_map(request, "Proxies")
        groups = defaultdict(list)
        expected = []
        original_proxy_links = {norm(k): v for k, v in request.get("ProxyLinks", {}).items()}
        for clip, source, source_proxy in clips(project):
            target = mapped_path(source, media)
            groups[os.path.dirname(target)].append(clip)
            source_proxy = original_proxy_links.get(norm(source), source_proxy)
            expected.append((clip, target, mapped_path(source_proxy, proxy) if source_proxy and request["IncludeProxy"] else None))
        for folder, items in groups.items():
            require(project.GetMediaPool().RelinkClips(items, folder), "Resolve could not relink all clips in " + folder)
        for clip, target, target_proxy in expected:
            require(norm(clip.GetClipProperty("File Path") or "") == target, "Relink verification failed for " + str(clip.GetName()))
            if target_proxy:
                require(clip.LinkProxyMedia(target_proxy), "Failed to link copied proxy")
                require(norm(clip.GetClipProperty("Proxy Media Path") or "") == target_proxy, "Proxy link verification failed")
            elif clip.GetClipProperty("Proxy Media Path"):
                require(clip.UnlinkProxyMedia(), "Failed to unlink excluded proxy")
        update_settings(project, request)
        require(pm.SaveProject(), "Could not save relinked project copy")
        require(pm.ExportProject(name, request["Output"], True), "Could not export relinked DRP")
        require(os.path.isfile(request["Output"]), "DRP export is missing")
        require(pm.CloseProject(project), "Could not close working copy")
        project = None
        check_name = "__Verified_" + uuid.uuid4().hex
        require(pm.ImportProject(request["Output"], check_name), "Could not reopen archived DRP")
        verification = require(pm.LoadProject(check_name), "Could not load verification project")
        # Resolve may reset cache/gallery working locations when importing a DRP.
        # The exported copy was configured before export; authoritative media and proxy links
        # must nevertheless survive the reopen. Generated data remains in the archive.
        actual, actual_proxies = project_files(verification)
        expected_media = {norm(v) for v in media.values()}
        expected_proxy = {norm(v) for v in proxy.values()}
        require(set(actual) == expected_media, "Reopened archive does not reference exactly the copied media")
        require(set(actual_proxies) == expected_proxy, "Reopened archive proxy paths do not match copied proxies")
        require(pm.CloseProject(verification), "Could not close verification project")
        verification = None
        return {"Success": True}
    finally:
        if verification:
            pm.CloseProject(verification)
        if project:
            pm.CloseProject(project)
        # Only the unique folder created by this operation may be removed.
        pm.GotoRootFolder()
        if temp in (pm.GetFolderListInCurrentFolder() or []):
            pm.DeleteFolder(temp)

def run(request):
    import DaVinciResolveScript as dvr
    resolve = require(dvr.scriptapp("Resolve"), "Start DaVinci Resolve Studio and enable Local external scripting in Preferences")
    pm = require(resolve.GetProjectManager(), "Resolve project manager unavailable")
    action = request["Action"]
    if action == "snapshot":
        current = check_current(pm, request, allow_source=True)
        project = current if current and identity(current) == wanted(request) else locate(pm, request)
        require(identity(project) == wanted(request), "Wrong Resolve project")
        # Save only the precisely selected project before exporting the source snapshot.
        require(pm.SaveProject(), "Could not save original project")
        media, proxies = project_files(project)
        proxy_links = {}
        for _, path, proxy in clips(project):
            if proxy:
                key = norm(path)
                require(key not in proxy_links or norm(proxy_links[key]) == norm(proxy), "Conflicting proxies for one source clip")
                proxy_links[key] = proxy
        require(pm.ExportProject(project.GetName(), request["Snapshot"], True), "Could not export original DRP")
        require(os.path.isfile(request["Snapshot"]), "Source DRP is missing")
        require(pm.CloseProject(project), "Could not close original project")
        return {"Success": True, "Media": media, "Proxies": proxies, "ProxyLinks": proxy_links}
    if action == "relink":
        return relink(pm, request)
    if action == "remove":
        check_current(pm, request)
        project = locate(pm, request)
        require(identity(project) == wanted(request), "Wrong Resolve project")
        require(pm.CloseProject(project), "Could not close original project")
        require(pm.DeleteProject(request["SourceName"]), "Resolve did not remove the original project")
        return {"Success": True}
    raise RuntimeError("Unknown request")

if __name__ == "__main__":
    try:
        result = run(json.load(sys.stdin))
    except Exception as exc:
        result = {"Success": False, "Error": str(exc)}
    print("ARCHIVE_RESULT:" + json.dumps(result, ensure_ascii=True), flush=True)
