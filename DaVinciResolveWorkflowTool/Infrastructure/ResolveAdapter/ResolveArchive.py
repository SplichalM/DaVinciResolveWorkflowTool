"""Local DaVinci Resolve Studio bridge. JSON request/response, no shell commands."""
import hashlib
import json
import os
import re
import sys
import uuid
import tempfile
from collections import defaultdict

def require(value, message):
    if not value:
        raise RuntimeError(message)
    return value

def norm(path):
    return os.path.normcase(os.path.normpath(path))

def verified_id(value):
    require(isinstance(value, str) and value.strip(), "Resolve project identity is missing")
    try:
        project_id = uuid.UUID(value)
    except (ValueError, AttributeError):
        raise RuntimeError("Resolve project identity is not a valid UUID")
    require(project_id.int != 0, "Resolve project identity is empty")
    return project_id.hex

def identity(project):
    return verified_id(project.GetUniqueId())

def wanted(request):
    return verified_id(request["Id"])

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

def verified_list(value, message):
    # [] is a successful empty result; None, False and other types are not inventories.
    require(isinstance(value, (list, tuple)) and all(item is not None and item is not False for item in value), message)
    return value

def clip_rows(project):
    pool = require(project.GetMediaPool(), "Media Pool unavailable")
    pending = [(require(pool.GetRootFolder(), "Media Pool root unavailable"), [])]
    while pending:
        folder, route = pending.pop()
        for child in verified_list(folder.GetSubFolderList(), "Could not read all Media Pool subfolders"):
            name = child.GetName()
            require(isinstance(name, str) and name, "Could not read Media Pool bin name")
            pending.append((child, route + [name]))
        for clip in verified_list(folder.GetClipList(), "Could not read all Media Pool clips"):
            props = clip.GetClipProperty()
            require(isinstance(props, dict) and props, "Could not read Media Pool clip properties")
            path = props.get("File Path", "")
            if path:
                require(isinstance(path, str), "Invalid Media Pool clip path")
                proxy = props.get("Proxy Media Path", "")
                require(isinstance(proxy, str), "Could not read the Media Pool proxy path")
                name = clip.GetName()
                require(isinstance(name, str) and name, "Could not read Media Pool clip name")
                get_id = getattr(clip, "GetUniqueId", None)
                raw_id = get_id() if callable(get_id) else None
                clip_id = raw_id if isinstance(raw_id, str) and raw_id.strip() and raw_id.lower() != "none" else None
                attrs = [str(props.get(k, "")) for k in ("Type", "Start", "End", "Frames", "Duration", "Start TC", "End TC", "Reel Name")]
                yield clip, {"Id": clip_id, "Bin": route, "Name": name, "Source": norm(path),
                             "Proxy": norm(proxy) if proxy else "", "Attributes": attrs}
            else:
                kind = str(props.get("Type", "")).lower()
                if not any(t in kind for t in ("timeline", "compound", "multicam", "fusion", "generator", "title", "adjustment", "nested")):
                    raise RuntimeError("Cannot verify source for Media Pool item: " + str(clip.GetName()))

def clips(project):
    # Existing isolation callers only need the underlying object and media paths.
    for clip, binding in clip_rows(project):
        yield clip, binding["Source"], binding["Proxy"]

def binding_key(binding):
    return (tuple(binding["Bin"]), binding["Name"], norm(binding["Source"]), tuple(binding["Attributes"]))

def binding_proxy(binding):
    return norm(binding["Proxy"]) if binding["Proxy"] else ""

