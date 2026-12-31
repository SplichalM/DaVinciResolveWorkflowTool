"""Local DaVinci Resolve Studio bridge. JSON request/response, no shell commands."""
import hashlib
import json
import os
import re
import sys
import uuid
import tempfile
import zipfile
import shutil
import struct
import subprocess
import xml.parsers.expat
from collections import Counter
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
            if not os.path.isabs(path) or not os.path.isdir(path):
                return False
            if os.path.samefile(path, library):
                return True
            # Resolve registers the library root; the catalog selects its direct
            # Resolve Projects directory (the directory containing Users).
            projects = os.path.join(path, "Resolve Projects")
            return (os.path.isdir(projects) and os.path.samefile(projects, library)
                    and os.path.isdir(os.path.join(library, "Users")))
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
    # Missing paths can be obtained from the exact saved Project.db after export.
    # Invalid or contradictory live paths still fail closed.
    cache, _ = read(("perfCacheClipsLocation", "cacheClipPath", "cacheFilesLocation", "cacheFileLocation"), False)
    gallery, _ = read(("colorGalleryStillsLocation", "galleryStillsPath", "galleryStillLocation", "galleryStillsLocation"), False)
    proxy, known = read(("proxyMediaPath", "proxyMediaLocation", "proxyMediaFolder", "perfProxyMediaLocation"), False)
    optimized, _ = read(("optimizedMediaPath", "optimizedMediaLocation", "optimizedMediaFolder"), False)
    return {"Cache": cache, "Gallery": gallery, "Proxy": proxy, "Optimized": optimized, "ProxyKnown": known}


FUSION_STATIC_TIME = -1000000000
# A small set of native nodes with no opaque third-party dependency is deliberately recognized.
KNOWN_FUSION_NODES = {"Loader", "MediaIn", "MediaOut", "TextPlus", "Text3D", "Background", "Merge",
    "Transform", "Resize", "Crop", "Blur", "DirectionalBlur", "ColorCorrector", "BrightnessContrast",
    "RectangleMask", "EllipseMask", "Polygon", "BSpline", "MatteControl", "ChannelBooleans",
    "Dissolve", "TimeSpeed", "TimeStretcher", "Tracker", "PlanarTracker", "Paint", "Saver"}

def count(value, description):
    require(type(value) is int and value >= 0, "Invalid " + description)
    return value

def dict_values(value, description):
    require(isinstance(value, dict) and all(v is not None and v is not False for v in value.values()), description)
    return list(value.values())

def static_input(inp, attrs):
    return not (attrs.get("INPB_Connected") or inp.GetConnectedOutput() or inp.GetExpression() or inp.GetKeyFrames())

def font_matches(path, family, style):
    """Verify the exact family/style via SFNT name table, not a guessed filename.
    Collections, unknown formats and restricted embedding are not silently packaged."""
    try:
        with open(path, "rb") as f:
            header = f.read(12)
            if len(header) != 12 or header[:4] not in (b"\x00\x01\x00\x00", b"OTTO"): return False
            count_tables = struct.unpack_from(">H", header, 4)[0]
            if not 1 <= count_tables <= 512: return False
            tables = {}
            for _ in range(count_tables):
                tag, _, offset, size = struct.unpack(">4sIII", f.read(16))
                tables[tag] = (offset, size)
            if b"OS/2" not in tables or b"name" not in tables: return False
            off, length = tables[b"OS/2"]
            if length < 10: return False
            f.seek(off + 8)
            fs_type = struct.unpack(">H", f.read(2))[0]
            if fs_type & 0x0202: return False  # Restricted-license embedding; do not assume permission.
            off, length = tables[b"name"]
            if not 6 <= length <= 1024 * 1024: return False
            f.seek(off)
            data = f.read(length)
            _, entries, strings = struct.unpack_from(">HHH", data)
            labels = defaultdict(set)
            for i in range(entries):
                platform, _, _, ident, size, offset = struct.unpack_from(">HHHHHH", data, 6 + 12*i)
                if ident not in (1, 2, 16, 17) or platform not in (0, 3): continue
                start = strings + offset
                if start + size > len(data): return False
                try: labels[ident].add(data[start:start+size].decode("utf-16-be").strip().casefold())
                except UnicodeError: continue
            return family.strip().casefold() in (labels[1] | labels[16]) and style.strip().casefold() in (labels[2] | labels[17])
    except (OSError, ValueError, struct.error):
        return False

def installed_font_file(family, style):
    if not sys.platform.startswith("win") or not isinstance(family, str) or not family or not isinstance(style, str) or not style:
        return None
    import winreg
    faces = {f"{family} {style}".casefold()}
    if style.casefold() == "regular": faces.add(family.casefold())
    candidates = set()
    for hive in (winreg.HKEY_LOCAL_MACHINE, winreg.HKEY_CURRENT_USER):
        try:
            with winreg.OpenKey(hive, r"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts") as key:
                count_values = winreg.QueryInfoKey(key)[1]
                for i in range(count_values):
                    name, file, _ = winreg.EnumValue(key, i)
                    label = re.sub(r"\s*\((TrueType|OpenType)\)$", "", name, flags=re.IGNORECASE).casefold()
                    if label not in faces or not isinstance(file, str): continue
                    full = os.path.expandvars(file)
                    if not os.path.isabs(full):
                        full = os.path.join(os.environ.get("WINDIR", r"C:\Windows"), "Fonts", full)
                    if os.path.isfile(full) and font_matches(full, family, style): candidates.add(norm(full))
        except OSError:
            continue
    return next(iter(candidates)) if len(candidates) == 1 else None

