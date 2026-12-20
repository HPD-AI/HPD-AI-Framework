#!/usr/bin/env python3
"""Log a local account into a GUI session through the Mac's own Screen Sharing service (CI spike only).

Speaks just enough RFB to authenticate with Apple's legacy security type 30 (Diffie-Hellman, the shared secret
MD5'd into an AES-128 key, a 128-byte credential block encrypted ECB). Offstage measured that this type logs the
authenticating user in on the console (a second loginwindow, a session that persists after disconnect), which on a
desktop takes the user's screen; on a CI runner that is the point: it is the only way to start a GUI session for a
second account with nobody at the keyboard. Logging in a second account afterwards moves the first one off the
console, leaving it running in the background: that background session is what the spike drives.

    ard_login.py <user> <password> [--hold SECONDS]

Holds the connection (asking for framebuffer updates and discarding them) until /dev/console belongs to <user> or
the hold runs out, then disconnects. Exit 0 when the console changed hands, 1 otherwise. Needs only the standard
library and the system's openssl (for AES-128-ECB).
"""
import hashlib
import os
import socket
import struct
import subprocess
import sys
import time


def recv(s, n):
    data = b""
    while len(data) < n:
        chunk = s.recv(n - len(data))
        if not chunk:
            raise EOFError(f"the server closed the connection after {len(data)} of {n} bytes")
        data += chunk
    return data


def console_owner():
    return subprocess.run(["/usr/bin/stat", "-f", "%Su", "/dev/console"], capture_output=True, text=True).stdout.strip()


def aes128_ecb(key, block):
    return subprocess.run(["/usr/bin/openssl", "enc", "-aes-128-ecb", "-nopad", "-K", key.hex()],
                          input=block, capture_output=True, check=True).stdout


def login(user, password, hold):
    s = socket.create_connection(("127.0.0.1", 5900), timeout=30)
    version = recv(s, 12)
    print(f"server version {version!r}")
    s.sendall(b"RFB 003.889\n")
    count = recv(s, 1)[0]
    if count == 0:
        (length,) = struct.unpack(">I", recv(s, 4))
        raise RuntimeError(f"no security types: {recv(s, length).decode(errors='replace')}")
    types = list(recv(s, count))
    print(f"security types {types}")
    if 30 not in types:
        raise RuntimeError("the server does not offer type 30 (Apple Remote Desktop authentication)")
    s.sendall(bytes([30]))

    generator, key_length = struct.unpack(">HH", recv(s, 4))
    prime = int.from_bytes(recv(s, key_length), "big")
    server_public = int.from_bytes(recv(s, key_length), "big")
    private = int.from_bytes(os.urandom(key_length), "big") % (prime - 2) + 1
    client_public = pow(generator, private, prime).to_bytes(key_length, "big")
    shared = pow(server_public, private, prime).to_bytes(key_length, "big")
    key = hashlib.md5(shared).digest()

    credentials = bytearray(os.urandom(128))
    u, p = user.encode()[:63], password.encode()[:63]
    credentials[0:len(u)] = u
    credentials[len(u)] = 0
    credentials[64:64 + len(p)] = p
    credentials[64 + len(p)] = 0
    s.sendall(aes128_ecb(key, bytes(credentials)) + client_public)

    (result,) = struct.unpack(">I", recv(s, 4))
    if result != 0:
        try:
            (length,) = struct.unpack(">I", recv(s, 4))
            reason = recv(s, length).decode(errors="replace")
        except Exception:  # older servers send no reason
            reason = ""
        raise RuntimeError(f"authentication failed ({result}) {reason}")
    print(f"authenticated as {user}")

    # From here the login is the server's business: it may say nothing for minutes while it logs the account in
    # (one run's ServerInit never came within 30 s, and the console changed hands a minute after the client gave
    # up). So nothing after authentication is required: the console is what is watched, for the whole hold.
    connected = True
    width = height = 0
    try:
        s.sendall(b"\x01")  # ClientInit: shared
        init = recv(s, 24)
        width, height = struct.unpack(">HH", init[:4])
        (name_length,) = struct.unpack(">I", init[20:24])
        print(f"framebuffer {width}x{height} '{recv(s, name_length).decode(errors='replace')}'")
    except (OSError, EOFError) as e:
        print(f"no ServerInit ({type(e).__name__}: {e}); watching the console")
        connected = False

    s.settimeout(0.5)
    deadline = time.time() + hold
    while time.time() < deadline:
        owner = console_owner()
        if owner == user:
            print(f"/dev/console now belongs to {user}")
            time.sleep(5)  # let the login finish settling before the viewer goes away
            s.close()
            return True
        if connected:
            try:
                s.sendall(struct.pack(">BBHHHH", 3, 1, 0, 0, width, height))  # FramebufferUpdateRequest, incremental
                while True:
                    if not s.recv(65536):
                        print("the server closed the connection; still watching the console")
                        connected = False
                        break
            except (socket.timeout, BlockingIOError):
                pass
            except OSError as e:
                print(f"connection ended ({e}); still watching the console")
                connected = False
        else:
            time.sleep(0.5)
    print(f"/dev/console still belongs to {console_owner()} after {hold}s")
    s.close()
    return False


if __name__ == "__main__":
    args = sys.argv[1:]
    hold = 90
    if "--hold" in args:
        i = args.index("--hold")
        hold = int(args[i + 1])
        del args[i:i + 2]
    if len(args) != 2:
        print(__doc__)
        sys.exit(2)
    try:
        sys.exit(0 if login(args[0], args[1], hold) else 1)
    except Exception as e:  # report and fail; the setup script prints its own diagnostics
        print(f"ard_login: {type(e).__name__}: {e}")
        sys.exit(1)
