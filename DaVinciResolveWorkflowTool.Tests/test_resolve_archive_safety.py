"""Offline regression tests for the Resolve bridge; never connects to DaVinci Resolve."""
import importlib.util
import pathlib
import tempfile
import unittest
from unittest.mock import patch

bridge = pathlib.Path(__file__).resolve().parents[1] / "DaVinciResolveWorkflowTool" / "Infrastructure" / "ResolveAdapter" / "ResolveArchive.py"
spec = importlib.util.spec_from_file_location("archive_bridge", bridge)
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)

class FakeProject:
    def __init__(self):
        self.settings = {"perfCacheClipsLocation": "shared-cache", "colorGalleryStillsLocation": "shared-gallery"}
        self.ident = "temporary-id"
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
        self.request = {"Id": "source-id", "Snapshot": str(pathlib.Path(self.scratch.name) / "source.drp")}
    def clean(self, identity="temporaryid"):
        module.clean_import(self.pm, {"DbName": "test"}, "transfer", "temporary", identity, self.request)
    def test_only_exact_individual_project_deleted(self):
        self.clean()
        self.assertEqual(self.pm.deleted, ["temporary"])
        self.assertEqual(self.pm.projects, ["another-project"])
        for path in self.pm.project.settings.values():
            self.assertTrue(pathlib.Path(path).is_relative_to(self.scratch.name))
    def test_original_identity_rejected(self):
        with self.assertRaises(RuntimeError):
            self.clean("sourceid")
        self.assertFalse(self.pm.deleted)
        self.assertEqual(self.pm.loads, 0)
    def test_wrong_identity_rejected(self):
        with self.assertRaises(RuntimeError):
            self.clean("otherid")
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
        self.pm.project.ident = "source-id"
        self.pm.project.proxy = "shared-proxy.mov"
        self.pm.project.has_clip = True
        self.pm.folder = "transfer"
        request = {"Id": "source-id", "SourceName": "temporary", "Scratch": self.scratch.name}
        with patch.object(module, "locate", side_effect=lambda pm, req: pm.LoadProject(req["SourceName"])):
            module.remove_shared(self.pm, request)

    def test_shared_move_isolates_cache_before_deleting_project(self):
        self.remove_shared()
        self.assertEqual(self.pm.deleted, ["temporary"])
        self.assertIn("another-project", self.pm.projects)
        self.assertEqual(self.pm.project.proxy, "")
        for path in self.pm.project.settings.values():
            self.assertTrue(pathlib.Path(path).is_relative_to(self.scratch.name))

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

if __name__ == "__main__":
    unittest.main()