def fusion_inventory(project):
    """Stable structural locations (not regenerated Resolve IDs) and exact single-file paths."""
    rows, warnings, supplementary = {}, set(), set()
    for ti in range(1, count(project.GetTimelineCount(), "timeline count") + 1):
        timeline = require(project.GetTimelineByIndex(ti), "Cannot read timeline")
        for track in range(1, count(timeline.GetTrackCount("video"), "video track count") + 1):
            for item in verified_list(timeline.GetItemListInTrack("video", track), "Cannot read video clips"):
                for ci in range(1, count(item.GetFusionCompCount(), "Fusion composition count") + 1):
                    comp = require(item.GetFusionCompByIndex(ci), "Cannot read Fusion composition")
                    tools = dict_values(comp.GetToolList(False), "Cannot list Fusion tools")
                    for tool in tools:
                        attrs = tool.GetAttrs()
                        require(isinstance(attrs, dict), "Cannot read Fusion tool attributes")
                        reg, name = attrs.get("TOOLS_RegID"), attrs.get("TOOLS_Name")
                        require(isinstance(reg, str) and reg and isinstance(name, str) and name, "Fusion tool identity unavailable")
                        key = json.dumps([ti, timeline.GetName(), track, item.GetStart(), item.GetEnd(), item.GetName(), ci, name, reg], ensure_ascii=True)
                        label = timeline.GetName() + "/" + item.GetName() + "/" + name
                        inputs = dict_values(tool.GetInputList(), "Cannot list Fusion inputs: " + label)
                        if reg not in KNOWN_FUSION_NODES:
                            warnings.add("Unverified Fusion tool or plugin: " + label + " (" + reg + ")")
                        if reg in ("TextPlus", "Text3D"):
                            font_inputs = {i.GetAttrs().get("INPS_ID"): i for i in inputs}
                            if all(k in font_inputs and static_input(font_inputs[k], font_inputs[k].GetAttrs()) for k in ("Font", "Style")):
                                font = tool.GetInput("Font", FUSION_STATIC_TIME)
                                style = tool.GetInput("Style", FUSION_STATIC_TIME)
                                font_path = installed_font_file(font, style)
                                if font_path:
                                    supplementary.add(font_path)
                                warnings.add(("Font copied; target installation/license must be verified: " if font_path else "Font file could not be verified; target font required: ") + label + " (" + str(font) + " / " + str(style) + ")")
                            else:
                                warnings.add("Dynamic or unknown Fusion font requires manual verification: " + label)
                        for inp in inputs:
                            ia = inp.GetAttrs()
                            require(isinstance(ia, dict), "Cannot read Fusion input")
                            iid, control = ia.get("INPS_ID"), ia.get("INPID_InputControl")
                            is_loader = reg == "Loader" and iid == "Clip"
                            is_file = control in ("FileControl", "ClipControl") and not ia.get("INPB_FileControl_IsSaver") and not ia.get("INPB_ClipControl_IsSaver")
                            if not (is_file or is_loader):
                                continue
                            if not static_input(inp, ia):
                                warnings.add("Dynamic/connected file input cannot be safely archived: " + label + "/" + str(iid))
                                continue
                            raw = tool.GetInput(iid, FUSION_STATIC_TIME)
                            if not raw:
                                if is_loader: warnings.add("Fusion Loader has no verified source: " + label)
                                continue
                            if not isinstance(raw, str):
                                warnings.add("Unrecognized file input: " + label + "/" + str(iid))
                                continue
                            path = comp.MapPath(raw)
                            if not isinstance(path, str) or not os.path.isabs(path) or not os.path.isfile(path):
                                warnings.add("Missing or unresolved Fusion file: " + label + "/" + str(iid) + " (" + raw + ")")
                                continue
                            path = norm(path)
                            if not is_loader:
                                supplementary.add(path)
                                warnings.add("Fusion file copied but automatic relink is unverified: " + label + "/" + str(iid))
                                continue
                            clips = attrs.get("TOOLST_Clip_Name")
                            alts = attrs.get("TOOLST_AltClip_Name", {})
                            lengths = attrs.get("TOOLIT_Clip_Length")
                            # A direct image sequence may show only its first frame as a path. Never silently omit the others.
                            if (not isinstance(clips, dict) or len(clips) != 1 or
                                not isinstance(alts, dict) or any(alts.values()) or
                                not isinstance(lengths, dict) or list(lengths.values()) != [1] or
                                any(c in path for c in "[]%")):
                                supplementary.add(path)
                                warnings.add("Multi-frame/alternate Fusion Loader requires manual verification: " + label)
                                continue
                            require(key not in rows, "Ambiguous Fusion Loader location: " + label)
                            rows[key] = (comp, tool, {"Key": key, "Source": path})
    return rows, warnings, supplementary

def fusion_records(rows):
    return sorted((entry[2] for entry in rows.values()), key=lambda b: b["Key"])

def relink_fusion(project, originals, mapping, verify):
    rows, _, _ = fusion_inventory(project)
    require(fusion_records(rows) == sorted(originals, key=lambda b: b["Key"]), "Fusion Loader inventory changed in imported project")
    expected = []
    for original in originals:
        key, src = original["Key"], norm(original["Source"])
        require(src in mapping and os.path.isfile(mapping[src]), "Copied Fusion source unavailable")
        target = mapping[src]
        comp, tool, _ = rows[key]
        verify()
        comp.Lock()
        try:
            tool.SetInput("Clip", target, FUSION_STATIC_TIME)
        finally:
            comp.Unlock()
        verify()
        expected.append({"Key": key, "Source": norm(target)})
    expected.sort(key=lambda b: b["Key"])
    require(fusion_records(fusion_inventory(project)[0]) == expected, "Fusion Loader relink verification failed")
    return expected

def linked_audio(data, label, warnings, extra):
    if data in (None, ""):
        return
    try:
        value = json.loads(data)
        linked = value.get("linked_audio", {})
        require(isinstance(linked, dict), "Unknown audio mapping")
        for entry in linked.values():
            path = entry.get("path")
            if isinstance(path, str) and os.path.isabs(path) and os.path.isfile(path):
                extra.add(norm(path))
            warnings.add("Linked audio requires manual relink verification: " + label + " (" + str(path) + ")")
    except (ValueError, TypeError, AttributeError, RuntimeError):
        warnings.add("Could not verify linked audio mapping: " + label)

