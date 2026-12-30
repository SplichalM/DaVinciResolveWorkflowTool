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

    def test_source_move_without_cache_setting_never_deletes_project(self):
        del self.pm.project.settings["perfCacheClipsLocation"]
        with self.assertRaises(RuntimeError):
            self.remove_shared()
        self.assertEqual(self.pm.deleted, [])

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
    def test_missing_or_conflicting_required_settings_rejected(self):
        del self.project.settings["perfCacheClipsLocation"]
        with self.assertRaises(RuntimeError):
            module.read_working_paths(self.project)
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
