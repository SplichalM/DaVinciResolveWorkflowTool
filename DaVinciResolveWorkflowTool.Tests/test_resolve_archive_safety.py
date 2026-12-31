"""Offline regression tests for the Resolve bridge; never connects to DaVinci Resolve."""
import hashlib
import importlib.util
import pathlib
import tempfile
import unittest
import uuid
from unittest.mock import patch

bridge = pathlib.Path(__file__).resolve().parents[1] / "DaVinciResolveWorkflowTool" / "Infrastructure" / "ResolveAdapter" / "ResolveArchive.py"
spec = importlib.util.spec_from_file_location("archive_bridge", bridge)
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)

SOURCE_ID = '11111111111111111111111111111111'
TEMP_ID = '22222222222222222222222222222222'
OTHER_ID = '33333333333333333333333333333333'
TRANSFER = module.TRANSFER_PREFIX + 'a' * 32

class ProjectNameExportTests(unittest.TestCase):
    @staticmethod
    def write_drp(path, name):
        from xml.sax.saxutils import escape
        import zipfile
        with zipfile.ZipFile(path, "w") as archive:
            archive.writestr("project.xml", "<SM_Project><ProjectName>" + escape(name) +
                             "</ProjectName><ListMgt::LmPowerNodeList/></SM_Project>")

    def test_native_style_xml_and_escaped_name(self):
        with tempfile.TemporaryDirectory() as folder:
            filename = pathlib.Path(folder) / "name.drp"
            self.write_drp(filename, "Český & project")
            self.assertEqual(module.drp_project_name(filename), "Český & project")

    def test_duplicate_project_name_rejected(self):
        import zipfile
        with tempfile.TemporaryDirectory() as folder:
            filename = pathlib.Path(folder) / "invalid.drp"
            with zipfile.ZipFile(filename, "w") as archive:
                archive.writestr("project.xml", "<SM_Project><ProjectName>A</ProjectName><ProjectName>B</ProjectName></SM_Project>")
            with self.assertRaises(RuntimeError):
                module.drp_project_name(filename)

    def verify_retry(self, names, expected, refuse=False):
        from unittest.mock import Mock
        with tempfile.TemporaryDirectory() as folder:
            path = pathlib.Path(folder)
            request = {"Snapshot": str(path / "source.drp"), "Output": str(path / "archive.drp")}
            project, pm = Mock(), Mock()
            current = ["Wanted"]
            def set_name(name):
                if refuse: return False
                current[0] = name
                return True
            project.SetName.side_effect = set_name
            values = iter(names)
            def export(name, output, stills):
                self.assertEqual(name, current[0])
                self.write_drp(output, next(values))
                return True
            pm.ExportProject.side_effect = export
            pm.SaveProject.return_value = True
            def verify(manager, db, temp, owned, name, pid):
                self.assertEqual(name, current[0])
                self.assertEqual(owned, {current[0]})
                self.assertEqual(pid, TEMP_ID)
            imports = [("Wanted", TEMP_ID)]
            with patch.object(module, "verify_temp_project", side_effect=verify):
                module.export_named_project(pm, {}, TRANSFER, project, "Wanted", TEMP_ID, request, imports)
            self.assertEqual(module.drp_project_name(request["Output"]), expected)
            self.assertEqual(pm.ExportProject.call_count, len(names))
            self.assertEqual(imports, [("Wanted", TEMP_ID)])
            self.assertEqual(project.SetName.call_count, 1 if refuse else 2 if len(names) == 2 else 0)

    def test_correct_name_does_not_retry(self):
        self.verify_retry(["Wanted"], "Wanted")

    def test_wrong_name_retries_once_and_uses_correct_result(self):
        self.verify_retry(["Wrong", "Wanted"], "Wanted")

    def test_second_wrong_name_is_valid_output_for_warning(self):
        self.verify_retry(["Wrong", "Actual"], "Actual")

    def test_refused_rename_retains_first_readable_export(self):
        self.verify_retry(["Wrong"], "Wrong", refuse=True)

class FakeProject:
    def __init__(self):
        self.settings = {"perfCacheClipsLocation": "shared-cache", "colorGalleryStillsLocation": "shared-gallery"}
        self.ident = TEMP_ID
        self.refuse = False
        self.name = "temporary"
        self.proxy = ""
        self.refuse_unlink = False
        self.has_clip = False
    def GetUniqueId(self):
        return self.ident
    def GetName(self):
        return self.name
    def GetSetting(self, key=None):
        return self.settings if key is None else self.settings.get(key)
    def SetSetting(self, key, value):
        if self.refuse:
            return False
        self.settings[key] = value
        return True
    def GetMediaPool(self):
        return self
    def GetRootFolder(self):
        return self
    def GetSubFolderList(self):
        return []
    def GetClipList(self):
        return [self] if self.proxy or self.has_clip else []
    def GetClipProperty(self, key=None):
        properties = {"File Path": "source.mov", "Proxy Media Path": self.proxy}
        return properties if key is None else properties.get(key)
    def LinkProxyMedia(self, path):
        self.proxy = path
        return True
    def UnlinkProxyMedia(self):
        if self.refuse_unlink:
            return False
        self.proxy = ""
        return True

class FakeManager:
    def __init__(self):
        self.project = FakeProject()
        self.current = None
        self.folder = "root"
        self.database = {"DbName": "test"}
        self.projects = ["temporary", "another-project"]
        self.deleted = []
        self.loads = 0
        self.reset = False
        self.switch = False
    def GetCurrentDatabase(self):
        return self.database
    def GotoRootFolder(self):
        self.folder = "root"
        return True
    def OpenFolder(self, name):
        self.folder = name
        return True
    def GetCurrentFolder(self):
        return self.folder
    def GetProjectListInCurrentFolder(self):
        return self.projects
    def GetFolderListInCurrentFolder(self):
        return []
    def GetCurrentProject(self):
        return self.current
    def LoadProject(self, name):
        self.loads += 1
        self.current = self.project
        if self.reset and self.loads == 2:
            self.project.settings["perfCacheClipsLocation"] = "shared-cache"
        return self.current
    def SaveProject(self):
        return True
    def CloseProject(self, project):
        assert self.current is project
        self.current = None
        if self.switch and self.loads == 2:
            self.folder = "unrelated"
        return True
    def DeleteProject(self, name):
        assert not self.current
        self.deleted.append(name)
        self.projects.remove(name)
        return True

