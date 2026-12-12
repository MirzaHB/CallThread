"""Token counting.

* ``approx`` (default, offline): ``ceil(chars / CHARS_PER_TOKEN)``. Claude's tokenizer is not published, so this is
  an estimate. Both sides of every comparison go through the same counter, so the *ratios* in the report hold up
  much better than the absolute numbers.
* ``anthropic``: exact counts from the Anthropic token counting endpoint (``POST /v1/messages/count_tokens``,
  free, needs ``ANTHROPIC_API_KEY``). Each text is counted as one user message, minus the count of an empty-ish
  message, so the fixed message overhead is not included. Results are cached on disk by content hash.
"""

from __future__ import annotations

import hashlib
import json
import math
import os
import urllib.request
from pathlib import Path

CHARS_PER_TOKEN = 3.5
DEFAULT_MODEL = "claude-sonnet-5-5"


class ApproxCounter:
    name = "approx"
    description = f"estimate: characters / {CHARS_PER_TOKEN}"

    def count(self, text: str) -> int:
        return math.ceil(len(text) / CHARS_PER_TOKEN) if text else 0


class AnthropicCounter:
    name = "anthropic"

    def __init__(self, cache_file: Path, model: str = DEFAULT_MODEL) -> None:
        self._key = os.environ.get("ANTHROPIC_API_KEY")
        if not self._key:
            raise SystemExit("--tokenizer anthropic needs ANTHROPIC_API_KEY in the environment")
        self._model = model
        self.description = f"exact: Anthropic count_tokens API ({model})"
        self._cache_file = cache_file
        self._cache: dict[str, int] = json.loads(cache_file.read_text()) if cache_file.exists() else {}
        self._empty = self._raw(".")

    def _raw(self, text: str) -> int:
        digest = hashlib.sha256(f"{self._model}\0{text}".encode()).hexdigest()
        if digest in self._cache:
            return self._cache[digest]
        body = json.dumps({"model": self._model, "messages": [{"role": "user", "content": text}]}).encode()
        request = urllib.request.Request(
            "https://api.anthropic.com/v1/messages/count_tokens",
            data=body,
            headers={
                "x-api-key": self._key or "",
                "anthropic-version": "2023-06-01",
                "content-type": "application/json",
            },
        )
        with urllib.request.urlopen(request, timeout=60) as response:
            tokens = int(json.load(response)["input_tokens"])
        self._cache[digest] = tokens
        self._cache_file.parent.mkdir(parents=True, exist_ok=True)
        self._cache_file.write_text(json.dumps(self._cache))
        return tokens

    def count(self, text: str) -> int:
        if not text:
            return 0
        return max(0, self._raw(text) - self._empty + 1)


def make_counter(kind: str, cache_dir: Path) -> ApproxCounter | AnthropicCounter:
    if kind == "approx":
        return ApproxCounter()
    if kind == "anthropic":
        return AnthropicCounter(cache_dir / "token-cache.json")
    raise SystemExit(f"unknown tokenizer {kind!r}")