def lut_file(path):
    if os.path.isabs(path):
        return norm(path) if os.path.isfile(path) else None
    if sys.platform.startswith("win"):
        roots = [os.path.join(os.environ.get("PROGRAMDATA", r"C:\ProgramData"), "Blackmagic Design", "DaVinci Resolve", "Support", "LUT")]
    elif sys.platform == "darwin":
        roots = ["/Library/Application Support/Blackmagic Design/DaVinci Resolve/LUT"]
    else:
        roots = ["/opt/resolve/LUT"]
    for root in roots:
        candidate = os.path.abspath(os.path.join(root, path))
        if norm(os.path.commonpath([root, candidate])) == norm(root) and os.path.isfile(candidate):
            return norm(candidate)
    return None

# Exact self-contained Resolve FX display names from Blackmagic's Resolve 20/21
# effects library. OFX is the interface, not proof of an external installation.
# Do not generalize to arbitrary OFX, DCTL, OCIO file transforms or custom Fuses.
BUILTIN_COLOR_EFFECTS = frozenset(name.casefold() for name in (
    "ACES Transform", "Chromatic Adaptation", "Color Compressor", "Color Space Transform",
    "Color Stabilizer", "Contrast Pop", "Camera Shake", "Film Damage", "Film Grain",
    "Film Look Creator", "Flicker Addition", "Halation", "Vignette", "Color Generator",
    "Aperture Diffraction", "Cinematic Haze", "Glow", "Lens Flare", "Lens Reflections", "Light Rays",
    "Beauty", "Blemish Removal", "Depth Map", "Face Age Transformer", "Face Refinement", "Face Reshaper", "Relight",
    "Automatic Dirt Removal", "Chromatic Aberration Removal", "Dead Pixel Fixer", "Noise Reduction", "Patch Replacer",
    "Sharpen", "Sharpen Edges", "Soften and Sharpen", "UltraSharpen"
))

def color_plugin_warning(tool, label):
    value = str(tool).strip()
    name = re.fullmatch(r"OFX:\s*(.+)", value, re.IGNORECASE)
    if name and name.group(1).strip().casefold() in BUILTIN_COLOR_EFFECTS:
        return None
    if any(marker in value.casefold() for marker in ("ofx", "plugin", "fuse")):
        return "Color plugin requires target installation: " + label + " / " + value
    return None

def dependency_inventory(project):
    rows, warnings, extra = fusion_inventory(project)
    # Audio linked to another file is not necessarily a separate Media Pool item.
    pool = list(clip_rows(project))
    pool_ids = {b["Id"] for _, b in pool if b["Id"]}
    pool_media_ids = {clip.GetMediaId() for clip, _ in pool}
    pool_paths = {b["Source"] for _, b in pool}
    for clip, b in pool:
        linked_audio(clip.GetAudioMapping(), b["Name"], warnings, extra)
    # A standalone generated/compound item may contain dependencies even when it is unused.
    pending = [require(project.GetMediaPool().GetRootFolder(), "Media Pool root unavailable")]
    while pending:
        folder = pending.pop()
        pending.extend(verified_list(folder.GetSubFolderList(), "Could not read all Media Pool subfolders"))
        for clip in verified_list(folder.GetClipList(), "Could not read all Media Pool clips"):
            props = clip.GetClipProperty()
            if isinstance(props, dict) and not props.get("File Path"):
                kind = str(props.get("Type", "")).lower()
                if any(k in kind for k in ("fusion", "compound", "multicam", "nested", "generator", "title", "adjustment")):
                    warnings.add("Pathless Media Pool item may contain dependencies not exposed by the API: " + str(clip.GetName()))
    def inspect_graph(graph, label):
        if not graph: return
        for node in range(1, count(graph.GetNumNodes(), "color node count") + 1):
            lut = graph.GetLUT(node)
            if lut:
                path = lut_file(lut)
                if path: extra.add(path)
                warnings.add(("LUT copied; target registration must be verified: " if path else "LUT file not found; target registration required: ") + label + " / " + str(lut))
            tools = graph.GetToolsInNode(node)
            if isinstance(tools, (list, tuple)):
                for tool in tools:
                    warning = color_plugin_warning(tool, label)
                    if warning: warnings.add(warning)
            elif tools is not None:
                warnings.add("Could not verify color node tools: " + label)
    for ti in range(1, count(project.GetTimelineCount(), "timeline count") + 1):
        timeline = require(project.GetTimelineByIndex(ti), "Cannot read timeline")
        inspect_graph(timeline.GetNodeGraph(), timeline.GetName())
        for track_type in ("video", "audio", "subtitle"):
            for track in range(1, count(timeline.GetTrackCount(track_type), "track count") + 1):
                for item in verified_list(timeline.GetItemListInTrack(track_type, track), "Cannot read track items"):
                    label = timeline.GetName() + "/" + item.GetName()
                    media_item = item.GetMediaPoolItem()
                    if media_item:
                        path = media_item.GetClipProperty("File Path")
                        if path and (media_item.GetUniqueId() not in pool_ids or norm(path) not in pool_paths):
                            for file in frames(path):
                                if os.path.isfile(file): extra.add(file)
                            warnings.add("Timeline media not in project Media Pool (possible Power Bin): " + label)
                    if track_type in ("video", "audio"):
                        linked_audio(item.GetSourceAudioChannelMapping(), label, warnings, extra)
                    if track_type == "video":
                        fusion_count = count(item.GetFusionCompCount(), "Fusion composition count")
                        if not media_item and not fusion_count:
                            warnings.add("Generated timeline item has no inspectable media or Fusion composition: " + label)
                        for ci in range(1, fusion_count + 1):
                            comp = require(item.GetFusionCompByIndex(ci), "Cannot read Fusion composition")
                            for tool in dict_values(comp.GetToolList(False), "Cannot list Fusion MediaIn tools"):
                                attrs = tool.GetAttrs()
                                if attrs.get("TOOLS_RegID") == "MediaIn":
                                    media_id = tool.GetInput("MediaID", FUSION_STATIC_TIME)
                                    if isinstance(media_id, str) and media_id and media_id not in pool_media_ids:
                                        warnings.add("Fusion MediaIn references media outside the project Media Pool: " + label + "/" + str(attrs.get("TOOLS_Name")))
                        layers = project.GetSetting("nodeStackLayers")
                        try: layers = int(layers or 1)
                        except (TypeError, ValueError): layers = 1; warnings.add("Unknown color node layers: " + label)
                        if not 1 <= layers <= 100:
                            warnings.add("Unknown color node layers: " + label)
                        else:
                            for layer in range(1, layers + 1): inspect_graph(item.GetNodeGraph(layer), label)
    return fusion_records(rows), sorted(warnings), sorted(extra)

