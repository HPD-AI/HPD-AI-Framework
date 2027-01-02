# The way from a desktop, which has no internet, to the sites of the tasks: relay.py <socket> <port> carries what comes to the port to the socket, which is in a folder they share.
import socket, sys, threading


def carry(a, b):
    try:
        while data := a.recv(65536):
            b.sendall(data)
    except OSError:
        pass
    finally:
        for end in (a, b):
            try:
                end.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass


listener = socket.create_server(("127.0.0.1", int(sys.argv[2])))
while True:
    client, _ = listener.accept()
    sites = socket.socket(socket.AF_UNIX)
    sites.connect(sys.argv[1])
    for ends in ((client, sites), (sites, client)):
        threading.Thread(target=carry, args=ends, daemon=True).start()