def match_clip_bindings(expected, rows, verify_proxy=False):
    """Match each occurrence; use stable item IDs first, then unambiguous bin/clip metadata."""
    old, new = defaultdict(list), defaultdict(list)
    old_ids = {b["Id"]: binding_key(b) for b in expected if b["Id"]}
    new_ids = {b["Id"]: binding_key(b) for _, b in rows if b["Id"]}
    require(len(old_ids) == sum(bool(b["Id"]) for b in expected) and
            len(new_ids) == sum(bool(b["Id"]) for _, b in rows), "Duplicate Media Pool item identity")
    require(all(old_ids[item] == new_ids[item] for item in old_ids.keys() & new_ids.keys()),
            "A preserved Media Pool item ID changed bin, clip name or path")
    for binding in expected:
        old[binding_key(binding)].append(binding)
    for clip, binding in rows:
        new[binding_key(binding)].append((clip, binding))
    require(old.keys() == new.keys(), "Media Pool bin, clip name or source inventory changed")
    result = []
    for key, originals in old.items():
        current = new[key]
        require(len(originals) == len(current), "Media Pool clip occurrence count changed")
        ids = [b["Id"] for b in originals if b["Id"]]
        actual_ids = [b["Id"] for _, b in current if b["Id"]]
        require(len(ids) == len(set(ids)) and len(actual_ids) == len(set(actual_ids)),
                "Duplicate Media Pool item identity")
        remaining = list(current)
        unmatched = []
        def pair(binding, row):
            if verify_proxy:
                require(binding_proxy(binding) == binding_proxy(row[1]),
                        "Proxy binding changed for clip: " + binding["Name"])
            result.append((binding, row[0], row[1]))
        for binding in originals:
            hit = next((r for r in remaining if binding["Id"] and r[1]["Id"] == binding["Id"]), None)
            if hit is None:
                unmatched.append(binding)
            else:
                remaining.remove(hit)
                pair(binding, hit)
        # Import can regenerate clip IDs. The structural descriptor is safe if there
        # is a single occurrence, or all remaining occurrences are semantically identical
        # including their expected proxy. Never guess which differing proxy belongs to which item.
        require(len(unmatched) <= 1 or len({binding_proxy(b) for b in unmatched}) == 1,
                "Ambiguous duplicated clip has different proxy bindings")
        for binding, row in zip(unmatched, remaining):
            pair(binding, row)
    return result

def database_identity(database):
    require(isinstance(database, dict) and isinstance(database.get("DbName"), str) and
            database["DbName"] and str(database.get("DbType", "")).lower() == "disk",
            "A registered local disk library is required")
    return {"DbName": database["DbName"], "DbType": "Disk"}

def preference_files():
    home = os.path.expanduser("~")
    if os.name == "nt":
        appdata = os.environ.get("APPDATA")
        require(appdata, "Resolve preferences location unavailable")
        return [os.path.join(appdata, "Blackmagic Design", "DaVinci Resolve", "Preferences", "dblist.conf")]
    if sys.platform == "darwin":
        return [os.path.join(home, "Library", "Preferences", "Blackmagic Design", "DaVinci Resolve", "dblist.conf"),
                os.path.join(home, "Library", "Application Support", "Blackmagic Design", "DaVinci Resolve", "Preferences", "dblist.conf")]
    return [os.path.join(home, ".local", "share", "DaVinciResolve", "configs", "dblist.conf"),
            os.path.join(home, ".local", "share", "DaVinciResolve", "Preferences", "dblist.conf")]

def registered_database(library):
    require(isinstance(library, str) and os.path.isabs(library) and os.path.isdir(library),
            "Resolve Project Files Folder is missing")
    files = [p for p in preference_files() if os.path.isfile(p)]
    require(len(files) == 1, "Resolve disk library registration is unavailable or ambiguous")
    entries = []
    with open(files[0], encoding="utf-8-sig") as file:
        for line in file:
            parts = line.rstrip("\r\n").split(":")
            if len(parts) < 6:
                continue
            name, kind = parts[0], parts[-1]
            # Resolve stores a Windows drive without its colon (D\path). Preserve
            # any conventional drive colon if present; never guess a relative path.
            path = ":".join(parts[1:-4])
            if os.name == "nt" and re.match(r"^[A-Za-z][\\/]", path):
                path = path[0] + ":" + path[1:]
            entries.append((name, kind, path))
    def matches(path):
        try:
            return os.path.isabs(path) and os.path.isdir(path) and os.path.samefile(path, library)
        except OSError:
            return False
    matched = [name for name, kind, path in entries if kind.upper() == "DISK" and matches(path)]
    require(len(matched) == 1 and matched[0] and sum(name.casefold() == matched[0].casefold() for name, _, _ in entries) == 1,
            "The Settings folder does not identify a unique registered Resolve disk library")
    return {"DbName": matched[0], "DbType": "Disk"}

def current_matches(pm, database):
    try:
        return database_identity(pm.GetCurrentDatabase()) == database
    except RuntimeError:
        return False