def gallery_still_types(drp_path):
    with zipfile.ZipFile(drp_path) as drp:
        return Counter(os.path.splitext(n)[1] for n in drp.namelist() if n.startswith("stills/"))

def gallery_still_ids(drp_path):
    with zipfile.ZipFile(drp_path) as drp:
        names = drp.namelist()
    ids = {os.path.basename(name)[:-4] for name in names if name.startswith("stills/") and name.endswith(".xml")}
    for ident in ids:
        verified_id(ident)
    return ids, names

def unlinked_path(path):
    current = os.path.abspath(path)
    while True:
        if os.path.islink(current) or (hasattr(os.path, "isjunction") and os.path.isjunction(current)):
            return False
        parent = os.path.dirname(current)
        if parent == current: return True
        current = parent

def gallery_matches(root, ids):
    candidates = defaultdict(list)
    if not ids: return candidates, True
    if not os.path.isabs(root) or not os.path.isdir(root) or os.path.dirname(root) == root or not unlinked_path(root):
        return candidates, False
    # Match exact UUIDs, never enumerate outside the configured Gallery directory.
    scanned = 0
    for folder, dirs, files in os.walk(root, followlinks=False):
        scanned += 1
        if scanned > 512: return candidates, False
        dirs[:] = [d for d in dirs if unlinked_path(os.path.join(folder, d))]
        for file in files:
            stem, ext = os.path.splitext(file)
            if stem in ids and ext.lower() in (".dpx", ".tif", ".tiff", ".png", ".jpg", ".jpeg", ".exr"):
                path = os.path.join(folder, file)
                if unlinked_path(path): candidates[stem].append(norm(path))
    return candidates, True

def gallery_export_dependencies(project, snapshot, root):
    """Check exported project-specific stills, not global PowerGrade albums."""
    warnings, extra = [], []
    gallery = project.GetGallery()
    if not gallery:
        return ["Gallery inventory unavailable"], []
    albums = gallery.GetGalleryStillAlbums()
    if not isinstance(albums, (list, tuple)):
        return ["Gallery album inventory unavailable"], []
    still_count = sum(len(verified_list(album.GetStills(), "Cannot read Gallery stills")) for album in albums)
    if not still_count: return [], []
    ids, names = gallery_still_ids(snapshot)
    if len(ids) != still_count:
        warnings.append("Gallery still count does not match native DRP export")
    for ident in ids:
        if not any(n.startswith("stills/" + ident + ".") and not n.endswith(".xml") for n in names):
            warnings.append("Native DRP lacks a picture for Gallery still " + ident)
    candidates, complete = gallery_matches(root, ids) if root else ({ident: [] for ident in ids}, False)
    if not complete:
        warnings.append("Gallery directory could not be completely verified")
    for ident in ids:
        found = candidates[ident]
        if len(found) == 1: extra.append(found[0])
        else: warnings.append("Original Gallery still image could not be uniquely located: " + ident)
    return sorted(warnings), sorted(extra)

def copy_gallery_assets(source_root, target_root, ids):
    """Copy only exact imported still IDs, preserving album paths. No overwrites or deletion."""
    matches, complete = gallery_matches(source_root, ids)
    require(complete, "Cannot verify imported Gallery directory")
    for ident in sorted(ids):
        require(len(matches[ident]) == 1, "Imported Gallery still image missing or ambiguous: " + ident)
        source = matches[ident][0]
        relative = os.path.relpath(source, source_root)
        require(not os.path.isabs(relative) and relative != ".." and not relative.startswith(".." + os.sep), "Gallery path outside root")
        target = os.path.join(target_root, relative)
        require(norm(os.path.commonpath([target_root, target])) == norm(target_root) and unlinked_path(target),
                "Unsafe archived Gallery path")
        os.makedirs(os.path.dirname(target), exist_ok=True)
        require(unlinked_path(target), "Linked archived Gallery path")
        if norm(source) != norm(target):
            with open(source, "rb") as src, open(target, "xb") as dst:
                shutil.copyfileobj(src, dst, 1024 * 1024)
            with open(source, "rb") as src, open(target, "rb") as dst:
                require(hashlib.file_digest(src, "sha256").digest() == hashlib.file_digest(dst, "sha256").digest(), "Gallery copy checksum mismatch")

def preserve_imported_gallery(pm, project, name, request, verify):
    original_types = gallery_still_types(request["Snapshot"])
    if not original_types:
        return
    scratch = os.path.dirname(request["Snapshot"])
    interim = os.path.join(scratch, "gallery-" + uuid.uuid4().hex + ".drp")
    verify()
    require(pm.SaveProject() and pm.ExportProject(name, interim, True), "Could not enumerate imported Gallery stills")
    ids, _ = gallery_still_ids(interim)
    require(len(ids) == original_types[".xml"], "Imported Gallery still count changed")
    verify()
    current_gallery = read_working_paths(project)["Gallery"]
    copy_gallery_assets(current_gallery, request["GalleryFolder"], ids)
    verify()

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
    require(all(os.path.basename(source_file) == os.path.basename(target_file)
                for source_file, target_file in zip(entries, targets)),
            "Archive media basename changed; relink would be unsafe: " + source)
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