class CleanupSafetyTests(unittest.TestCase):
    def setUp(self):
        self.scratch = tempfile.TemporaryDirectory()
        self.addCleanup(self.scratch.cleanup)
        self.pm = FakeManager()
        self.request = {"Id": SOURCE_ID, "Snapshot": str(pathlib.Path(self.scratch.name) / "source.drp")}
    def clean(self, identity=TEMP_ID):
        module.clean_import(self.pm, {"DbName": "test"}, TRANSFER, "temporary", identity, self.request, {"temporary", "another-project"})
    def test_only_exact_individual_project_deleted(self):
        self.clean()
        self.assertEqual(self.pm.deleted, ["temporary"])
        self.assertEqual(self.pm.projects, ["another-project"])
        for path in self.pm.project.settings.values():
            self.assertTrue(pathlib.Path(path).is_relative_to(self.scratch.name))
    def test_original_identity_rejected(self):
        with self.assertRaises(RuntimeError):
            self.clean(SOURCE_ID)
        self.assertFalse(self.pm.deleted)
        self.assertEqual(self.pm.loads, 0)
    def test_none_or_zero_identity_is_never_accepted(self):
        for invalid in [None, "", "None", "0" * 32, "not-a-uuid"]:
            self.pm.project.ident = invalid
            with self.assertRaises(RuntimeError):
                self.clean()
            self.assertFalse(self.pm.deleted)

    def test_unexpected_project_in_private_folder_blocks_cleanup(self):
        self.pm.projects.append("unexpected")
        with self.assertRaises(RuntimeError):
            self.clean()
        self.assertFalse(self.pm.deleted)

    def test_wrong_identity_rejected(self):
        with self.assertRaises(RuntimeError):
            self.clean(OTHER_ID)
        self.assertFalse(self.pm.deleted)
        self.assertEqual(self.pm.project.settings["perfCacheClipsLocation"], "shared-cache")
    def test_setting_rejected(self):
        self.pm.project.refuse = True
        with self.assertRaises(RuntimeError):
            self.clean()
        self.assertFalse(self.pm.deleted)
    def test_setting_reset_on_reopen(self):
        self.pm.reset = True
        with self.assertRaises(RuntimeError):
            self.clean()
        self.assertFalse(self.pm.deleted)
    def test_wrong_folder_after_close(self):
        self.pm.switch = True
        with self.assertRaises(RuntimeError):
            self.clean()
        self.assertFalse(self.pm.deleted)
    def test_different_library(self):
        self.pm.database = {"DbName": "other"}
        with self.assertRaises(RuntimeError):
            self.clean()
        self.assertFalse(self.pm.deleted)
        self.assertEqual(self.pm.loads, 0)
    def test_proxy_unlinked_before_deletion(self):
        self.pm.project.proxy = "archive/proxy.mov"
        self.clean()
        self.assertEqual(self.pm.project.proxy, "")
        self.assertEqual(self.pm.deleted, ["temporary"])
    def test_failed_proxy_unlink_retains_project(self):
        self.pm.project.proxy = "archive/proxy.mov"
        self.pm.project.refuse_unlink = True
        with self.assertRaises(RuntimeError):
            self.clean()
        self.assertFalse(self.pm.deleted)
    def remove_shared(self):
        self.pm.project.ident = SOURCE_ID
        self.pm.project.proxy = "shared-proxy.mov"
        self.pm.project.has_clip = True
        self.pm.folder = "transfer"
        request = {"Id": SOURCE_ID, "SourceName": "temporary", "Scratch": self.scratch.name}
        with patch.object(module, "locate", side_effect=lambda pm, req: pm.LoadProject(req["SourceName"])):
            module.remove_isolated(self.pm, request)

    def test_shared_move_isolates_cache_before_deleting_project(self):
        self.remove_shared()
        self.assertEqual(self.pm.deleted, ["temporary"])
        self.assertIn("another-project", self.pm.projects)
        self.assertEqual(self.pm.project.proxy, "")
        for path in self.pm.project.settings.values():
            self.assertTrue(pathlib.Path(path).is_relative_to(self.scratch.name))

    def recovery(self):
        import json
        records = list(pathlib.Path(self.scratch.name).glob("isolated-removal-*/original-project-settings.json"))
        self.assertEqual(len(records), 1)
        return json.loads(records[0].read_text(encoding="utf-8"))

    def test_refused_removal_restores_paths_and_proxy_after_reopen(self):
        original = dict(self.pm.project.settings)
        def refuse(name):
            self.assertEqual(self.recovery()["State"], "DeletePending")
            self.assertEqual(self.pm.project.proxy, "")
            self.assertNotEqual(self.pm.project.settings, original)
            return False
        self.pm.DeleteProject = refuse
        with self.assertRaisesRegex(RuntimeError, "restored and verified"):
            self.remove_shared()
        self.assertEqual(self.pm.project.settings, original)
        self.assertEqual(self.pm.project.proxy, "shared-proxy.mov")
        self.assertEqual(self.pm.projects, ["temporary", "another-project"])
        self.assertEqual(self.recovery()["State"], "Restored")
        self.assertEqual(self.recovery()["OriginalSettings"], original)
        self.assertEqual(self.recovery()["OriginalProxyLinks"], {SOURCE_ID: "shared-proxy.mov"})
        self.assertGreaterEqual(self.pm.loads, 4)

    def test_successful_response_without_removal_rolls_back(self):
        original = dict(self.pm.project.settings)
        self.pm.DeleteProject = lambda name: True
        with self.assertRaisesRegex(RuntimeError, "restored and verified"):
            self.remove_shared()
        self.assertEqual(self.pm.project.settings, original)
        self.assertEqual(self.pm.project.proxy, "shared-proxy.mov")
        self.assertEqual(self.recovery()["State"], "Restored")

    def test_exception_after_delete_attempt_with_original_remaining_rolls_back(self):
        original = dict(self.pm.project.settings)
        def fail(name):
            raise OSError("API call failed")
        self.pm.DeleteProject = fail
        with self.assertRaisesRegex(RuntimeError, "restored and verified"):
            self.remove_shared()
        self.assertEqual(self.pm.project.settings, original)
        self.assertEqual(self.pm.project.proxy, "shared-proxy.mov")

    def test_unavailable_inventory_never_confirms_removal_and_retains_recovery(self):
        original = dict(self.pm.project.settings)
        def ambiguous(name):
            self.pm.GetProjectListInCurrentFolder = lambda: None
            return True
        self.pm.DeleteProject = ambiguous
        with self.assertRaisesRegex(RuntimeError, "recovery:"):
            self.remove_shared()
        self.assertIn("temporary", self.pm.projects)
        rec = self.recovery()
        self.assertEqual(rec["State"], "RecoveryRequired")
        self.assertEqual(rec["OriginalSettings"], original)
        self.assertEqual(rec["OriginalProxyLinks"], {SOURCE_ID: "shared-proxy.mov"})

    def test_unexpected_disappearing_project_never_counts_as_success(self):
        def wrong(name):
            self.pm.projects.remove("another-project")
            return True
        self.pm.DeleteProject = wrong
        with self.assertRaisesRegex(RuntimeError, "recovery:"):
            self.remove_shared()
        self.assertEqual(self.recovery()["State"], "RecoveryRequired")
        self.assertIn("temporary", self.pm.projects)

    def test_rollback_failure_retains_original_recovery_record(self):
        original = dict(self.pm.project.settings)
        def refuse(name):
            self.pm.project.refuse = True
            return False
        self.pm.DeleteProject = refuse
        with self.assertRaisesRegex(RuntimeError, "recovery:"):
            self.remove_shared()
        rec = self.recovery()
        self.assertEqual(rec["State"], "RecoveryRequired")
        self.assertEqual(rec["OriginalSettings"], original)
        self.assertEqual(rec["OriginalProxyLinks"], {SOURCE_ID: "shared-proxy.mov"})

    def test_recovery_record_exists_before_first_setting_mutation(self):
        setter = self.pm.project.SetSetting
        def verify_before(key, value):
            self.assertEqual(self.recovery()["State"], "Prepared")
            return setter(key, value)
        self.pm.project.SetSetting = verify_before
        self.remove_shared()
        self.assertEqual(self.recovery()["State"], "Deleted")

    def test_source_move_without_cache_setting_never_deletes_project(self):
        del self.pm.project.settings["perfCacheClipsLocation"]
        with self.assertRaises(RuntimeError):
            self.remove_shared()
        self.assertEqual(self.pm.deleted, [])

    def test_saved_isolation_accepts_optimized_only_with_exact_reopened_api_proof(self):
        root = pathlib.Path(self.scratch.name)
        cache, gallery, optimized = (str(root / name) for name in ("cache", "gallery", "optimized"))
        paths = {"perfCacheClipsLocation": module.norm(cache), "colorGalleryStillsLocation": module.norm(gallery),
                 "optimizedMediaLocation": module.norm(optimized)}
        self.pm.project.settings["optimizedMediaLocation"] = optimized
        with patch.object(module, "saved_working_paths", return_value={"Cache": cache, "Gallery": gallery, "Proxy": None}):
            with self.assertRaisesRegex(RuntimeError, "optimized folder"):
                module.verify_saved_isolation(self.request, TRANSFER, "temporary", TEMP_ID, paths)
            proof = module.optimized_isolation_proof(self.pm.project, paths)
            module.verify_saved_isolation(self.request, TRANSFER, "temporary", TEMP_ID, paths, optimized_proof=proof)
            self.pm.project.settings["optimizedMediaLocation"] = str(root / "different")
            with self.assertRaisesRegex(RuntimeError, "optimized working folder"):
                module.optimized_isolation_proof(self.pm.project, paths)

    def test_guarded_rollback_restores_durable_absolute_cache_not_relative_getter(self):
        root = pathlib.Path(self.scratch.name)
        cache, gallery = str(root / "original-cache"), str(root / "original-gallery")
        self.pm.project.ident = SOURCE_ID
        self.pm.project.settings = {"perfCacheClipsLocation": "CacheClip", "colorGalleryStillsLocation": "Gallery"}
        self.pm.project.proxy = "shared-proxy.mov"
        self.pm.project.has_clip = True
        self.pm.folder = "transfer"
        guarded = object.__new__(module.GuardedManager)
        guarded.raw, guarded.database, guarded.library = self.pm, self.pm.database, str(root)
        guarded.guard = lambda: None
        self.pm.DeleteProject = lambda name: False
        original_saved = {"Cache": cache, "Gallery": gallery, "Proxy": None}
        def saved(*args, **kwargs):
            if kwargs.get("expected_digest"): return original_saved
            return {"Cache": self.pm.project.settings["perfCacheClipsLocation"], "Gallery": self.pm.project.settings["colorGalleryStillsLocation"], "Proxy": None}
        request = {"Id": SOURCE_ID, "SourceName": "temporary", "Scratch": self.scratch.name,
                   "SourceFolder": str(root), "LibraryPath": str(root), "ExpectedDatabaseHash": "a" * 64,
                   "ExpectedWorkingPaths": {"Cache": "CacheClip"}}
        with patch.object(module, "locate", side_effect=lambda pm, req: pm.LoadProject(req["SourceName"])), \
             patch.object(module, "verify_source_database"), patch.object(module, "read_working_paths", return_value={"Cache": "CacheClip"}), \
             patch.object(module, "saved_working_paths", side_effect=saved):
            with self.assertRaisesRegex(RuntimeError, "restored and verified"):
                module.remove_isolated(guarded, request)
        self.assertEqual(self.pm.project.settings["perfCacheClipsLocation"], cache)
        self.assertEqual(self.pm.project.settings["colorGalleryStillsLocation"], gallery)
        self.assertEqual(self.pm.project.proxy, "shared-proxy.mov")
        self.assertEqual(self.recovery()["OriginalSavedWorkingFolders"], original_saved)
        self.assertEqual(self.recovery()["State"], "Restored")

    def test_isolated_move_redirects_all_aliases_and_preserves_outside_files(self):
        outer = pathlib.Path(self.scratch.name) / "external"
        outer.mkdir()
        marker = outer / "other-project-cache"
        marker.write_text("unchanged", encoding="utf-8")
        self.pm.project.settings.update({"perfCacheClipsLocation": str(outer),
                                         "cacheClipPath": str(outer),
                                         "proxyMediaPath": str(outer),
                                         "optimizedMediaPath": str(outer)})
        original_delete = self.pm.DeleteProject
        def delete(name):
            self.assertTrue(all(pathlib.Path(p).is_relative_to(self.scratch.name) and not
                                pathlib.Path(p).is_relative_to(outer) for p in self.pm.project.settings.values()))
            return original_delete(name)
        self.pm.DeleteProject = delete
        self.remove_shared()
        self.assertEqual(self.pm.deleted, ["temporary"])
        self.assertEqual(marker.read_text(encoding="utf-8"), "unchanged")

    def test_shared_move_setting_reset_does_not_delete_project(self):
        self.pm.reset = True
        with self.assertRaises(RuntimeError):
            self.remove_shared()
        self.assertFalse(self.pm.deleted)
        self.assertEqual(self.pm.project.settings["perfCacheClipsLocation"], "shared-cache")
        self.assertEqual(self.pm.project.settings["colorGalleryStillsLocation"], "shared-gallery")
        self.assertEqual(self.pm.project.proxy, "shared-proxy.mov")

    def test_missing_gallery_setting(self):
        del self.pm.project.settings["colorGalleryStillsLocation"]
        with self.assertRaises(RuntimeError):
            self.clean()
        self.assertFalse(self.pm.deleted)

