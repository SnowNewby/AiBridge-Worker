#!/usr/bin/env python3

import http.client
import json
import os
import socket
import urllib.parse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

SOCKET_PATH = "/var/run/docker.sock"
MAX_LOG_LINES = max(1, min(int(os.getenv("MAX_LOG_LINES", "200")), 1000))
ALLOWED_CONTAINERS = {
    name.strip()
    for name in os.getenv("ALLOWED_CONTAINERS", "").split(",")
    if name.strip()
}


class UnixSocketHTTPConnection(http.client.HTTPConnection):
    def __init__(self):
        super().__init__("localhost")

    def connect(self):
        self.sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        self.sock.connect(SOCKET_PATH)


def docker_request(method, path):
    connection = UnixSocketHTTPConnection()
    connection.request(method, path)
    response = connection.getresponse()
    body = response.read()
    status = response.status
    connection.close()
    return status, body


class Handler(BaseHTTPRequestHandler):
    server_version = "AI-Bridge-Docker-Broker"

    def log_message(self, fmt, *args):
        print(f"{self.client_address[0]} {self.command} {self.path} {fmt % args}", flush=True)

    def send_bytes(self, status, body, content_type="application/json"):
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def send_json(self, status, value):
        body = json.dumps(value, ensure_ascii=False, indent=2).encode("utf-8")
        self.send_bytes(status, body)

    def parse_route(self):
        parsed = urllib.parse.urlparse(self.path)
        parts = [urllib.parse.unquote(part) for part in parsed.path.split("/") if part]
        return parts, urllib.parse.parse_qs(parsed.query)

    def require_allowed(self, name):
        if name not in ALLOWED_CONTAINERS:
            self.send_json(403, {"error": "container_not_allowed", "container": name})
            return False
        return True

    def do_GET(self):
        parts, query = self.parse_route()

        if parts == ["health"]:
            self.send_json(200, {"status": "ok"})
            return

        if parts == ["containers"]:
            result = []
            for name in sorted(ALLOWED_CONTAINERS):
                encoded = urllib.parse.quote(name, safe="")
                status, body = docker_request("GET", f"/containers/{encoded}/json")
                if status == 200:
                    info = json.loads(body)
                    result.append({"name": name, "id": info.get("Id", "")[:12], "state": info.get("State", {})})
                else:
                    result.append({"name": name, "error": "not_found"})
            self.send_json(200, result)
            return

        if len(parts) == 3 and parts[0] == "containers" and parts[2] == "status":
            name = parts[1]
            if not self.require_allowed(name):
                return
            encoded = urllib.parse.quote(name, safe="")
            status, body = docker_request("GET", f"/containers/{encoded}/json")
            if status != 200:
                self.send_bytes(status, body)
                return
            info = json.loads(body)
            self.send_json(200, {
                "name": name,
                "id": info.get("Id", "")[:12],
                "image": info.get("Config", {}).get("Image"),
                "state": info.get("State", {}),
                "restartCount": info.get("RestartCount", 0),
            })
            return

        if len(parts) == 3 and parts[0] == "containers" and parts[2] == "logs":
            name = parts[1]
            if not self.require_allowed(name):
                return
            try:
                requested_tail = int(query.get("tail", ["100"])[0])
            except ValueError:
                requested_tail = 100
            tail = max(1, min(requested_tail, MAX_LOG_LINES))
            encoded = urllib.parse.quote(name, safe="")
            status, body = docker_request(
                "GET",
                f"/containers/{encoded}/logs?stdout=1&stderr=1&timestamps=1&tail={tail}",
            )
            self.send_bytes(status, body, "text/plain; charset=utf-8")
            return

        self.send_json(404, {"error": "not_found"})

    def do_POST(self):
        parts, _ = self.parse_route()
        if len(parts) == 3 and parts[0] == "containers" and parts[2] in {"start", "stop", "restart"}:
            name = parts[1]
            action = parts[2]
            if not self.require_allowed(name):
                return
            encoded = urllib.parse.quote(name, safe="")
            suffix = {"start": "start", "stop": "stop?t=20", "restart": "restart?t=20"}[action]
            status, body = docker_request("POST", f"/containers/{encoded}/{suffix}")
            if status in {204, 304}:
                self.send_json(200, {"ok": True, "container": name, "action": action})
                return
            self.send_bytes(status, body)
            return

        self.send_json(404, {"error": "operation_not_allowed"})


if __name__ == "__main__":
    if not ALLOWED_CONTAINERS:
        raise SystemExit("ALLOWED_CONTAINERS is empty")
    server = ThreadingHTTPServer(("0.0.0.0", 8765), Handler)
    print("Docker broker started. Allowed containers: " + ", ".join(sorted(ALLOWED_CONTAINERS)), flush=True)
    server.serve_forever()