SAVED_PATH_ALIASES = {"perfcacheclipslocation": "Cache", "cacheclippath": "Cache", "cachefileslocation": "Cache", "cachefilelocation": "Cache",
                      "colorgallerystillslocation": "Gallery", "gallerystillspath": "Gallery", "gallerystilllocation": "Gallery", "gallerystillslocation": "Gallery",
                      "proxymediapath": "Proxy", "proxymedialocation": "Proxy", "proxymediafolder": "Proxy", "perfproxymedialocation": "Proxy"}
OPTIMIZED_PATH_ALIASES = frozenset(("optimizedmediapath", "optimizedmedialocation", "optimizedmediafolder"))

def saved_working_paths(request, folder, name, project_id, temporary=False, expected_digest=None):
    """Verify the closed project's durable absolute paths using the catalog's read-only parser."""
    if temporary:
        require(re.fullmatch(re.escape(TRANSFER_PREFIX) + r"[0-9a-f]{32}", folder) and os.path.basename(name) == name,
                "Invalid temporary project database route")
        relative = os.path.relpath(request["SourceFolder"], request["LibraryPath"]).split(os.sep)
        require(len(relative) >= 4 and relative[0].lower() == "users" and relative[2].lower() == "projects",
                "Invalid project library route")
        path = os.path.join(request["LibraryPath"], *relative[:3], folder, name, "Project.db")
    else:
        path = os.path.join(request["SourceFolder"], "Project.db")
    require(unlinked_path(path) and os.path.isfile(path), "Saved isolation database unavailable")
    digest = database_digest(path)
    if expected_digest is not None:
        require(digest.lower() == expected_digest.lower(), "Original saved database changed before isolation")
    command = json.loads(require(os.environ.get("WORKFLOW_TOOL_PATH_READER"), "Saved working path reader unavailable"))
    require(isinstance(command, list) and all(isinstance(v, str) and v for v in command), "Invalid saved path reader")
    result = subprocess.run(command + ["--read-saved-working-paths", path, project_id, digest], capture_output=True,
                            text=True, encoding="utf-8", timeout=60, check=False)
    require(result.returncode == 0, "Could not verify saved working folders: " + result.stderr.strip())
    saved = json.loads(result.stdout)
    require(database_digest(path) == digest, "Saved isolation database changed while verifying")
    require(isinstance(saved, dict) and set(saved) == {"Cache", "Gallery", "Proxy"}, "Invalid saved working folder proof")
    return saved

def verify_saved_isolation(request, folder, name, project_id, paths, temporary=False, optimized_proof=None):
    saved = saved_working_paths(request, folder, name, project_id, temporary)
    optimized_proof = optimized_proof or {}
    aliases = SAVED_PATH_ALIASES
    for key, target in paths.items():
        kind = aliases.get(key.lower())
        if key.lower() in OPTIMIZED_PATH_ALIASES:
            require(optimized_proof.get(key) == target, "Resolve did not verify isolated optimized folder after reopen: " + key)
        else:
            require(kind and isinstance(saved.get(kind), str) and os.path.isabs(saved[kind]) and norm(saved[kind]) == target,
                    "Resolve did not persist isolated working folder: " + key)
    # When the API has no proxy-folder setter, unlinking protects clip bindings, but
    # an existing generation folder still cannot be handed to native deletion unisolated.
    if not any(aliases.get(key.lower()) == "Proxy" for key in paths) and saved.get("Proxy"):
        proxy = saved["Proxy"]
        require(isinstance(proxy, str) and os.path.isabs(proxy), "Saved proxy folder is not an absolute path")
        try:
            os.stat(proxy)
        except FileNotFoundError:
            pass
        else:
            raise RuntimeError("An existing proxy generation folder could not be isolated")

def optimized_isolation_proof(project, isolated):
    proof = {}
    for key, target in isolated.items():
        if key.lower() not in OPTIMIZED_PATH_ALIASES:
            continue
        value = project.GetSetting(key)
        require(isinstance(value, str) and os.path.isabs(value) and norm(value) == target,
                "Resolve did not retain isolated optimized working folder: " + key)
        proof[key] = norm(value)
    return proof


def normalized_saved_paths(saved):
    return {key: norm(value) if isinstance(value, str) and os.path.isabs(value) else value for key, value in saved.items()}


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
        if isinstance(pm, GuardedManager):
            verify_temp_project(pm, database, folder, owned_names, name, project_id)
            require(not any(proxy for _, _, proxy in clips(project)), "Temporary proxy link remained")
            require(pm.CloseProject(project), "Could not close temporary project")
            project = None
            optimized_proof = {}
            if any(key.lower() in OPTIMIZED_PATH_ALIASES for key in paths):
                open_transfer_folder(pm, database, folder)
                verify_transfer_context(pm, database, folder, owned_names)
                project = require(pm.LoadProject(name), "Could not reopen temporary optimized folder")
                verify_temp_project(pm, database, folder, owned_names, name, project_id)
                optimized_proof = optimized_isolation_proof(project, paths)
                require(not any(proxy for _, _, proxy in clips(project)), "Temporary proxy link remained")
                require(pm.CloseProject(project), "Could not close optimized proof project")
                project = None
            verify_saved_isolation(request, folder, name, project_id, paths, temporary=True, optimized_proof=optimized_proof)
        else:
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

