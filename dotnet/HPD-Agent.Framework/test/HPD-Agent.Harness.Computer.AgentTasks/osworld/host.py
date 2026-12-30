"""Sets up and scores one OSWorld task with OSWorld's own code: host.py <OSWorld checkout> <task.json> <socket> <cache>

Runs outside the task's desktop, where the right answers are. Prints one JSON line when the task is set up; then reads one
line, DONE or FAIL (what the agent says of the task), and prints the score as another.
"""
import importlib.util
import json
import logging
import os
import select
import socket
import sys
import threading
import time
import types

checkout, task_path, socket_path, cache = sys.argv[1:]
answers, sys.stdout = sys.stdout, sys.stderr  # what the libraries print is not an answer
logging.basicConfig(level=logging.INFO, stream=sys.stderr)
os.chdir(checkout)
sys.path.insert(0, checkout)


def answer(**value):
    print(json.dumps(value), file=answers, flush=True)


def carry(client):
    """One connection to the server's port, carried over its Unix socket."""
    with client, socket.socket(socket.AF_UNIX) as server:
        server.connect(socket_path)
        other = {client: server, server: client}
        while other:
            for end in select.select(list(other), [], [])[0]:
                data = end.recv(65536)
                if not data:
                    return
                other[end].sendall(data)


def listen():
    listener = socket.create_server(("127.0.0.1", 0))

    def accept():
        while True:
            threading.Thread(target=carry, args=(listener.accept()[0],), daemon=True).start()

    threading.Thread(target=accept, daemon=True).start()
    return listener.getsockname()[1]


class Desktop:
    """The machine OSWorld is given: the desktop that is already running. A task that needs another is a new run."""

    def start_emulator(self, *_):
        pass

    def stop_emulator(self, *_):
        pass

    def get_ip_address(self, *_):
        # Only the server is carried: tasks that drive a browser from outside need its port too.
        return f"127.0.0.1:{port}:9222:8006:8080"

    def revert_to_snapshot(self, *_):
        raise RuntimeError("the task's setup failed; see the log above")


def optional(name):
    """OCR and audio analysis are very large to install and few checks use them; without them, those checks fail loudly."""
    if importlib.util.find_spec(name) is None:
        stand_in = types.ModuleType(name)

        def missing(attribute):
            raise ImportError(f"this task's check needs the Python package {name}, which is not installed")

        stand_in.__getattr__ = missing
        sys.modules[name] = stand_in


optional("easyocr")
optional("librosa")
import desktop_env.controllers.setup as setup  # noqa: E402
import desktop_env.desktop_env as osworld  # noqa: E402
from urllib3.util import Retry  # noqa: E402


class Ready:
    """
    requests, for OSWorld's setup steps. Before each it asks whether the guest is up by reading the terminal, which asks
    every open app for all its accessible objects; that crashes GTK 2 apps in which a dialog was used (GIMP). The answer is
    not looked at, so another page is asked. A check that needs the terminal's text still reads it, by another way.
    """

    def __getattr__(self, name):
        return getattr(requests, name)

    def get(self, url, **options):
        return requests.get(url.removesuffix("/terminal") + "/platform" if url.endswith("/terminal") else url, **options)


requests, setup.requests = setup.requests, Ready()


class Patient(requests.adapters.HTTPAdapter):
    """The host of OSWorld's files turns away many downloads in a row; a right answer that cannot be had is no score."""

    def __init__(self, *args, **options):
        waits = Retry(total=6, connect=0, read=0, status_forcelist=[429], backoff_factor=4, raise_on_status=False)
        super().__init__(*args, **{**options, "max_retries": waits})


requests.sessions.HTTPAdapter = Patient

port = listen()
osworld.create_vm_manager_and_provider = lambda *_, **__: (Desktop(), Desktop())
with open(task_path) as f:
    task = json.load(f)
try:
    env = osworld.DesktopEnv(provider_name="docker", path_to_vm="desktop", cache_dir=cache, require_a11y_tree=False,
                             recording_update="off")
    env.reset(task_config=task)
    time.sleep(15)  # apps are still starting; OSWorld's own runner waits a minute
    answer(ready=True)
    claim = sys.stdin.readline().strip()
    if claim:
        env.action_history.append(claim)
        answer(score=float(env.evaluate()))
except Exception as e:  # the reader needs a reason, and the log has the rest
    logging.exception("OSWorld failed")
    answer(error=f"{type(e).__name__}: {e}")