class FusionDependencyTests(unittest.TestCase):
    class Input:
        def __init__(self, dynamic=False): self.dynamic = dynamic
        def GetAttrs(self): return {"INPS_ID":"Clip","INPID_InputControl":"ClipControl"}
        def GetConnectedOutput(self): return None
        def GetExpression(self): return "some_expression" if self.dynamic else None
        def GetKeyFrames(self): return {}
    class Tool:
        def __init__(self, path, dynamic=False, length=1):
            self.path = path; self.inp = FusionDependencyTests.Input(dynamic); self.length = length
        def GetAttrs(self): return {"TOOLS_RegID":"Loader","TOOLS_Name":"Loader1", "TOOLST_Clip_Name":{1:self.path},
            "TOOLST_AltClip_Name":{1:""}, "TOOLIT_Clip_Length":{1:self.length}}
        def GetInputList(self): return {1:self.inp}
        def GetInput(self, name, time): return self.path
        def SetInput(self, name, path, time): self.path = path
    class Comp:
        def __init__(self, tool): self.tool = tool
        def GetToolList(self, selected): return {1:self.tool}
        def MapPath(self, path): return path
        def Lock(self): pass
        def Unlock(self): pass
    class Item:
        def __init__(self, comp): self.comp=comp
        def GetFusionCompCount(self): return 1
        def GetFusionCompByIndex(self, i): return self.comp
        def GetName(self): return "clip"
        def GetStart(self): return 1
        def GetEnd(self): return 10
    class Timeline:
        def __init__(self,item): self.item=item
        def GetName(self): return "tl"
        def GetTrackCount(self, typ): return 1
        def GetItemListInTrack(self, typ, track): return [self.item]
    class Project:
        def __init__(self, timeline): self.timeline=timeline
        def GetTimelineCount(self): return 1
        def GetTimelineByIndex(self, i): return self.timeline
    def fixture(self, path, dynamic=False, length=1):
        tool=self.Tool(path,dynamic,length)
        return self.Project(self.Timeline(self.Item(self.Comp(tool)))),tool
    def test_static_loader_inventory_and_relink(self):
        with tempfile.TemporaryDirectory() as tmp:
            src=pathlib.Path(tmp)/"source.png";dst=pathlib.Path(tmp)/"archive.png"
            src.write_bytes(b"fixture");dst.write_bytes(src.read_bytes())
            project,tool=self.fixture(str(src))
            rows,warnings,extra=module.fusion_inventory(project)
            original=module.fusion_records(rows)
            self.assertEqual(len(original),1);self.assertFalse(warnings)
            expected=module.relink_fusion(project,original,{module.norm(str(src)):module.norm(str(dst))},lambda:None)
            self.assertEqual(expected,module.fusion_records(module.fusion_inventory(project)[0]))
            self.assertEqual(module.norm(tool.path),module.norm(str(dst)))
    def test_loader_changed_before_relink_stops(self):
        with tempfile.TemporaryDirectory() as tmp:
            src=pathlib.Path(tmp)/"source.png";dst=pathlib.Path(tmp)/"archive.png"
            src.write_bytes(b"fixture");dst.write_bytes(b"changed")
            project,tool=self.fixture(str(src))
            original=module.fusion_records(module.fusion_inventory(project)[0])
            tool.path=str(dst)
            with self.assertRaises(RuntimeError):module.relink_fusion(project,original,{},lambda:None)
    def test_dynamic_or_multiframe_loader_never_silently_complete(self):
        with tempfile.TemporaryDirectory() as tmp:
            src=pathlib.Path(tmp)/"source.png";src.write_bytes(b"fixture")
            for dynamic,length in ((True,1),(False,10)):
                project,_=self.fixture(str(src),dynamic,length)
                rows,warnings,_=module.fusion_inventory(project)
                self.assertFalse(rows);self.assertTrue(warnings)
    def test_gallery_copies_only_exact_still_in_album_structure(self):
        with tempfile.TemporaryDirectory() as tmp:
            root=pathlib.Path(tmp);source=root/"shared";target=root/"archive"
            album=source/"album";album.mkdir(parents=True)
            ident=str(uuid.uuid4());other=str(uuid.uuid4())
            original=album/(ident+".dpx");original.write_bytes(b"synthetic still")
            unrelated=album/(other+".dpx");unrelated.write_bytes(b"other")
            module.copy_gallery_assets(str(source),str(target),{ident})
            self.assertEqual((target/"album"/original.name).read_bytes(),original.read_bytes())
            self.assertFalse((target/"album"/unrelated.name).exists())
            with self.assertRaises((RuntimeError,FileExistsError)):
                module.copy_gallery_assets(str(source),str(target),{ident})
            self.assertEqual(unrelated.read_bytes(),b"other")
    def test_ambiguous_gallery_stills_fail_closed(self):
        with tempfile.TemporaryDirectory() as tmp:
            root=pathlib.Path(tmp);source=root/"gallery";ident=str(uuid.uuid4())
            for album in ("a","b"):
                f=source/album/(ident+".dpx");f.parent.mkdir(parents=True);f.write_bytes(b"synthetic")
            with self.assertRaises(RuntimeError):module.copy_gallery_assets(str(source),str(root/"archive"),{ident})
    def test_font_face_checksum_metadata_and_restricted_permission(self):
        import struct
        with tempfile.TemporaryDirectory() as tmp:
            p=pathlib.Path(tmp)/"fixture.ttf"
            family="Fixture Sans".encode("utf-16-be");style="Regular".encode("utf-16-be")
            names=struct.pack(">HHH",0,2,30)+struct.pack(">HHHHHH",3,1,1033,1,len(family),0)+struct.pack(">HHHHHH",3,1,1033,2,len(style),len(family))+family+style
            def fixture(fs_type):
                os2=bytes(8)+struct.pack(">H",fs_type)
                header=bytes([0,1,0,0])+struct.pack(">HHHH",2,0,0,0)
                table=struct.pack(">4sIII",b"OS/2",0,44,len(os2))+struct.pack(">4sIII",b"name",0,44+len(os2),len(names))
                p.write_bytes(header+table+os2+names)
            fixture(0)
            self.assertTrue(module.font_matches(str(p),"Fixture Sans","Regular"))
            self.assertFalse(module.font_matches(str(p),"Fixture Sans","Bold"))
            fixture(2)
            self.assertFalse(module.font_matches(str(p),"Fixture Sans","Regular"))
    def test_linked_audio_is_copied_but_requires_verification(self):
        import json
        with tempfile.TemporaryDirectory() as tmp:
            source=pathlib.Path(tmp)/"linked.wav";source.write_bytes(b"fixture")
            warnings,extra=set(),set()
            module.linked_audio(json.dumps({"linked_audio":{"1":{"path":str(source)}}}),"clip",warnings,extra)
            self.assertEqual(extra,{module.norm(str(source))});self.assertTrue(warnings)