def drp_project_name(path):
    """Resolve emits C++-style XML names with double colons; disable namespace processing."""
    with zipfile.ZipFile(path) as archive:
        entries = [e for e in archive.infolist() if e.filename == "project.xml"]
        require(len(entries) == 1 and 0 < entries[0].file_size <= 1024**3, "Missing, duplicate or oversized DRP project.xml")
        parser = xml.parsers.expat.ParserCreate()
        stack, names, name_parts = [], [], []
        def start(tag, attributes):
            require(bool(stack) or tag == "SM_Project", "Unexpected DRP project root")
            require(not (len(stack) >= 2 and stack[:2] == ["SM_Project", "ProjectName"]), "Nested project name")
            stack.append(tag)
            if stack == ["SM_Project", "ProjectName"]:
                name_parts.clear()
        def end(tag):
            if stack == ["SM_Project", "ProjectName"]:
                names.append("".join(name_parts))
            stack.pop()
        def data(value):
            if stack == ["SM_Project", "ProjectName"]:
                name_parts.append(value)
        def reject(*args):
            raise RuntimeError("DTD or external XML entity in DRP")
        parser.StartElementHandler = start
        parser.EndElementHandler = end
        parser.CharacterDataHandler = data
        parser.StartDoctypeDeclHandler = reject
        parser.ExternalEntityRefHandler = reject
        with archive.open(entries[0]) as stream:
            while True:
                block = stream.read(1024 * 1024)
                parser.Parse(block, not block)
                if not block:
                    break
        require(len(names) == 1 and bool(names[0].strip()), "DRP must contain exactly one nonempty project name")
        return names[0]


def export_named_project(pm, database, temp, project, name, work_id, request, imports):
    """Retry once on a known wrong name, only on the owned working copy, never the source."""
    scratch = tempfile.mkdtemp(prefix="verified-name-", dir=os.path.dirname(request["Snapshot"]))
    def verify(expected):
        verify_temp_project(pm, database, temp, {expected}, expected, work_id)
    def export(candidate):
        verify(name)
        require(not os.path.lexists(candidate), "DRP candidate already exists")
        require(pm.ExportProject(name, candidate, True), "Could not export relinked DRP")
        require(os.path.isfile(candidate), "DRP export is missing")
        return drp_project_name(candidate)
    candidate = os.path.join(scratch, "first.drp")
    actual = export(candidate)
    working_name = name
    if actual != name:
        verify(name)
        alternate = "__Rename_" + uuid.uuid4().hex
        require(alternate != name, "Temporary rename collision")
        if project.SetName(alternate):
            verify(alternate)
            imports[0] = (alternate, work_id)
            working_name = alternate
            if project.SetName(name):
                verify(name)
                imports[0] = (name, work_id)
                working_name = name
                if pm.SaveProject():
                    verify(name)
                    retry = os.path.join(scratch, "retry.drp")
                    actual = export(retry)
                    candidate = retry
            else:
                verify(alternate)
        else:
            verify(name)
    # Do not overwrite any existing archive output, even during a repair.
    with open(candidate, "rb") as source, open(request["Output"], "xb") as target:
        shutil.copyfileobj(source, target, 1024 * 1024)
        target.flush()
        os.fsync(target.fileno())
    require(drp_project_name(request["Output"]) == actual, "Final DRP name changed while transferring verified export")
    return working_name


def relink_media_targets(pool, groups, detailed, verify_work, verify_guard, manual_started):
    # First ordinary folder-based relink, then a separate explicit one-clip pass.
    # Both use the unchanged original basename; the latter avoids ambiguity.
    for folder, items in groups.items():
        verify_work()
        require(pool.RelinkClips(items, folder), "Resolve could not relink all clips in " + folder)
        verify_guard()
    if detailed:
        manual_started()
    for clip, binding in detailed:
        verify_work()
        folder = os.path.dirname(binding["Source"])
        require(pool.RelinkClips([clip], folder), "Resolve could not manually relink " + binding["Name"])
        verify_guard()
        require(norm(clip.GetClipProperty("File Path") or "") == binding["Source"],
                "Manual relink verification failed for " + binding["Name"])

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
        detailed = []
        manual_media = path_map(request, "ManualMedia")
        require(all(media.get(source) == target for source, target in manual_media.items()),
                "Manual relink map does not match the verified copy")
        manual_seen = set()
        source_bindings = request.get("ClipBindings")
        require(isinstance(source_bindings, list), "Original per-clip bindings unavailable")
        for original, clip, imported in match_clip_bindings(source_bindings, list(clip_rows(project))):
            target = mapped_path(original["Source"], media)
            target_proxy = mapped_path(original["Proxy"], proxy) if original["Proxy"] and request["IncludeProxy"] else ""
            binding = dict(imported, Source=target, Proxy=target_proxy)
            expected.append((clip, binding))
            matches = set(frames(original["Source"])) & manual_media.keys()
            if matches:
                manual_seen.update(matches)
                detailed.append((clip, binding))
            else:
                groups[os.path.dirname(target)].append(clip)
        require(manual_seen == set(manual_media), "Manual relink source was not found in the Media Pool")
        relink_media_targets(project.GetMediaPool(), groups, detailed, verify_work, lambda: guard(pm),
                             lambda: print("ARCHIVE_PROGRESS:ManualRelink", flush=True))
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
        original_fusion = request.get("FusionBindings")
        require(isinstance(original_fusion, list), "Original Fusion Loader bindings unavailable")
        expected_fusion = relink_fusion(project, original_fusion, path_map(request, "Fusion"), verify_work)
        match_clip_bindings(expected_bindings, list(clip_rows(project)), verify_proxy=True)
        verify_work()
        preserve_imported_gallery(pm, project, name, request, verify_work)
        update_settings(project, request, pm)
        verify_work()
        require(pm.SaveProject(), "Could not save relinked project copy")
        verify_work()
        name = export_named_project(pm, database, temp, project, name, work_id, request, imports)
        original_types = gallery_still_types(request["Snapshot"])
        output_types = gallery_still_types(request["Output"])
        require(original_types[".xml"] == output_types[".xml"] and all(output_types[key] >= number for key, number in original_types.items()),
                "Native Gallery still export lost records or images during relink")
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
        require(fusion_records(fusion_inventory(verification)[0]) == expected_fusion, "Reopened archive Fusion Loader paths do not match copied files")
        actual, actual_proxies = project_files(verification)
        expected_media = {norm(v) for v in media.values()}
        expected_proxy = {norm(v) for v in proxy.values()}
        require(set(actual) == expected_media, "Reopened archive does not reference exactly the copied media")
        require(set(actual_proxies) == expected_proxy, "Reopened archive proxy paths do not match copied proxies")
        verify_temp_project(pm, database, temp, {name, check_name}, check_name, check_id)
        if output_types:
            check_drp = os.path.join(os.path.dirname(request["Snapshot"]), "gallery-verify-" + uuid.uuid4().hex + ".drp")
            require(pm.ExportProject(check_name, check_drp, True), "Could not verify reopened Gallery")
            reopened_types = gallery_still_types(check_drp)
            require(reopened_types[".xml"] == output_types[".xml"] and all(reopened_types[k] >= n for k,n in output_types.items()),
                    "Reopened archive Gallery lost records or images")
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
            except Exception as exc:
                # A failed identity/path check must never fall back to folder deletion.
                retained.append(temp_name + ": " + str(exc))
    return {"Success": True, "Warning": "Temporary Resolve projects retained for safety: " + ", ".join(retained) if retained else None}

