"""A tiny web app for the examples: answers on port 8000 and counts visits in
Redis (a raw socket, so the image needs nothing beyond the standard library)."""

import http.server
import os
import socket


def visits():
    host = os.environ.get("REDIS_HOST", "redis")
    try:
        with socket.create_connection((host, 6379), timeout=1) as connection:
            connection.sendall(b"*2\r\n$4\r\nINCR\r\n$6\r\nvisits\r\n")
            reply = connection.recv(64).decode()
            return reply.strip().lstrip(":")
    except OSError:
        return "?"


class Handler(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        body = f"Hello from an image built offline. Visits: {visits()}\n".encode()
        self.send_response(200)
        self.send_header("Content-Type", "text/plain")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


if __name__ == "__main__":
    http.server.ThreadingHTTPServer(("", 8000), Handler).serve_forever()