def check_library(pm, request):
    database = registered_database(request["LibraryPath"])
    expected = request.get("ExpectedDatabase")
    require(expected is None or expected == database, "Resolve library registration changed during archive")
    available = require(pm.GetDatabaseList(), "Resolve database list unavailable")
    candidates = [x for x in available if isinstance(x, dict) and
                  str(x.get("DbName", "")).casefold() == database["DbName"].casefold()]
    require(len(candidates) == 1 and database_identity(candidates[0]) == database,
            "The registered Settings library is not uniquely available in Resolve")
    current = pm.GetCurrentDatabase()
    return {"Success": True, "Database": database,
            "SwitchRequired": not current_matches(pm, database),
            "CurrentDatabaseName": current.get("DbName", "Unknown") if isinstance(current, dict) else "Unknown"}

class GuardedManager:
    """Fail closed before and after each manager call; no switch without explicit preflight approval."""
    def __init__(self, pm, request, allow_switch=False):
        self.raw = pm
        self.library = request["LibraryPath"]
        status = check_library(pm, request)
        self.database = status["Database"]
        if not current_matches(pm, self.database):
            require(allow_switch, "Resolve project library changed; restart the archive to confirm switching")
            current = pm.GetCurrentProject()
            if current:
                require(current.GetName() == "Untitled Project" and current.GetTimelineCount() == 0 and not list(clips(current)),
                        "Save and close the open Resolve project before switching libraries")
            # Verify registration again before the only permitted switch.
            require(registered_database(self.library) == self.database, "Resolve library registration changed")
            require(pm.SetCurrentDatabase(self.database), "Resolve refused to switch to the Settings library")
        self.guard()
    def guard(self):
        require(registered_database(self.library) == self.database and current_matches(self.raw, self.database),
                "Resolve project library changed; archive stopped")
    def __getattr__(self, name):
        method = getattr(self.raw, name)
        def checked(*args, **kwargs):
            self.guard()
            result = method(*args, **kwargs)
            self.guard()
            return result
        return checked

def guard(pm):
    if isinstance(pm, GuardedManager):
        pm.guard()

def source_route(request):
    library = os.path.abspath(request["LibraryPath"])
    folder = os.path.abspath(request["SourceFolder"])
    require(norm(os.path.commonpath([library, folder])) == norm(library) and os.path.isfile(os.path.join(folder, "Project.db")),
            "Source project database is not in the Settings library")
    relative = os.path.relpath(folder, library).split(os.sep)
    require(len(relative) >= 4 and relative[0].lower() == "users" and relative[2].lower() == "projects",
            "Source project database is outside the expected Resolve Projects folder")
    return relative[3:-1]

def locate(pm, request):
    route = source_route(request)
    require(pm.GotoRootFolder(), "Could not open library root")
    for part in route:
        require(pm.OpenFolder(part), "Could not open catalogued project folder")
        require(pm.GetCurrentFolder() == part, "Resolve project folder changed")
    require(request["SourceName"] in (pm.GetProjectListInCurrentFolder() or []),
            "Catalogued project is missing in the expected library folder")
    project = require(pm.LoadProject(request["SourceName"]), "Could not load original project")
    require(identity(project) == wanted(request) and project.GetName() == request["SourceName"],
            "Resolve project identity does not match the catalog")
    return project

def check_current(pm, request, allow_source=False):
    current = pm.GetCurrentProject()
    if not current:
        return current
    # An empty untitled project has no useful edit to protect and may have no UUID.
    if current.GetName() == "Untitled Project" and current.GetTimelineCount() == 0:
        require(not list(clips(current)), "Close the currently open Resolve project")
        return current
    require(identity(current) == wanted(request), "Save and close the currently open Resolve project, then retry")
    require(allow_source, "The original project was reopened during archiving; save and close it, then retry")
    return current

def read_working_paths(project):
    settings = project.GetSetting()
    require(isinstance(settings, dict) and settings, "Could not read current Resolve working folder settings")
    def read(aliases, required):
        keys = [k for k in settings if k.lower() in {a.lower() for a in aliases}]
        require(keys or not required, "Required Resolve working folder setting unavailable")
        paths = []
        for key in keys:
            value = project.GetSetting(key)
            require(isinstance(value, str), "Could not read Resolve working folder: " + key)
            if value.strip():
                require(os.path.isabs(value), "Resolve working folder is not absolute: " + key)
                paths.append(norm(value))
        require(len(set(paths)) <= 1, "Conflicting Resolve working folder settings")
        require(paths or not required, "Required Resolve working folder is empty")
        return (paths[0] if paths else None), bool(keys)
    cache, _ = read(("perfCacheClipsLocation", "cacheClipPath", "cacheFilesLocation", "cacheFileLocation"), True)
    gallery, _ = read(("colorGalleryStillsLocation", "galleryStillsPath", "galleryStillLocation"), True)
    proxy, known = read(("proxyMediaPath", "proxyMediaLocation", "proxyMediaFolder", "perfProxyMediaLocation"), False)
    optimized, _ = read(("optimizedMediaPath", "optimizedMediaLocation", "optimizedMediaFolder"), False)
    return {"Cache": cache, "Gallery": gallery, "Proxy": proxy, "Optimized": optimized, "ProxyKnown": known}

