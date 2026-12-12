"""Minimal MCP client over stdio (newline-delimited JSON-RPC 2.0), standard library only.

Only what the benchmark needs: initialize, tools/list and tools/call against one server process.
Server stderr (logs) is drained on a background thread so the pipe never fills up.
"""

from __future__ import annotations

import json
import subprocess
import threading
import time
from collections import deque
from typing import Any

PROTOCOL_VERSION = "2025-06-18"


class McpError(RuntimeError):
    pass


class McpStdioClient:
    def __init__(self, command: list[str], cwd: str | None = None, env: dict[str, str] | None = None) -> None:
        self._proc = subprocess.Popen(
            command,
            cwd=cwd,
            env=env,
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            encoding="utf-8",
            bufsize=1,
        )
        self._next_id = 0
        self.stderr_tail: deque[str] = deque(maxlen=200)
        threading.Thread(target=self._drain_stderr, daemon=True).start()
        self.server_info: dict[str, Any] = {}
        self.instructions: str = ""

    def _drain_stderr(self) -> None:
        assert self._proc.stderr is not None
        for line in self._proc.stderr:
            self.stderr_tail.append(line.rstrip("\n"))

    def _send(self, message: dict[str, Any]) -> None:
        assert self._proc.stdin is not None
        self._proc.stdin.write(json.dumps(message) + "\n")
        self._proc.stdin.flush()

    def request(self, method: str, params: dict[str, Any] | None = None, timeout: float = 600.0) -> Any:
        self._next_id += 1
        request_id = self._next_id
        message: dict[str, Any] = {"jsonrpc": "2.0", "id": request_id, "method": method}
        if params is not None:
            message["params"] = params
        self._send(message)

        deadline = time.monotonic() + timeout
        assert self._proc.stdout is not None
        while time.monotonic() < deadline:
            line = self._proc.stdout.readline()
            if not line:
                raise McpError(f"server exited during {method}; stderr tail:\n" + "\n".join(self.stderr_tail))
            line = line.strip()
            if not line:
                continue
            try:
                reply = json.loads(line)
            except json.JSONDecodeError:
                continue  # stray non-protocol output; the protocol is one JSON object per line
            if reply.get("id") != request_id:
                continue  # notification or log message from the server
            if "error" in reply:
                raise McpError(f"{method} failed: {reply['error']}")
            return reply.get("result")
        raise McpError(f"timed out waiting for {method}")

    def initialize(self) -> None:
        result = self.request(
            "initialize",
            {
                "protocolVersion": PROTOCOL_VERSION,
                "capabilities": {},
                "clientInfo": {"name": "callthread-benchmarks", "version": "1.0"},
            },
        )
        self.server_info = result.get("serverInfo", {})
        self.instructions = result.get("instructions", "") or ""
        self._send({"jsonrpc": "2.0", "method": "notifications/initialized"})

    def list_tools(self) -> list[dict[str, Any]]:
        return self.request("tools/list", {})["tools"]

    def call_tool(self, name: str, arguments: dict[str, Any]) -> tuple[str, bool]:
        """Returns (text content, is_error)."""
        result = self.request("tools/call", {"name": name, "arguments": arguments})
        text = "\n".join(c.get("text", "") for c in result.get("content", []) if c.get("type") == "text")
        return text, bool(result.get("isError"))

    def close(self) -> None:
        try:
            if self._proc.stdin:
                self._proc.stdin.close()
            self._proc.wait(timeout=10)
        except subprocess.TimeoutExpired:
            self._proc.kill()
            self._proc.wait()

    def __enter__(self) -> "McpStdioClient":
        return self

    def __exit__(self, *exc: object) -> None:
        self.close()