def database_digest(path):
    # A nonempty SQLite journal/WAL may contain state not represented by Project.db.
    def check_sidecars():
        for suffix in ("-wal", "-journal"):
            sidecar = path + suffix
            require(not os.path.exists(sidecar) or os.path.getsize(sidecar) == 0,
                    "Resolve database has uncommitted sidecar data")
    check_sidecars()
    with open(path, "rb") as file:
        before = os.fstat(file.fileno())
        actual = hashlib.file_digest(file, "sha256").hexdigest()
        after = os.fstat(file.fileno())
    latest = os.stat(path)
    require((before.st_dev, before.st_ino, before.st_size, before.st_mtime_ns) ==
            (after.st_dev, after.st_ino, after.st_size, after.st_mtime_ns) ==
            (latest.st_dev, latest.st_ino, latest.st_size, latest.st_mtime_ns),
            "Resolve database changed while calculating its checksum")
    check_sidecars()
    return actual


def try_snapshot_digest(path):
    try:
        return database_digest(path)
    except (OSError, RuntimeError):
        # Copy is still possible; a missing proof must never authorize Move.
        return None


def verify_source_database(request):
    expected = request.get("ExpectedDatabaseHash")
    require(isinstance(expected, str) and re.fullmatch(r"[a-fA-F0-9]{64}", expected),
            "Original project database checksum is missing")
    path = os.path.join(request["SourceFolder"], "Project.db")
    actual = database_digest(path)
    require(actual.lower() == expected.lower(), "Original Resolve project changed after export")

