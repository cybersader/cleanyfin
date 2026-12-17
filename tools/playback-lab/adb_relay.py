"""Outside half of the private ADB relay. No endpoint in child arguments."""
import ipaddress
import os
import socket
import socketserver
import subprocess
import sys


class Forward(socketserver.BaseRequestHandler):
    def handle(self):
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as peer:
            peer.settimeout(6)
            peer.connect(self.server.destination)
            peer.settimeout(None)
            # Hand off connected descriptors, not an address. The parent owns
            # the entire process group, including any in-flight transfers.
            fds = self.request.fileno(), peer.fileno()
            subprocess.run(['socat', *(f'FD:{fd}' for fd in fds)], pass_fds=fds,
                           stdin=subprocess.DEVNULL, check=True)


if __name__ == '__main__':
    os.umask(0o077)
    host, port = sys.stdin.readline().split()
    with socketserver.ThreadingUnixStreamServer(sys.argv[1], Forward) as server:
        server.destination = str(ipaddress.IPv4Address(host)), int(port)
        server.serve_forever()