def snapshot_inventory(project):
    media, proxies, bindings = set(), set(), []
    for _, binding in clip_rows(project):
        media.update(frames(binding["Source"]))
        if binding["Proxy"]:
            proxies.update(frames(binding["Proxy"]))
        bindings.append(binding)
    ids = [b["Id"] for b in bindings if b["Id"]]
    require(len(ids) == len(set(ids)), "Duplicate Media Pool item identity")
    bindings.sort(key=lambda b: (binding_key(b), b["Id"] or "", binding_proxy(b)))
    return sorted(media), sorted(proxies), bindings

def project_files(project):
    media, proxies, _ = snapshot_inventory(project)
    return media, proxies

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

def update_settings(project, request, pm):
    # The API names of working folder settings are exposed by GetSetting().
    settings = project.GetSetting() or {}
    for keys, target in [
        (("perfCacheClipsLocation", "cacheClipPath", "cacheFilesLocation", "cacheFileLocation"), request["CacheFolder"]),
        (("proxyMediaPath", "proxyMediaLocation", "proxyMediaFolder", "perfProxyMediaLocation"), request["ProxyFolder"]),
        (("optimizedMediaPath", "optimizedMediaLocation", "optimizedMediaFolder"), request["OptimizedFolder"]),
        (("colorGalleryStillsLocation", "galleryStillsPath", "galleryStillLocation", "galleryStillsLocation"), request["GalleryFolder"])
    ]:
        key = next((name for name in settings if name.lower() in {k.lower() for k in keys}), None)
        if key:
            os.makedirs(target, exist_ok=True)
            guard(pm)
            require(project.SetSetting(key, target), "Could not update working folder: " + key)
            guard(pm)
            require(norm(project.GetSetting(key)) == norm(target), "Resolve did not retain the working folder: " + key)
            # Resolve may reset these settings when a DRP is imported.

TRANSFER_PREFIX = "__WorkflowTool_ArchiveTransfer_"

def exact_names(values):
    require(isinstance(values, (list, tuple)) and all(isinstance(v, str) and v for v in values)
            and len(values) == len(set(values)), "Resolve folder inventory unavailable or ambiguous")
    return set(values)

def open_transfer_folder(pm, database, folder):
    require(re.fullmatch(re.escape(TRANSFER_PREFIX) + r"[0-9a-f]{32}", folder), "Invalid private transfer folder")
    require(pm.GetCurrentDatabase() == database, "Resolve project library changed")
    require(pm.GotoRootFolder(), "Could not open Resolve library root")
    require(pm.OpenFolder(folder), "Could not open transfer folder")
    require(pm.GetCurrentFolder() == folder, "Resolve transfer folder changed")

def verify_transfer_context(pm, database, folder, names):
    require(pm.GetCurrentDatabase() == database and pm.GetCurrentFolder() == folder,
            "Resolve library or private transfer folder changed")
    require(exact_names(pm.GetProjectListInCurrentFolder()) == set(names) and
            not exact_names(pm.GetFolderListInCurrentFolder()), "Private transfer folder inventory changed")

def verify_temp_project(pm, database, folder, names, name, project_id):
    verify_transfer_context(pm, database, folder, names)
    current = require(pm.GetCurrentProject(), "Temporary Resolve project is not open")
    require(current.GetName() == name and identity(current) == verified_id(project_id),
            "Temporary project name or UUID changed")
    guard(pm)

def create_transfer_folder(pm, database):
    require(pm.GotoRootFolder(), "Could not open Resolve library root")
    before = exact_names(pm.GetFolderListInCurrentFolder())
    folder = TRANSFER_PREFIX + uuid.uuid4().hex
    require(folder not in before, "Private transfer folder already exists")
    require(pm.CreateFolder(folder), "Could not create private transfer folder")
    require(exact_names(pm.GetFolderListInCurrentFolder()) == before | {folder},
            "Resolve library folders changed during creation")
    open_transfer_folder(pm, database, folder)
    verify_transfer_context(pm, database, folder, set())
    return folder

