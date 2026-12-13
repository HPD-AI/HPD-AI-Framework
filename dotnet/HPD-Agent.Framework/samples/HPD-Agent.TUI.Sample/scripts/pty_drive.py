"""Drives the sample app in a pseudo-terminal and reads its screen with pyte (pip install pyte).

Keys go one at a time with a pause between them: the terminal layer treats a fast burst of characters as a paste.

    from pty_drive import Session
    with Session(["dotnet", "bin/Debug/net10.0/HPD-Agent.TUI.Sample.dll", "connect", url]) as s:
        s.wait_for("Type a message")
        s.type("hello"); s.key("enter")
        s.wait_for("You said")
"""
import fcntl, os, pty, select, struct, subprocess, termios, time
import pyte

KEYS = {
    "enter": "\r", "esc": "\x1b", "tab": "\t", "backspace": "\x7f", "ctrl-c": "\x03",
    "up": "\x1b[A", "down": "\x1b[B", "right": "\x1b[C", "left": "\x1b[D",
}


class Session:
    def __init__(self, argv, rows=40, cols=120, env=None, cwd=None):
        self.screen = pyte.Screen(cols, rows)
        self.stream = pyte.ByteStream(self.screen)
        self.raw = b""
        master, slave = pty.openpty()
        fcntl.ioctl(slave, termios.TIOCSWINSZ, struct.pack("HHHH", rows, cols, 0, 0))
        e = dict(os.environ, TERM="xterm-256color", COLUMNS=str(cols), LINES=str(rows))
        e.update(env or {})
        self.proc = subprocess.Popen(argv, stdin=slave, stdout=slave, stderr=slave, env=e, cwd=cwd,
                                     start_new_session=True, close_fds=True)
        os.close(slave)
        self.fd = master

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        self.close()

    def pump(self, seconds=0.1):
        end = time.time() + seconds
        while True:
            left = end - time.time()
            if left <= 0:
                return
            ready, _, _ = select.select([self.fd], [], [], left)
            if not ready:
                return
            try:
                data = os.read(self.fd, 65536)
            except OSError:
                return
            if not data:
                return
            self.raw += data
            self.stream.feed(data)

    def text(self):
        return "\n".join(line.rstrip() for line in self.screen.display).rstrip()

    def wait_for(self, needle, timeout=20):
        end = time.time() + timeout
        while time.time() < end:
            self.pump(0.1)
            if needle in self.text():
                return True
        raise TimeoutError(f"{needle!r} not on screen after {timeout}s. Screen:\n{self.text()}")

    def key(self, name, delay=0.15):
        os.write(self.fd, KEYS[name].encode())
        self.pump(delay)

    def type(self, text, delay=0.04):
        for ch in text:
            os.write(self.fd, ch.encode())
            self.pump(delay)

    def close(self):
        if self.proc.poll() is None:
            self.proc.terminate()
            try:
                self.proc.wait(5)
            except subprocess.TimeoutExpired:
                self.proc.kill()
        try:
            os.close(self.fd)
        except OSError:
            pass
