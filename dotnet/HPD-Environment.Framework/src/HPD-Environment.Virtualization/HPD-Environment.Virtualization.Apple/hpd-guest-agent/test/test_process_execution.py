import base64
import importlib.util
import json
import os
import pathlib
import socket
import subprocess
import tempfile
import threading
import time
import unittest
from unittest import mock


AGENT_PATH = pathlib.Path(__file__).parents[1] / "src" / "hpd_guest_agent.py"
SPEC = importlib.util.spec_from_file_location("hpd_guest_agent_process", AGENT_PATH)
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


class FakeProcess:
    def __init__(self):
        self.pid = 42
        self.returncode = 0

    def communicate(self, timeout=None):
        del timeout
        return b"out-err-out", None


class IncompleteReader:
    def join(self, timeout=None):
        del timeout


class ProcessExecutionTests(unittest.TestCase):
    def setUp(self):
        self.state_directory = tempfile.TemporaryDirectory()
        self.environment = mock.patch.dict(
            os.environ,
            {"HPD_GUEST_AGENT_STATE_DIR": self.state_directory.name},
        )
        self.environment.start()
        self.agent = MODULE.GuestAgent("test", "1.0", "boot-test")

    def tearDown(self):
        self.environment.stop()
        self.state_directory.cleanup()

    def test_merged_stderr_launch_and_result_use_stdout_only(self):
        process = FakeProcess()
        start_request = {
            "RequestId": "start-1",
            "SequenceNumber": 1,
            "ProcessStartRequest": {
                "ProcessId": "process-1",
                "UnitId": "unit-1",
                "Command": {
                    "FileName": "/bin/echo",
                    "Arguments": ["hello"],
                },
                "Io": {
                    "MergeStandardError": True,
                },
            },
        }

        with mock.patch.object(MODULE.subprocess, "Popen", return_value=process) as popen:
            self.agent.process_start(start_request)

        self.assertIs(subprocess.STDOUT, popen.call_args.kwargs["stderr"])
        self.assertTrue(self.agent.processes["process-1"]["merged_standard_error"])

        wait_response = self.agent.process_wait({
            "RequestId": "wait-1",
            "SequenceNumber": 2,
            "ProcessLifecycleRequest": {
                "ProcessId": "process-1",
            },
        })
        output = wait_response["ProcessStatusResponse"]["Result"]["Output"]

        self.assertTrue(output["MergedStandardError"])
        self.assertEqual("b3V0LWVyci1vdXQ=", output["Stdout"]["CapturedBytes"])
        self.assertEqual(11, output["Stdout"]["BytesObserved"])
        self.assertEqual("", output["Stderr"]["CapturedBytes"])
        self.assertEqual(0, output["Stderr"]["BytesObserved"])
        self.assertEqual(0, output["Stderr"]["BytesCaptured"])
        self.assertEqual(0, output["Stderr"]["BytesDiscarded"])

    def test_status_and_cursor_output_observe_independent_process_exit(self):
        start = self.agent.process_start({
            "RequestId": "start-real",
            "SequenceNumber": 1,
            "ProcessStartRequest": {
                "ProcessId": "process-real",
                "UnitId": "unit-1",
                "Command": {
                    "FileName": "/bin/sh",
                    "Arguments": ["-c", "printf first; sleep 0.05; printf second"],
                },
                "Io": {"MergeStandardError": False},
            },
        })
        self.assertEqual(3, start["ProcessStatusResponse"]["ProcessPhase"])

        chunks = []
        cursor = 0
        deadline = MODULE.time.monotonic() + 2.0
        while MODULE.time.monotonic() < deadline:
            response = self.agent.process_read_output({
                "RequestId": "read-real",
                "SequenceNumber": 2,
                "ProcessLifecycleRequest": {
                    "ProcessId": "process-real",
                    "AfterOutputSequence": cursor,
                },
            })
            event = response.get("ProcessOutputEvent")
            if event is not None:
                chunks.append(base64.b64decode(event["Bytes"]))
                cursor = event["Sequence"]
                if event["Flags"] & 1:
                    break
            MODULE.time.sleep(0.01)

        status = self.agent.process_status({
            "RequestId": "status-real",
            "SequenceNumber": 3,
            "ProcessStatusRequest": {
                "ProcessId": "process-real",
                "IncludeResult": True,
            },
        })

        self.assertEqual(b"firstsecond", b"".join(chunks))
        self.assertEqual(6, status["ProcessStatusResponse"]["ProcessPhase"])
        self.assertEqual(0, status["ProcessStatusResponse"]["Result"]["ExitCode"])

    def test_capture_and_replay_are_bounded_with_cursor_gap(self):
        self.agent.process_start({
            "RequestId": "start-bounded",
            "SequenceNumber": 1,
            "ProcessStartRequest": {
                "ProcessId": "process-bounded",
                "UnitId": "unit-1",
                "Command": {
                    "FileName": "/bin/sh",
                    "Arguments": ["-c", "head -c 20000 /dev/zero"],
                },
                "Io": {
                    "StandardOutput": {"Capture": True, "MaxCapturedBytes": 32},
                    "StandardError": {"Capture": False},
                    "LogPolicy": {"MaxRetainedBytesPerStream": 4096},
                },
            },
        })
        wait = self.agent.process_wait({
            "RequestId": "wait-bounded",
            "SequenceNumber": 2,
            "ProcessLifecycleRequest": {"ProcessId": "process-bounded"},
        })
        output = wait["ProcessStatusResponse"]["Result"]["Output"]["Stdout"]
        state = self.agent.processes["process-bounded"]

        self.assertEqual(20000, output["BytesObserved"])
        self.assertEqual(32, output["BytesCaptured"])
        self.assertEqual(19968, output["BytesDiscarded"])
        self.assertTrue(output["Truncated"])
        self.assertLessEqual(state["output_replay_bytes"][0], 4096)

        read = self.agent.process_read_output({
            "RequestId": "read-gap",
            "SequenceNumber": 3,
            "ProcessLifecycleRequest": {
                "ProcessId": "process-bounded",
                "AfterOutputSequence": 0,
            },
        })
        self.assertTrue(read["ProcessOutputEvent"]["Flags"] & 2)

    def test_incomplete_reader_reports_drain_timeout_without_final_chunk(self):
        process = FakeProcess()
        state = {
            "popen": process,
            "started_at": self.agent.timestamp(),
            "merged_standard_error": False,
            "output_lock": MODULE.threading.Lock(),
            "output_chunks": [{
                "ProcessId": "",
                "Stream": 0,
                "Sequence": 1,
                "ObservedAt": self.agent.timestamp(),
                "_bytes": b"x",
                "Flags": 0,
            }],
            "output_accounting": {
                0: {"capture": True, "limit": 8, "captured": bytearray(b"x"), "observed": 1},
                1: {"capture": True, "limit": 8, "captured": bytearray(), "observed": 0},
            },
            "output_readers": [IncompleteReader()],
            "output_readers_complete": False,
            "output_drain_timeout_seconds": 0.0,
            "output_drain_timed_out": False,
        }

        result = self.agent.finalize_process_output("process-timeout", state)

        self.assertTrue(result["Output"]["OutputDrainTimedOut"])
        self.assertEqual(0, state["output_chunks"][-1]["Flags"] & 1)

    def test_concurrent_connections_allow_stop_to_interrupt_blocked_wait(self):
        start = self.agent.process_start({
            "RequestId": "start-concurrent",
            "SequenceNumber": 1,
            "ProcessStartRequest": {
                "ProcessId": "process-concurrent",
                "UnitId": "unit-1",
                "Command": {
                    "FileName": "/bin/sh",
                    "Arguments": ["-c", "printf started; exec sleep 30"],
                },
                "Io": {"MergeStandardError": False},
            },
        })
        self.assertEqual(3, start["ProcessStatusResponse"]["ProcessPhase"])

        listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        listener.bind(("127.0.0.1", 0))
        listener.listen(4)
        server = MODULE.ConcurrentConnectionServer(self.agent, listener, max_workers=2)
        server_thread = threading.Thread(target=server.serve_forever)
        server_thread.start()

        responses = {}

        def exchange(name, request):
            with socket.create_connection(listener.getsockname(), timeout=2.0) as connection:
                connection.settimeout(5.0)
                stream = connection.makefile("rwb", buffering=0)
                stream.write(
                    json.dumps(request, separators=(",", ":")).encode("utf-8") + b"\n")
                responses[name] = json.loads(stream.readline().decode("utf-8"))
                stream.close()

        wait_thread = threading.Thread(target=exchange, args=("wait", {
            "RequestId": "wait-concurrent",
            "SequenceNumber": 2,
            "Operation": 27,
            "ProcessLifecycleRequest": {
                "ProcessId": "process-concurrent",
                "TimeoutMilliseconds": 10000,
            },
        }))
        wait_thread.start()
        time.sleep(0.1)

        stop_thread = threading.Thread(target=exchange, args=("stop", {
            "RequestId": "stop-concurrent",
            "SequenceNumber": 3,
            "Operation": 26,
            "ProcessStopRequest": {"ProcessId": "process-concurrent"},
        }))
        stop_thread.start()

        stop_thread.join(timeout=2.0)
        wait_thread.join(timeout=5.0)
        server.shutdown()
        server_thread.join(timeout=2.0)

        self.assertFalse(stop_thread.is_alive(), "stop connection remained blocked behind wait")
        self.assertFalse(wait_thread.is_alive(), "wait did not observe the stopped process")
        self.assertFalse(server_thread.is_alive(), "connection server did not shut down")
        self.assertEqual(
            "process-concurrent",
            responses["stop"]["ProcessStatusResponse"]["ProcessId"])
        self.assertEqual(
            "process-concurrent",
            responses["wait"]["ProcessStatusResponse"]["ProcessId"])
        self.assertEqual(6, responses["wait"]["ProcessStatusResponse"]["ProcessPhase"])
        self.assertEqual(
            {"started"},
            {
                base64.b64decode(
                    responses["wait"]["ProcessStatusResponse"]["Result"]["Output"]
                    ["Stdout"]["CapturedBytes"]).decode("utf-8")
            })
        self.assertEqual(
            1,
            self.agent.get_process("process-concurrent")["finalization_count"])


    def start(self, process_id, script, **start):
        response = self.agent.handle({
            "RequestId": "start", "SequenceNumber": 1, "Operation": 22,
            "ProcessStartRequest": {
                "ProcessId": process_id,
                "Command": {"FileName": "/bin/sh", "Arguments": ["-c", script]},
                **start,
            },
        })
        self.assertEqual(0, response["ResponseStatus"], response)
        self.addCleanup(self.end, process_id)

    def end(self, process_id):
        popen = self.agent.get_process(process_id)["popen"]
        if popen.poll() is None:
            popen.kill()
        popen.wait()

    def read(self, process_id, after=0):
        return self.agent.handle({
            "RequestId": "read", "SequenceNumber": 2, "Operation": 28,
            "ProcessLifecycleRequest": {"ProcessId": process_id, "AfterOutputSequence": after},
        })

    def stdin(self, process_id, value=b"", close=False):
        return self.agent.handle({
            "RequestId": "stdin", "SequenceNumber": 3, "Operation": 24,
            "ProcessStdinRequest": {
                "ProcessId": process_id,
                "Bytes": base64.b64encode(value).decode("ascii"),
                "CloseAfterWrite": close,
            },
        })

    def wait(self, process_id):
        return self.agent.handle({
            "RequestId": "wait", "SequenceNumber": 4, "Operation": 27,
            "ProcessLifecycleRequest": {"ProcessId": process_id, "TimeoutMilliseconds": 10000},
        })

    def read_until(self, process_id, expected, after=0):
        value = b""
        deadline = time.monotonic() + 5.0
        while value != expected and time.monotonic() < deadline:
            event = self.read(process_id, after).get("ProcessOutputEvent")
            if event is None:
                time.sleep(0.01)
                continue
            value += base64.b64decode(event["Bytes"])
            after = event["Sequence"]
        self.assertEqual(expected, value)
        return after

    def test_a_running_command_shows_what_it_wrote_and_takes_an_answer(self):
        self.start("ask", "printf 'name? '; read name; printf \"hello $name\"")

        after = self.read_until("ask", b"name? ")
        self.stdin("ask", b"ann\n")

        self.read_until("ask", b"hello ann", after)

    def test_output_that_is_held_is_complete_and_fits_the_helper(self):
        self.start("long", "head -c 3000000 /dev/zero | tr '\\0' x; echo end >&2", HoldOutput=True)

        total, errors, after, largest = 0, b"", 0, 0
        while True:
            response = self.read("long", after)
            largest = max(largest, len(json.dumps(response)))
            event = response.get("ProcessOutputEvent")
            if event is None:
                if response["ProcessStatusResponse"]["ProcessPhase"] == 6:
                    break
                time.sleep(0.001)
                continue
            self.assertFalse(event["Flags"] & 2, "output was lost")
            value = base64.b64decode(event["Bytes"])
            after = event["Sequence"]
            if event["Stream"] == 0:
                total += len(value)
            else:
                errors += value

        self.assertEqual((3000000, b"end\n"), (total, errors))
        self.assertLess(largest, 65536)
        self.assertLess(len(json.dumps(self.wait("long"))), 65536)

    def test_output_that_is_read_from_the_start_is_complete_though_the_command_is_faster(self):
        streams = {"Capture": True, "Stream": False}
        self.start("fast", "head -c 3000000 /dev/zero | tr '\\0' x", HoldOutput=True,
                   Io={"StandardInput": {"Kind": 0}, "StandardOutput": streams, "StandardError": streams})
        time.sleep(1)

        total, after = 0, 0
        while True:
            response = self.read("fast", after)
            event = response.get("ProcessOutputEvent")
            if event is None:
                if response["ProcessStatusResponse"]["ProcessPhase"] == 6:
                    break
                time.sleep(0.001)
                continue
            self.assertFalse(event["Flags"] & 2, "output was lost")
            after = event["Sequence"]
            total += len(base64.b64decode(event["Bytes"]))

        self.assertEqual(3000000, total)

    def test_input_that_nobody_reads_does_not_block(self):
        self.start("deaf", "exec sleep 30")

        response = None
        for _ in range(40):
            response = self.stdin("deaf", b"x" * 49152)
            if response["ResponseStatus"] != 0:
                break

        self.assertEqual("AppleVirtualization.GuestAgentProcessStdinFull", response["Error"]["Code"])
        self.assertTrue(response["Error"]["Retryable"])

    def test_long_input_arrives_whole(self):
        self.start("count", "wc -c")

        for _ in range(30):
            while self.stdin("count", b"x" * 49152)["ResponseStatus"] != 0:
                time.sleep(0.01)
        self.stdin("count", close=True)

        output = self.wait("count")["ProcessStatusResponse"]["Result"]["Output"]["Stdout"]
        self.assertEqual(30 * 49152, int(base64.b64decode(output["CapturedBytes"])))

    def test_a_stop_is_as_hard_as_was_asked(self):
        def stop(process_id, **request):
            self.agent.handle({
                "RequestId": "stop", "SequenceNumber": 5, "Operation": 26,
                "ProcessStopRequest": {"ProcessId": process_id, **request},
            })
            return self.wait(process_id)["ProcessStatusResponse"]["Result"]["ExitCode"]

        polite = "trap 'exit 7' TERM; printf ready; while :; do sleep 0.05; done"
        rude = "trap '' TERM; printf ready; while :; do sleep 0.05; done"
        for process_id, script in (("polite", polite), ("rude", rude), ("killed", polite)):
            self.start(process_id, script)
            self.read_until(process_id, b"ready")

        self.assertEqual(7, stop("polite", Kind=0))
        self.assertEqual(-9, stop("rude", Kind=2, GraceMilliseconds=100))
        self.assertEqual(-9, stop("killed", Kind=1))

    def test_a_command_that_needs_isolation_is_refused(self):
        for mode in (2, "Isolated"):
            response = self.agent.handle({
                "RequestId": "start", "SequenceNumber": 1, "Operation": 22,
                "ProcessStartRequest": {
                    "ProcessId": "isolated",
                    "Command": {"FileName": "/bin/true"},
                    "Isolation": {"Mode": mode},
                },
            })
            self.assertEqual("AppleVirtualization.GuestAgentProcessIsolationUnsupported", response["Error"]["Code"])
            self.assertIsNone(self.agent.get_process("isolated"))


if __name__ == "__main__":
    unittest.main()