def import_owned(pm, database, folder, snapshot, name, prior_names, excluded_ids):
    open_transfer_folder(pm, database, folder)
    verify_transfer_context(pm, database, folder, prior_names)
    require(name and name not in prior_names, "Temporary import name collision")
    require(pm.ImportProject(snapshot, name), "Could not import archive project")
    names = set(prior_names) | {name}
    verify_transfer_context(pm, database, folder, names)
    project = require(pm.LoadProject(name), "Could not load archive working copy")
    project_id = identity(project)
    require(project.GetName() == name and project_id not in excluded_ids,
            "Resolve did not create an independent temporary project")
    verify_temp_project(pm, database, folder, names, name, project_id)
    return project, project_id

def clean_import(pm, database, folder, name, project_id, request, owned_names):
    """Delete an identified temporary project only after isolating its effective cache paths."""
    project_id = verified_id(project_id)
    require(project_id != wanted(request) and name in owned_names, "Unsafe temporary project identity")
    check_current(pm, request)
    open_transfer_folder(pm, database, folder)
    verify_transfer_context(pm, database, folder, owned_names)
    project = require(pm.LoadProject(name), "Could not load temporary project for cleanup")
    require(identity(project) == project_id and project.GetName() == name, "Temporary project identity changed")
    verify_temp_project(pm, database, folder, owned_names, name, project_id)
    scratch = tempfile.mkdtemp(prefix="cleanup-", dir=os.path.dirname(request["Snapshot"]))
    try:
        # Never let a temporary import point at shared or archived cache/gallery during deletion.
        settings = project.GetSetting() or {}
        paths = {}
        for aliases, leaf, mandatory in [
            (("perfCacheClipsLocation", "cacheClipPath", "cacheFilesLocation", "cacheFileLocation"), "CacheClip", True),
            (("colorGalleryStillsLocation", "galleryStillsPath", "galleryStillLocation", "galleryStillsLocation"), "Gallery", True),
            (("proxyMediaPath", "proxyMediaLocation", "proxyMediaFolder", "perfProxyMediaLocation"), "ProxyMedia", False),
            (("optimizedMediaPath", "optimizedMediaLocation", "optimizedMediaFolder"), "OptimizedMedia", False)
        ]:
            keys = [k for k in settings if k.lower() in {a.lower() for a in aliases}]
            require(keys or not mandatory, "Cannot isolate temporary working folder: " + leaf)
            for key in keys:
                target = os.path.join(scratch, leaf)
                os.makedirs(target, exist_ok=True)
                verify_temp_project(pm, database, folder, owned_names, name, project_id)
                require(project.SetSetting(key, target), "Could not isolate temporary working folder")
                guard(pm)
                paths[key] = norm(target)
        # Proxy unlink affects only this disposable project's metadata, not media files.
        for clip, _, proxy in clips(project):
            if proxy:
                verify_temp_project(pm, database, folder, owned_names, name, project_id)
                require(clip.UnlinkProxyMedia(), "Could not unlink temporary proxy")
                guard(pm)
        verify_temp_project(pm, database, folder, owned_names, name, project_id)
        require(pm.SaveProject(), "Could not save temporary cleanup settings")
        require(pm.CloseProject(project), "Could not close temporary project")
        project = None
        open_transfer_folder(pm, database, folder)
        verify_transfer_context(pm, database, folder, owned_names)
        project = require(pm.LoadProject(name), "Could not verify temporary cleanup settings")
        require(identity(project) == project_id and project.GetName() == name, "Temporary project identity changed")
        require(all(norm(project.GetSetting(k) or "") == v for k, v in paths.items()),
                "Resolve did not retain isolated working folders")
        require(not any(proxy for _, _, proxy in clips(project)), "Temporary proxy link remained")
        verify_temp_project(pm, database, folder, owned_names, name, project_id)
        require(pm.CloseProject(project), "Could not close temporary project for deletion")
        project = None
        verify_transfer_context(pm, database, folder, owned_names)
        check_current(pm, request)
        require(pm.DeleteProject(name), "Resolve did not remove temporary project")
        verify_transfer_context(pm, database, folder, set(owned_names) - {name})
    finally:
        if project:
            current = pm.GetCurrentProject()
            if current and current.GetName() == name and identity(current) == project_id:
                verify_temp_project(pm, database, folder, owned_names, name, project_id)
                pm.CloseProject(project)

