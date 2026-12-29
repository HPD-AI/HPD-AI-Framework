import importlib.util
import os
import pathlib
import subprocess
import tempfile
import unittest
from unittest import mock


AGENT_PATH = pathlib.Path(__file__).parents[1] / "src" / "hpd_guest_agent.py"
SPEC = importlib.util.spec_from_file_location("hpd_guest_agent_projection", AGENT_PATH)
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


class ProjectionTests(unittest.TestCase):
    """The kernel's list of mounts is a pretend one here, because only a guest has folders shared this way."""

    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = os.path.realpath(directory.name)
        self.path = os.path.join(self.root, "workspaces", "docs")
        environment = mock.patch.dict(os.environ, {"HPD_GUEST_AGENT_STATE_DIR": self.root})
        environment.start()
        self.addCleanup(environment.stop)
        self.agent = MODULE.GuestAgent("test", "1.0", "boot-test")
        self.mounts = {}
        self.commands = []
        self.agent.projection_mount_at = lambda path: self.mounts.get(path)
        run = mock.patch.object(MODULE.subprocess, "run", side_effect=self.run_command)
        run.start()
        self.addCleanup(run.stop)

    def run_command(self, command, **_options):
        self.commands.append(command)
        if command[0] == "mount":
            options, tag, path = command[4:]
            if tag == "missing":
                return subprocess.CompletedProcess(command, 32, "", "mount: wrong fs type")
            self.mounts[path] = {"type": "virtiofs", "source": tag, "read_only": "ro" in options.split(",")}
        else:
            del self.mounts[command[-1]]
        return subprocess.CompletedProcess(command, 0, "", "")

    def mount(self, tag="docs", path=None, access=1):
        return self.agent.handle({
            "RequestId": "mount", "SequenceNumber": 1, "Operation": 4,
            "ProjectionMountRequest": {
                "ProjectionId": "p", "Tag": tag, "GuestPath": path or self.path, "AccessMode": access},
        })

    def test_a_shared_folder_is_mounted_once_and_verified(self):
        first = self.mount()
        second = self.mount()

        self.assertEqual([["mount", "-t", "virtiofs", "-o", "rw,nosuid,nodev", "docs", self.path]], self.commands)
        self.assertTrue(os.path.isdir(self.path))
        for response in (first, second):
            status = response["ProjectionStatusResponse"]
            self.assertTrue(status["Mounted"] and status["GuestMountVerified"])
            self.assertEqual((6, 2, 1), (status["VerificationState"], status["ProjectionPhase"], status["EffectiveAccessMode"]))
            self.assertEqual("boot-test", status["Generation"]["GuestBootId"])

    def test_other_access_or_another_mount_is_refused(self):
        self.assertEqual(0, self.mount(access=0)["ProjectionStatusResponse"]["EffectiveAccessMode"])
        self.assertEqual("AppleVirtualization.GuestProjectionAccessMismatch", self.mount(access=1)["Error"]["Code"])
        self.assertEqual("AppleVirtualization.GuestProjectionPathInUse", self.mount(tag="other", access=0)["Error"]["Code"])
        self.assertIn("wrong fs type", self.mount(tag="missing", path=self.root + "/b")["Error"]["Message"])

    def test_paths_and_tags_that_mean_something_else_are_refused(self):
        os.symlink("/etc", os.path.join(self.root, "link"))
        for tag, path in (("docs", "/"), ("docs", "relative"), ("docs", "/a/../b"), ("-o", None), ("a b", None), ("", None)):
            code = self.mount(tag, path)["Error"]["Code"]
            self.assertEqual("AppleVirtualization.GuestProjectionRequestInvalid", code, (tag, path))
        self.assertEqual("AppleVirtualization.GuestProjectionPathInvalid", self.mount(path=self.root + "/link/x")["Error"]["Code"])

    def test_what_is_mounted_is_read_from_the_kernel(self):
        found = MODULE.GuestAgent.projection_mount_at(self.agent, "/proc")

        self.assertEqual("proc", found["type"])
        self.assertIsNone(MODULE.GuestAgent.projection_mount_at(self.agent, "/no/such/mount"))

    def test_unmounting_twice_is_fine(self):
        self.mount()
        request = {"RequestId": "unmount", "SequenceNumber": 2, "Operation": 6,
                   "ProjectionUnmountRequest": {"ProjectionId": "p", "GuestPath": self.path}}

        first = self.agent.handle(request)["ProjectionUnmountResponse"]
        second = self.agent.handle(request)["ProjectionUnmountResponse"]

        self.assertEqual((True, True), (first["Unmounted"], first["WasMounted"]))
        self.assertEqual((True, False), (second["Unmounted"], second["WasMounted"]))
        status = self.agent.handle({"RequestId": "s", "SequenceNumber": 3, "Operation": 5,
                                    "ProjectionStatusRequest": {"ProjectionId": "p", "ExpectedGuestPath": self.path}})
        self.assertFalse(status["ProjectionStatusResponse"]["Mounted"])


if __name__ == "__main__":
    unittest.main()