class ArchiveRelinkPathTests(unittest.TestCase):
    def test_exact_basename_in_separate_collision_folder(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = pathlib.Path(tmp)
            source = root / "source" / "same.mov"
            target = root / "archive" / "files_with_same_name" / "same.mov"
            target.parent.mkdir(parents=True)
            target.write_bytes(b"fixture")
            self.assertEqual(module.mapped_path(str(source), {module.norm(str(source)): module.norm(str(target))}), module.norm(str(target)))

    def test_renamed_media_refused(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = pathlib.Path(tmp)
            source, target = root / "same.mov", root / "same_1.mov"
            target.write_bytes(b"fixture")
            with self.assertRaisesRegex(RuntimeError, "basename changed"):
                module.mapped_path(str(source), {module.norm(str(source)): module.norm(str(target))})

class ManualRelinkTests(unittest.TestCase):
    def test_normal_pass_then_individual_exact_folder_pass(self):
        from unittest.mock import Mock
        import os
        with tempfile.TemporaryDirectory() as tmp:
            root = pathlib.Path(tmp)
            normal, first, second = Mock(), Mock(), Mock()
            locations = [root / "ordinary", root / "External Media" / "first", root / "External Media" / "second"]
            names = ["normal.mov", "same.mov", "same.mov"]
            targets = [module.norm(str(location / name)) for location, name in zip(locations, names)]
            clips = [normal, first, second]
            calls = []
            pool = Mock()
            def relink(items, folder):
                calls.append((list(items), module.norm(folder)))
                for item in items:
                    pos = clips.index(item)
                    item.GetClipProperty.return_value = str(pathlib.Path(folder) / names[pos])
                return True
            pool.RelinkClips.side_effect = relink
            module.relink_media_targets(pool, {os.path.dirname(targets[0]): [normal]},
                [(first, {"Source": targets[1], "Name": names[1]}), (second, {"Source": targets[2], "Name": names[2]})],
                lambda: None, lambda: None, lambda: calls.append("manual"))
            self.assertEqual(calls, [([normal], module.norm(str(locations[0]))), "manual",
                ([first], module.norm(str(locations[1]))), ([second], module.norm(str(locations[2])))])

    def test_manual_relink_wrong_destination_rejected_even_when_api_reports_success(self):
        from unittest.mock import Mock
        with tempfile.TemporaryDirectory() as tmp:
            clip, pool = Mock(), Mock()
            pool.RelinkClips.return_value = True
            clip.GetClipProperty.return_value = str(pathlib.Path(tmp) / "old" / "file.mov")
            expected = module.norm(str(pathlib.Path(tmp) / "new" / "file.mov"))
            with self.assertRaisesRegex(RuntimeError, "Manual relink verification failed"):
                module.relink_media_targets(pool, {}, [(clip, {"Source": expected, "Name": "file.mov"})],
                                            lambda: None, lambda: None, lambda: None)

class ClipBindingTests(unittest.TestCase):
    def binding(self, id, proxy, name="same.mov", bin_name="Camera", source="same.mov"):
        return {"Id": id, "Bin": [bin_name], "Name": name, "Source": source, "Proxy": proxy,
                "Attributes": ["Video", "0", "100"]}
    def rows(self, *bindings):
        return [(object(), b) for b in bindings]
    def test_snapshot_keeps_each_occurrence_but_deduplicates_transfer_paths(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = pathlib.Path(tmp)
            first, second = FakeProject(), FakeProject()
            first.ident, second.ident = "clip-one", "clip-two"
            first.name = second.name = "same.mov"
            source = str(root / "same.mov")
            p1, p2 = str(root / "proxy1.mov"), str(root / "proxy2.mov")
            first.GetClipProperty = lambda *_: {"File Path": source, "Proxy Media Path": p1}
            second.GetClipProperty = lambda *_: {"File Path": source, "Proxy Media Path": p2}
            project = FakeProject()
            project.GetClipList = lambda: [first, second]
            media, proxies, bindings = module.snapshot_inventory(project)
            self.assertEqual(len(media), 1)
            self.assertEqual(len(proxies), 2)
            self.assertEqual(len(bindings), 2)
            self.assertEqual({b["Id"] for b in bindings}, {"clip-one", "clip-two"})

    def test_duplicates_with_stable_identity_keep_different_proxies(self):
        first = self.binding("one", "proxy1.mov")
        second = self.binding("two", "proxy2.mov")
        matches = module.match_clip_bindings([first, second], self.rows(second, first), verify_proxy=True)
        self.assertEqual(len(matches), 2)
        self.assertTrue(all(original["Id"] == actual["Id"] for original, _, actual in matches))
    def test_swapped_proxies_with_same_total_path_set_rejected(self):
        first = self.binding("one", "proxy1.mov")
        second = self.binding("two", "proxy2.mov")
        with self.assertRaises(RuntimeError):
            module.match_clip_bindings([first, second], self.rows(dict(first, Proxy=second["Proxy"]), dict(second, Proxy=first["Proxy"])), True)
    def test_missing_duplicate_rejected(self):
        first = self.binding("one", "")
        second = self.binding("two", "")
        with self.assertRaises(RuntimeError):
            module.match_clip_bindings([first, second], self.rows(first), True)
    def test_distinct_bins_match_even_if_import_regenerates_ids(self):
        first = self.binding("one", "proxy1.mov", bin_name="A")
        second = self.binding("two", "proxy2.mov", bin_name="B")
        self.assertEqual(len(module.match_clip_bindings([first, second],
            self.rows(dict(second, Id="new2"), dict(first, Id="new1")), True)), 2)
    def test_preserved_clip_ids_cannot_swap_bins(self):
        first = self.binding("one", "proxy1.mov", bin_name="A")
        second = self.binding("two", "proxy2.mov", bin_name="B")
        with self.assertRaises(RuntimeError):
            module.match_clip_bindings([first, second], self.rows(dict(first, Id="two"), dict(second, Id="one")), True)

    def test_ambiguous_regenerated_ids_with_differing_proxies_rejected(self):
        first = self.binding("one", "proxy1.mov")
        second = self.binding("two", "proxy2.mov")
        with self.assertRaises(RuntimeError):
            module.match_clip_bindings([first, second], self.rows(dict(first, Id="new1"), dict(second, Id="new2")), True)
    def test_identical_duplicate_with_same_proxy_remains_valid(self):
        first = self.binding("one", "proxy.mov")
        second = self.binding("two", "proxy.mov")
        self.assertEqual(len(module.match_clip_bindings([first, second], self.rows(dict(first, Id="new1"), dict(second, Id="new2")), True)), 2)

class ColorDependencyTests(unittest.TestCase):
    def test_native_resolve_effects_are_not_external_dependencies(self):
        for name in ("Color Space Transform", "Film Look Creator", "Light Rays", "Film Grain", "Glow"):
            self.assertIsNone(module.color_plugin_warning("OFX: " + name, "Timeline/clip"))
    def test_unknown_or_file_backed_effect_remains_a_dependency(self):
        for name in ("OFX: Third Party", "OFX: DCTL", "OFX: OCIO File Transform", "OFX: Light Rays Pro", "Custom Fuse"):
            self.assertIn("requires target installation", module.color_plugin_warning(name, "Timeline/clip"))

class WorkingPathTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = pathlib.Path(self.temp.name)
        self.project = FakeProject()
        self.project.settings = {"perfCacheClipsLocation": str(self.root / "current-cache"),
                                 "colorGalleryStillsLocation": str(self.root / "gallery"),
                                 "proxyMediaPath": str(self.root / "proxy")}
    def test_reads_current_settings_directly_and_detects_changes(self):
        first = module.read_working_paths(self.project)
        self.assertEqual(first["Cache"], module.norm(str(self.root / "current-cache")))
        self.assertTrue(first["ProxyKnown"])
        self.project.settings["perfCacheClipsLocation"] = str(self.root / "new-cache")
        self.assertNotEqual(module.read_working_paths(self.project), first)
    def test_missing_setting_is_exposed_for_database_fallback_but_conflict_rejected(self):
        del self.project.settings["perfCacheClipsLocation"]
        self.assertIsNone(module.read_working_paths(self.project)["Cache"])
        self.project.settings["perfCacheClipsLocation"] = str(self.root / "one")
        self.project.settings["cacheClipPath"] = str(self.root / "two")
        with self.assertRaises(RuntimeError):
            module.read_working_paths(self.project)
    def test_unknown_proxy_path_never_reuses_offline_value(self):
        del self.project.settings["proxyMediaPath"]
        paths = module.read_working_paths(self.project)
        self.assertFalse(paths["ProxyKnown"])
        self.assertIsNone(paths["Proxy"])

class MediaInventorySafetyTests(unittest.TestCase):
    def test_explicit_empty_media_pool_is_valid(self):
        project = FakeProject()
        self.assertEqual(module.snapshot_inventory(project), ([], [], []))

    def test_none_or_false_folder_list_is_not_empty(self):
        for value in (None, False, {}):
            project = FakeProject()
            project.GetSubFolderList = lambda: value
            with self.assertRaises(RuntimeError):
                module.snapshot_inventory(project)

    def test_none_or_false_clip_list_is_not_empty(self):
        for value in (None, False, {}):
            project = FakeProject()
            project.GetClipList = lambda: value
            with self.assertRaises(RuntimeError):
                module.snapshot_inventory(project)

    def test_failed_clip_properties_are_not_ignored(self):
        project = FakeProject()
        project.has_clip = True
        project.GetClipProperty = lambda *_: None
        with self.assertRaises(RuntimeError):
            module.snapshot_inventory(project)

    def test_nested_failed_folder_never_disappears_silently(self):
        project = FakeProject()
        nested = FakeProject()
        nested.GetClipList = lambda: None
        project.GetSubFolderList = lambda: [nested]
        with self.assertRaises(RuntimeError):
            module.snapshot_inventory(project)

    def test_snapshot_failure_precedes_save(self):
        pm = FakeManager()
        pm.project.ident = SOURCE_ID
        pm.project.GetClipList = lambda: None
        pm.SaveProject = lambda: self.fail("Save attempted after failed inventory")
        request = {"Action": "snapshot", "Id": SOURCE_ID, "SourceName": "temporary"}
        with patch.object(module, "locate", side_effect=lambda manager, req: manager.LoadProject(req["SourceName"])):
            with self.assertRaises(RuntimeError):
                module.run_action(pm, request)
        self.assertFalse(pm.deleted)

class SnapshotDatabaseProofTests(unittest.TestCase):
    def run_snapshot(self, mutation=None):
        with tempfile.TemporaryDirectory() as folder:
            root = pathlib.Path(folder)
            db = root / "Project.db"
            db.write_bytes(b"version A")
            request = {"Action": "snapshot", "Id": SOURCE_ID, "SourceName": "temporary",
                       "SourceFolder": str(root), "Snapshot": str(root / "source.drp")}
            pm = FakeManager()
            pm.project.ident = SOURCE_ID
            actual_close = pm.CloseProject
            def export(name, path, stills):
                pathlib.Path(path).write_bytes(b"export version A")
                if mutation == "during export":
                    db.write_bytes(b"version B")
                return True
            def close(project):
                if mutation == "during close":
                    db.write_bytes(b"version B")
                return actual_close(project)
            pm.ExportProject = export
            pm.CloseProject = close
            if mutation == "wal":
                (root / "Project.db-wal").write_bytes(b"pending")
            with patch.object(module, "locate", side_effect=lambda manager, req: manager.LoadProject(req["SourceName"])), \
                 patch.object(module, "dependency_inventory", return_value=([], [], [])), \
                 patch.object(module, "read_working_paths", return_value={"Gallery": str(root)}), \
                 patch.object(module, "gallery_export_dependencies", return_value=([], [])):
                result = module.run_action(pm, request)
            self.assertTrue(result["Success"])
            self.assertFalse(pm.deleted)
            return result["SourceProof"]

    def test_hash_captured_around_export_and_close(self):
        expected = hashlib.sha256(b"version A").hexdigest()
        self.assertEqual(self.run_snapshot(), {"BeforeExport": expected, "AfterExport": expected, "AfterClose": expected})

    def test_change_during_export_detected(self):
        proof = self.run_snapshot("during export")
        self.assertNotEqual(proof["BeforeExport"], proof["AfterExport"])

    def test_change_during_close_detected(self):
        proof = self.run_snapshot("during close")
        self.assertEqual(proof["BeforeExport"], proof["AfterExport"])
        self.assertNotEqual(proof["BeforeExport"], proof["AfterClose"])

    def test_pending_wal_cannot_prove_source(self):
        self.assertEqual(self.run_snapshot("wal"), {"BeforeExport": None, "AfterExport": None, "AfterClose": None})

class TransferIdentityTests(unittest.TestCase):
    def setUp(self):
        self.pm = FakeManager()
        self.db = self.pm.database
        self.folders = {"__WorkflowTool_ArchiveTransfer": ["old-project"]}
        self.pm.GetFolderListInCurrentFolder = lambda: list(self.folders) if self.pm.folder == "root" else []
        self.pm.GetProjectListInCurrentFolder = lambda: self.folders.get(self.pm.folder, [])
        def create(name):
            self.folders[name] = []
            return True
        self.pm.CreateFolder = create
        def do_import(_, name):
            self.folders[self.pm.folder].append(name)
            self.pm.project.name = name
            return True
        self.pm.ImportProject = do_import

    def test_new_unique_folder_never_reuses_previous_container(self):
        first = module.create_transfer_folder(self.pm, self.db)
        second = module.create_transfer_folder(self.pm, self.db)
        self.assertNotEqual(first, second)
        self.assertEqual(self.folders["__WorkflowTool_ArchiveTransfer"], ["old-project"])
        self.assertEqual(self.folders[first], [])
        self.assertEqual(self.folders[second], [])

    def test_uuid_collision_refuses_to_use_existing_folder(self):
        self.folders[TRANSFER] = []
        with patch.object(module.uuid, "uuid4", return_value=uuid.UUID("a" * 32)):
            with self.assertRaises(RuntimeError):
                module.create_transfer_folder(self.pm, self.db)
        self.assertFalse(self.pm.deleted)

    def test_import_must_have_independent_uuid_and_exact_name(self):
        folder = module.create_transfer_folder(self.pm, self.db)
        project, identity = module.import_owned(self.pm, self.db, folder, "fake.drp", "working", set(), {SOURCE_ID})
        self.assertEqual(identity, TEMP_ID)
        self.assertEqual(project.GetName(), "working")

    def test_import_rejects_source_or_previous_uuid(self):
        folder = module.create_transfer_folder(self.pm, self.db)
        self.pm.project.ident = SOURCE_ID
        with self.assertRaises(RuntimeError):
            module.import_owned(self.pm, self.db, folder, "fake.drp", "working", set(), {SOURCE_ID})
        self.assertFalse(self.pm.deleted)

    def test_import_rejects_unexpected_folder_contents(self):
        folder = module.create_transfer_folder(self.pm, self.db)
        self.folders[folder].append("unexpected")
        with self.assertRaises(RuntimeError):
            module.import_owned(self.pm, self.db, folder, "fake.drp", "working", set(), {SOURCE_ID})
        self.assertFalse(self.pm.deleted)

class LibraryGuardTests(unittest.TestCase):
    def setUp(self):
        self.scratch = tempfile.TemporaryDirectory()
        self.addCleanup(self.scratch.cleanup)
        root = pathlib.Path(self.scratch.name)
        self.speed = root / "speed"
        self.local = root / "local"
        self.speed.mkdir()
        self.local.mkdir()
        self.registry = root / "dblist.conf"
        def entry(name, path):
            value = str(path)
            if path.drive:
                value = value.replace(":", "", 1)
            return name + ":" + value + ":*:::DISK\n"
        self.registry.write_text(entry("SPEED", self.speed) + entry("Local Database", self.local), encoding="utf-8")
        self.addCleanup(patch.stopall)
        patch.object(module, "preference_files", return_value=[str(self.registry)]).start()
        self.pm = FakeManager()
        self.expected = {"DbName": "SPEED", "DbType": "Disk"}
        self.other = {"DbName": "Local Database", "DbType": "Disk"}
        self.pm.database = self.other
        self.pm.GetDatabaseList = lambda: [self.expected, self.other]
        self.switches = []
        def switch(database):
            self.switches.append(database)
            self.pm.database = database
            return True
        self.pm.SetCurrentDatabase = switch
        source = self.speed / "Users" / "guest" / "Projects" / "Nested" / "Original"
        source.mkdir(parents=True)
        (source / "Project.db").write_bytes(b"synthetic database")
        self.request = {"LibraryPath": str(self.speed), "SourceFolder": str(source), "Id": SOURCE_ID,
                        "SourceName": "temporary", "ExpectedDatabase": None}

    def select_registered_root_child(self):
        projects = self.speed / "Resolve Projects"
        source = projects / "Users" / "guest" / "Projects" / "Nested" / "Original"
        source.mkdir(parents=True)
        (source / "Project.db").write_bytes(b"synthetic database")
        self.request.update(LibraryPath=str(projects), SourceFolder=str(source))
        return projects

    def test_catalog_resolve_projects_directory_maps_to_registered_root(self):
        projects = self.select_registered_root_child()
        self.assertEqual(module.registered_database(str(projects)), self.expected)
        self.assertEqual(module.source_route(self.request), ["Nested"])
        self.pm.database = self.expected
        status = module.check_library(self.pm, self.request)
        self.assertFalse(status["SwitchRequired"])
        guarded = module.GuardedManager(self.pm, self.request)
        self.assertEqual(guarded.GetCurrentDatabase(), self.expected)
        self.assertEqual(self.switches, [])

    def test_arbitrary_child_of_registered_library_is_not_a_library(self):
        child = self.speed / "Unrelated"
        (child / "Users").mkdir(parents=True)
        with self.assertRaises(RuntimeError):
            module.registered_database(str(child))

    def test_ambiguous_root_and_child_registrations_are_rejected(self):
        projects = self.select_registered_root_child()
        with self.registry.open("a", encoding="utf-8") as registry:
            value = str(projects)
            if projects.drive:
                value = value.replace(":", "", 1)
            registry.write("Duplicate:" + value + ":*:::DISK\n")
        with self.assertRaises(RuntimeError):
            module.check_library(self.pm, self.request)
        self.assertEqual(self.switches, [])

    def test_read_only_preflight_reports_switch_without_changing_anything(self):
        status = module.check_library(self.pm, self.request)
        self.assertTrue(status["SwitchRequired"])
        self.assertEqual(status["CurrentDatabaseName"], "Local Database")
        self.assertEqual(status["Database"], self.expected)
        self.assertEqual(self.switches, [])
        self.assertEqual(self.pm.database, self.other)
        self.assertEqual(self.pm.loads, 0)
        self.assertEqual(self.pm.deleted, [])

    def test_later_action_cannot_switch_without_preflight_confirmation(self):
        with self.assertRaises(RuntimeError):
            module.GuardedManager(self.pm, self.request)
        self.assertEqual(self.switches, [])
        self.assertEqual(self.pm.deleted, [])

    def test_selects_configured_library_and_expected_route(self):
        guarded = module.GuardedManager(self.pm, self.request, allow_switch=True)
        self.assertEqual(self.switches, [self.expected])
        self.assertEqual(guarded.GetCurrentDatabase(), self.expected)
        self.assertEqual(module.source_route(self.request), ["Nested"])
        self.pm.project.ident = SOURCE_ID
        module.locate(guarded, self.request)
        self.assertEqual(self.pm.folder, "Nested")

    def test_already_selected_library_does_not_switch(self):
        self.pm.database = self.expected
        module.GuardedManager(self.pm, self.request, allow_switch=True)
        self.assertEqual(self.switches, [])

    def test_refuses_to_close_a_different_open_edit(self):
        self.pm.current = self.pm.project
        with self.assertRaises(RuntimeError):
            module.GuardedManager(self.pm, self.request, allow_switch=True)
        self.assertEqual(self.switches, [])
        self.assertIs(self.pm.current, self.pm.project)

    def test_mid_action_switch_prevents_next_api_call(self):
        guarded = module.GuardedManager(self.pm, self.request, allow_switch=True)
        self.pm.database = self.other
        with self.assertRaises(RuntimeError):
            guarded.DeleteProject("temporary")
        self.assertEqual(self.pm.deleted, [])

    def test_original_library_identity_is_preserved_between_calls(self):
        self.request["ExpectedDatabase"] = self.other
        with self.assertRaises(RuntimeError):
            module.GuardedManager(self.pm, self.request, allow_switch=True)
        self.assertEqual(self.switches, [])

    def test_registration_change_prevents_next_api_call(self):
        guarded = module.GuardedManager(self.pm, self.request, allow_switch=True)
        self.registry.write_text("invalid", encoding="utf-8")
        with self.assertRaises(RuntimeError):
            guarded.DeleteProject("temporary")
        self.assertEqual(self.pm.deleted, [])

    def test_switch_confirmation_is_required(self):
        self.pm.SetCurrentDatabase = lambda _: True
        with self.assertRaises(RuntimeError):
            module.GuardedManager(self.pm, self.request, allow_switch=True)
        self.assertEqual(self.pm.deleted, [])

    def test_changed_live_working_folder_blocks_native_removal(self):
        guarded = module.GuardedManager(self.pm, self.request, allow_switch=True)
        self.pm.project.ident = SOURCE_ID
        self.pm.project.settings = {"perfCacheClipsLocation": str(self.speed / "cache"),
                                    "colorGalleryStillsLocation": str(self.speed / "gallery")}
        self.request["ExpectedWorkingPaths"] = module.read_working_paths(self.pm.project)
        path = pathlib.Path(self.request["SourceFolder"]) / "Project.db"
        self.request["ExpectedDatabaseHash"] = hashlib.sha256(path.read_bytes()).hexdigest()
        self.pm.project.settings["perfCacheClipsLocation"] = str(self.local / "changed")
        before = dict(self.pm.project.settings)
        with self.assertRaises(RuntimeError):
            module.remove_isolated(guarded, self.request)
        self.assertEqual(self.pm.deleted, [])
        self.assertEqual(self.pm.project.settings, before)

    def test_source_database_rechecked_before_native_removal(self):
        path = pathlib.Path(self.request["SourceFolder"]) / "Project.db"
        self.request["ExpectedDatabaseHash"] = hashlib.sha256(path.read_bytes()).hexdigest().upper()
        module.verify_source_database(self.request)
        path.write_bytes(b"changed")
        with self.assertRaises(RuntimeError):
            module.verify_source_database(self.request)
        self.assertEqual(self.pm.deleted, [])

    def test_source_folder_in_other_library_rejected(self):
        self.request["SourceFolder"] = str(self.local)
        with self.assertRaises(RuntimeError):
            module.source_route(self.request)

    def test_duplicate_library_name_rejected(self):
        self.pm.GetDatabaseList = lambda: [self.expected, self.expected]
        with self.assertRaises(RuntimeError):
            module.GuardedManager(self.pm, self.request, allow_switch=True)
        self.assertEqual(self.switches, [])

if __name__ == "__main__":
    unittest.main()