def relink(pm, request):
    check_current(pm, request)
    database = require(pm.GetCurrentDatabase(), "Resolve project library unavailable")
    # Never reuse a container from an earlier operation, even when it looks empty.
    temp = create_transfer_folder(pm, database)
    project = None
    verification = None
    imports = []
    retained = []
    try:
        # Import using the requested name only inside our private temporary folder.
        name = request["ResolveName"]
        project, work_id = import_owned(pm, database, temp, request["Snapshot"], name, set(), {wanted(request)})
        imports.append((name, work_id))
        def verify_work():
            verify_temp_project(pm, database, temp, {name}, name, work_id)
        media, proxy = path_map(request, "Media"), path_map(request, "Proxies")
        groups = defaultdict(list)
        expected = []
        source_bindings = request.get("ClipBindings")
        require(isinstance(source_bindings, list), "Original per-clip bindings unavailable")
        for original, clip, imported in match_clip_bindings(source_bindings, list(clip_rows(project))):
            target = mapped_path(original["Source"], media)
            groups[os.path.dirname(target)].append(clip)
            target_proxy = mapped_path(original["Proxy"], proxy) if original["Proxy"] and request["IncludeProxy"] else ""
            expected.append((clip, dict(imported, Source=target, Proxy=target_proxy)))
        for folder, items in groups.items():
            verify_work()
            require(project.GetMediaPool().RelinkClips(items, folder), "Resolve could not relink all clips in " + folder)
            guard(pm)
        for clip, binding in expected:
            require(norm(clip.GetClipProperty("File Path") or "") == binding["Source"], "Relink verification failed for " + binding["Name"])
            if binding["Proxy"]:
                verify_work()
                require(clip.LinkProxyMedia(binding["Proxy"]), "Failed to link copied proxy")
                guard(pm)
            elif clip.GetClipProperty("Proxy Media Path"):
                verify_work()
                require(clip.UnlinkProxyMedia(), "Failed to unlink excluded proxy")
                guard(pm)
        expected_bindings = [binding for _, binding in expected]
        match_clip_bindings(expected_bindings, list(clip_rows(project)), verify_proxy=True)
        verify_work()
        update_settings(project, request, pm)
        verify_work()
        require(pm.SaveProject(), "Could not save relinked project copy")
        verify_work()
        require(pm.ExportProject(name, request["Output"], True), "Could not export relinked DRP")
        require(os.path.isfile(request["Output"]), "DRP export is missing")
        require(pm.CloseProject(project), "Could not close working copy")
        project = None
        check_name = "__Verified_" + uuid.uuid4().hex
        verification, check_id = import_owned(pm, database, temp, request["Output"], check_name,
                                              {name}, {wanted(request), work_id})
        imports.append((check_name, check_id))
        # Resolve may reset cache/gallery working locations when importing a DRP.
        # The exported copy was configured before export; authoritative media and proxy links
        # must nevertheless survive the reopen. Generated data remains in the archive.
        match_clip_bindings(expected_bindings, list(clip_rows(verification)), verify_proxy=True)
        actual, actual_proxies = project_files(verification)
        expected_media = {norm(v) for v in media.values()}
        expected_proxy = {norm(v) for v in proxy.values()}
        require(set(actual) == expected_media, "Reopened archive does not reference exactly the copied media")
        require(set(actual_proxies) == expected_proxy, "Reopened archive proxy paths do not match copied proxies")
        verify_temp_project(pm, database, temp, {name, check_name}, check_name, check_id)
        require(pm.CloseProject(verification), "Could not close verification project")
        verification = None
    finally:
        # Only names and UUIDs registered by successful imports in this invocation are owned.
        remaining_names = {n for n, _ in imports}
        for opened in (verification, project):
            if opened:
                try:
                    name, project_id = opened.GetName(), identity(opened)
                    require((name, project_id) in imports, "Unverified temporary import")
                    verify_temp_project(pm, database, temp, remaining_names, name, project_id)
                    require(pm.CloseProject(opened), "Could not close owned temporary project")
                except Exception:
                    retained.append("Unverified open import")
        for temp_name, temp_id in reversed(imports):
            try:
                clean_import(pm, database, temp, temp_name, temp_id, request, remaining_names)
                remaining_names.remove(temp_name)
            except Exception:
                # A failed identity/path check must never fall back to folder deletion.
                retained.append(temp_name)
    return {"Success": True, "Warning": "Temporary Resolve projects retained for safety: " + ", ".join(retained) if retained else None}