def remove_isolated(pm, request):
    """Remove only a verified project, with durable original-setting recovery information."""
    check_current(pm, request)
    original_saved = None
    if isinstance(pm, GuardedManager):
        verify_source_database(request)
        original_saved = saved_working_paths(request, "", request["SourceName"], wanted(request),
                                             expected_digest=request["ExpectedDatabaseHash"])
    project = locate(pm, request)
    if isinstance(pm, GuardedManager):
        expected_paths = require(request.get("ExpectedWorkingPaths"), "Original working folder settings are unverified")
        require(read_working_paths(project) == expected_paths, "Original Resolve working folder settings changed")
    project_id = identity(project)
    name = request["SourceName"]
    require(project_id == wanted(request) and project.GetName() == name, "Wrong source project")
    database = require(pm.GetCurrentDatabase(), "Resolve project library unavailable")
    folder = pm.GetCurrentFolder()
    names = exact_names(pm.GetProjectListInCurrentFolder())
    require(name in names, "Original project is missing from the verified inventory")
    settings = require(project.GetSetting(), "Cannot read original settings")
    original, isolated, links = {}, {}, {}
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
            isolated[key] = leaf
    restore_values = dict(original)
    if original_saved is not None:
        for key in original:
            kind = SAVED_PATH_ALIASES.get(key.lower())
            value = original_saved.get(kind) if kind else None
            # A relative or empty API getter cannot identify the original physical directory.
            if isinstance(value, str) and os.path.isabs(value):
                restore_values[key] = value
            elif kind in ("Cache", "Gallery"):
                raise RuntimeError("Original saved working folder is not an absolute path: " + key)
            elif key.lower() in OPTIMIZED_PATH_ALIASES and not os.path.isabs(original[key]):
                raise RuntimeError("Original optimized folder cannot be restored unambiguously: " + key)
    for clip, _, proxy in clips(project):
        if proxy:
            clip_id = clip.GetUniqueId()
            require(clip_id and clip_id not in links, "Cannot safely identify original proxy metadata")
            links[clip_id] = proxy
    scratch = tempfile.mkdtemp(prefix="isolated-removal-", dir=request["Scratch"])
    recovery_path = os.path.join(scratch, "original-project-settings.json")
    # Persist before the very first native mutation. The parent preserves scratch
    # on failed or uncertain native outcomes, including a helper crash.
    recovery = {"ProjectId": project_id, "ProjectName": name, "Database": database,
                "Folder": folder, "SourceFolder": request.get("SourceFolder"),
                "LibraryPath": request.get("LibraryPath"), "OriginalSettings": original,
                "OriginalSavedWorkingFolders": original_saved, "RestoreSettingValues": restore_values,
                "OriginalProxyLinks": links, "Inventory": sorted(names)}
    def record(state):
        tmp = recovery_path + "." + uuid.uuid4().hex + ".tmp"
        with open(tmp, "x", encoding="utf-8") as file:
            json.dump(dict(recovery, State=state), file, ensure_ascii=True)
            file.flush()
            os.fsync(file.fileno())
        os.replace(tmp, recovery_path)

    def verify_context():
        require(pm.GetCurrentDatabase() == database and pm.GetCurrentFolder() == folder,
                "Resolve library or source folder changed")
        guard(pm)

    def verify_inventory(expected):
        verify_context()
        require(exact_names(pm.GetProjectListInCurrentFolder()) == expected,
                "Resolve project inventory changed or could not be verified")

    def verify_current():
        verify_context()
        current = require(pm.GetCurrentProject(), "Source project is not open")
        require(identity(current) == project_id and current.GetName() == name, "Source project changed")
        return current

    def reopen():
        verify_inventory(names)
        check_current(pm, request, allow_source=True)
        p = locate(pm, request)
        require(identity(p) == project_id and p.GetName() == name, "Source project identity changed")
        verify_current()
        return p

    def verify_restored(p):
        require(all(p.GetSetting(k) == v for k, v in original.items()
                    if original_saved is None or k.lower() not in SAVED_PATH_ALIASES),
                "Original working folders could not be verified after restoration")
        observed = {}
        for clip, _, proxy in clips(p):
            if proxy:
                clip_id = clip.GetUniqueId()
                require(clip_id and clip_id not in observed, "Original proxy identity is ambiguous")
                observed[clip_id] = norm(proxy)
        require(observed == {k: norm(v) for k, v in links.items()}, "Original proxy links could not be verified after restoration")

    record("Prepared")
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
        if isinstance(pm, GuardedManager):
            verify_current()
            require(not any(proxy for _, _, proxy in clips(project)), "Original proxy link remained")
            require(pm.CloseProject(project), "Could not close source project")
            project = None
            optimized_proof = {}
            if any(key.lower() in OPTIMIZED_PATH_ALIASES for key in isolated):
                project = reopen()
                optimized_proof = optimized_isolation_proof(project, isolated)
                require(not any(proxy for _, _, proxy in clips(project)), "Original proxy link remained")
                require(pm.CloseProject(project), "Could not close optimized proof project")
                project = None
            verify_saved_isolation(request, folder, name, project_id, isolated, optimized_proof=optimized_proof)
        else:
            require(pm.CloseProject(project), "Could not close source project")
            project = reopen()
            require(all(norm(project.GetSetting(k) or "") == v for k, v in isolated.items()),
                    "Resolve did not retain isolated working folders")
            require(not any(proxy for _, _, proxy in clips(project)), "Original proxy link remained")
            verify_current()
            require(pm.CloseProject(project), "Could not close source project before deletion")
            project = None
        verify_inventory(names)
        check_current(pm, request)
        # A crash from this point onwards is ambiguous; never retry the deletion blindly.
        record("DeletePending")
        verify_inventory(names)
        check_current(pm, request)
        require(pm.DeleteProject(request["SourceName"]), "Resolve did not remove the source project")
        verify_inventory(names - {name})
        record("Deleted")
    except Exception as exc:
        # Even if the native delete call already ran, restore only if the exact
        # original inventory remains, and the same project UUID can be reopened.
        try:
            verify_inventory(names)
            current = pm.GetCurrentProject()
            if current and current.GetName() == name and identity(current) == project_id:
                project = verify_current()
            else:
                project = reopen()
            for key, value in restore_values.items():
                verify_current()
                require(project.SetSetting(key, value), "Could not restore a project setting")
                guard(pm)
            restored = set()
            for clip, _, current_proxy in clips(project):
                clip_id = clip.GetUniqueId() if links else None
                if clip_id in links:
                    verify_current()
                    if norm(current_proxy or "") != norm(links[clip_id]):
                        require(clip.LinkProxyMedia(links[clip_id]), "Could not restore proxy metadata")
                        guard(pm)
                    restored.add(clip_id)
            require(restored == set(links), "Could not restore all proxy links")
            verify_restored(project)
            verify_current()
            require(pm.SaveProject(), "Could not save restored project settings")
            require(pm.CloseProject(project), "Could not close restored project")
            project = reopen()
            verify_restored(project)
            verify_current()
            require(pm.CloseProject(project), "Could not close verified restored project")
            if original_saved is not None:
                restored_saved = saved_working_paths(request, folder, name, project_id)
                require(normalized_saved_paths(restored_saved) == normalized_saved_paths(original_saved),
                        "Original durable working folders could not be restored")
            verify_inventory(names)
            record("Restored")
        except Exception as rollback:
            # Keep durable information and stop; never remove other files if the
            # original project identity or the native result is ambiguous.
            try:
                record("RecoveryRequired")
            except Exception:
                pass
            raise RuntimeError(str(exc) + "; original settings could not be fully restored: " + str(rollback) +
                               "; recovery: " + recovery_path) from exc
        raise RuntimeError(str(exc) + "; original settings and proxy links restored and verified.") from exc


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
        deps_before = dependency_inventory(project)
        working_paths = read_working_paths(project)
        require(pm.SaveProject(), "Could not save original project")
        media, proxies, clip_bindings = snapshot_inventory(project)
        require((media, proxies, clip_bindings) == before, "Media Pool changed while preparing the source project")
        deps = dependency_inventory(project)
        require(deps == deps_before, "Additional dependencies changed while preparing source project")
        require(read_working_paths(project) == working_paths, "Working folder settings changed while preparing the source project")
        database_path = os.path.join(request["SourceFolder"], "Project.db")
        before_export = try_snapshot_digest(database_path)
        require(pm.ExportProject(project.GetName(), request["Snapshot"], True), "Could not export original DRP")
        after_export = try_snapshot_digest(database_path)
        require(os.path.isfile(request["Snapshot"]), "Source DRP is missing")
        gallery_warnings, gallery_files = gallery_export_dependencies(project, request["Snapshot"], working_paths["Gallery"])
        require(pm.CloseProject(project), "Could not close original project")
        after_close = try_snapshot_digest(database_path)
        return {"Success": True, "Media": media, "Proxies": proxies, "ClipBindings": clip_bindings, "WorkingPaths": working_paths,
                "SourceProof": {"BeforeExport": before_export, "AfterExport": after_export, "AfterClose": after_close},
                "FusionBindings": deps[0], "DependencyWarnings": sorted(set(deps[1] + gallery_warnings)),
                "SupplementalFiles": sorted(set(deps[2] + gallery_files))}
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