def verify_source_database(request):
    expected = request.get("ExpectedDatabaseHash")
    require(isinstance(expected, str) and re.fullmatch(r"[a-fA-F0-9]{64}", expected),
            "Original project database checksum is missing")
    path = os.path.join(request["SourceFolder"], "Project.db")
    with open(path, "rb") as file:
        actual = hashlib.file_digest(file, "sha256").hexdigest()
    require(actual.lower() == expected.lower(), "Original Resolve project changed after export")

def remove_isolated(pm, request):
    """Remove only a verified project from the library, isolating working paths first."""
    check_current(pm, request)
    if isinstance(pm, GuardedManager):
        verify_source_database(request)  # Just before loading the original; no native mutations before this check.
    project = locate(pm, request)
    if isinstance(pm, GuardedManager):
        expected_paths = require(request.get("ExpectedWorkingPaths"), "Original working folder settings are unverified")
        require(read_working_paths(project) == expected_paths, "Original Resolve working folder settings changed")
    project_id = identity(project)
    require(project_id and project_id == wanted(request) and project.GetName() == request["SourceName"],
            "Wrong source project")
    database = require(pm.GetCurrentDatabase(), "Resolve project library unavailable")
    folder = pm.GetCurrentFolder()
    settings = project.GetSetting() or {}
    original = {}
    isolated = {}
    links = {}
    for aliases, leaf, mandatory in [
        (("perfCacheClipsLocation", "cacheClipPath", "cacheFilesLocation", "cacheFileLocation"), "CacheClip", True),
        (("colorGalleryStillsLocation", "galleryStillsPath", "galleryStillLocation", "galleryStillsLocation"), "Gallery", True),
        (("proxyMediaPath", "proxyMediaLocation", "proxyMediaFolder", "perfProxyMediaLocation"), "ProxyMedia", False),
        (("optimizedMediaPath", "optimizedMediaLocation", "optimizedMediaFolder"), "OptimizedMedia", False)
    ]:
        keys = [k for k in settings if k.lower() in {a.lower() for a in aliases}]
        require(keys or not mandatory, "Cannot isolate original working folder: " + leaf)
        for key in keys:
            original[key] = project.GetSetting(key)
            require(isinstance(original[key], str), "Cannot preserve original working folder setting")
            # Aliases of the same setting may address one native property.
            # Give them the same private target so all readbacks must agree.
            isolated[key] = leaf
    for clip, _, proxy in clips(project):
        if proxy:
            clip_id = clip.GetUniqueId()
            require(clip_id and clip_id not in links, "Cannot safely identify original proxy metadata")
            links[clip_id] = proxy
    scratch = tempfile.mkdtemp(prefix="isolated-removal-", dir=request["Scratch"])
    deletion_started = False

    def verify_current():
        current = require(pm.GetCurrentProject(), "Source project is not open")
        require(identity(current) == project_id and current.GetName() == request["SourceName"] and
                pm.GetCurrentFolder() == folder, "Source project changed")
        guard(pm)

    def reopen():
        require(pm.GetCurrentDatabase() == database, "Resolve project library changed")
        p = locate(pm, request)
        require(identity(p) == project_id and p.GetName() == request["SourceName"] and
                pm.GetCurrentFolder() == folder, "Source project identity or folder changed")
        return p

    try:
        # Only native settings and proxy metadata are touched; never remove source media.
        for key, leaf in isolated.items():
            target = os.path.join(scratch, leaf)
            os.makedirs(target, exist_ok=True)
            verify_current()
            require(project.SetSetting(key, target), "Could not isolate original working folder")
            guard(pm)
            isolated[key] = norm(target)
        for clip, _, proxy in clips(project):
            if proxy:
                verify_current()
                require(clip.UnlinkProxyMedia(), "Could not isolate original proxy metadata")
                guard(pm)
        verify_current()
        require(pm.SaveProject(), "Could not save isolated source project settings")
        require(pm.CloseProject(project), "Could not close source project")
        project = None
        project = reopen()
        require(all(norm(project.GetSetting(k) or "") == v for k, v in isolated.items()),
                "Resolve did not retain isolated working folders")
        require(not any(proxy for _, _, proxy in clips(project)), "Original proxy link remained")
        verify_current()
        require(pm.CloseProject(project), "Could not close source project before deletion")
        project = None
        require(pm.GetCurrentDatabase() == database and pm.GetCurrentFolder() == folder,
                "Resolve context changed before source project removal")
        check_current(pm, request)
        deletion_started = True
        require(pm.DeleteProject(request["SourceName"]), "Resolve did not remove the source project")
        require(request["SourceName"] not in (pm.GetProjectListInCurrentFolder() or []),
                "Source project remains in Resolve")
    except Exception as exc:
        # Restore the original metadata only when deletion was definitely not attempted.
        if not deletion_started:
            try:
                require(pm.GetCurrentDatabase() == database, "Resolve library changed during rollback")
                project = project if project and identity(project) == project_id else reopen()
                verify_current()
                for key, value in original.items():
                    verify_current()
                    require(project.SetSetting(key, value), "Could not restore a project setting")
                    guard(pm)
                restored = set()
                for clip, _, _ in clips(project):
                    clip_id = clip.GetUniqueId() if links else None
                    if clip_id in links:
                        verify_current()
                        require(clip.LinkProxyMedia(links[clip_id]), "Could not restore proxy metadata")
                        guard(pm)
                        require(norm(clip.GetClipProperty("Proxy Media Path") or "") == norm(links[clip_id]),
                                "Proxy restoration could not be verified")
                        restored.add(clip_id)
                require(restored == set(links), "Could not restore all proxy links")
                verify_current()
                require(pm.SaveProject(), "Could not save restored project settings")
                require(pm.CloseProject(project), "Could not close restored project")
                project = None
            except Exception as rollback:
                raise RuntimeError(str(exc) + "; original settings could not be fully restored: " + str(rollback))
        raise
    finally:
        if project and identity(project) == project_id:
            # Do not close a different edit if the currently open project changed.
            current = pm.GetCurrentProject()
            if current and identity(current) == project_id and current.GetName() == request["SourceName"]:
                pm.CloseProject(project)

def run(request):
    import DaVinciResolveScript as dvr
    resolve = require(dvr.scriptapp("Resolve"), "Start DaVinci Resolve Studio and enable Local external scripting in Preferences")
    raw = require(resolve.GetProjectManager(), "Resolve project manager unavailable")
    action = request["Action"]
    if action == "check_library":
        return check_library(raw, request)
    if action == "prepare_library":
        pm = GuardedManager(raw, request, allow_switch=request.get("AllowSwitch") is True)
        return {"Success": True, "Database": pm.database}
    source_route(request)
    pm = GuardedManager(raw, request)
    result = run_action(pm, request)
    pm.guard()
    result["Database"] = pm.database
    return result

def run_action(pm, request):
    action = request["Action"]
    if action == "snapshot":
        current = check_current(pm, request, allow_source=True)
        project = locate(pm, request)
        require(identity(project) == wanted(request), "Wrong Resolve project")
        # A failed enumeration must abort before saving or exporting anything.
        before = snapshot_inventory(project)
        working_paths = read_working_paths(project)
        require(pm.SaveProject(), "Could not save original project")
        media, proxies, clip_bindings = snapshot_inventory(project)
        require((media, proxies, clip_bindings) == before, "Media Pool changed while preparing the source project")
        require(read_working_paths(project) == working_paths, "Working folder settings changed while preparing the source project")
        require(pm.ExportProject(project.GetName(), request["Snapshot"], True), "Could not export original DRP")
        require(os.path.isfile(request["Snapshot"]), "Source DRP is missing")
        require(pm.CloseProject(project), "Could not close original project")
        return {"Success": True, "Media": media, "Proxies": proxies, "ClipBindings": clip_bindings, "WorkingPaths": working_paths}
    if action == "relink":
        return relink(pm, request)
    if action == "remove_isolated":
        remove_isolated(pm, request)
        return {"Success": True}
    raise RuntimeError("Unknown request")

if __name__ == "__main__":
    try:
        result = run(json.load(sys.stdin))
    except Exception as exc:
        result = {"Success": False, "Error": str(exc)}
    print("ARCHIVE_RESULT:" + json.dumps(result, ensure_ascii=True), flush=True)
