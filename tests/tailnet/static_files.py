"""Declared static roots with containment checks, shared by the qualification servers.

Each harness serves a small, explicit set of trees (the prepared fixture, the
frontend sources, the publish wwwroot) to a loopback Chrome. Building the path
by concatenation lets `..%2f`, an absolute path, or a symlink inside a declared
tree escape to the rest of the filesystem, so every request is decoded, checked
for traversal before normalization, resolved, and then required to stay under
the root it was declared against.
"""
from http.server import SimpleHTTPRequestHandler
from pathlib import Path
from urllib.parse import unquote, urlsplit


class UnsafePathError(PermissionError):
    """A request path left the root it was declared against."""


def resolve_within(root, relative):
    """Map `relative` under `root`, refusing traversal and escaping links."""
    root = Path(root).resolve()
    relative = relative.replace("\\", "/")
    if relative.startswith("/"):
        raise UnsafePathError(f"Absolute paths are not allowed: {relative!r}")
    parts = [part for part in relative.split("/") if part not in ("", ".")]
    if any(part == ".." for part in parts):
        raise UnsafePathError(f"Path traversal is not allowed: {relative!r}")
    candidate = root.joinpath(*parts).resolve()
    if candidate != root and root not in candidate.parents:
        raise UnsafePathError(f"Path escapes {root}: {relative!r}")
    if not candidate.is_file():
        raise FileNotFoundError(f"No such static file under {root}: {relative!r}")
    return candidate


class StaticRoutes:
    """URL prefix -> filesystem root, plus the publish directory fallback."""

    def __init__(self, roots):
        self._roots = [(prefix, Path(root).resolve()) for prefix, root in roots]

    @property
    def roots(self):
        return tuple((prefix, str(root)) for prefix, root in self._roots)

    def resolve(self, url_path):
        path = unquote(urlsplit(url_path).path)
        for prefix, root in self._roots:
            if path == prefix.rstrip("/") or path.startswith(prefix):
                return resolve_within(root, path[len(prefix):])
        raise UnsafePathError(f"Not a declared static path: {path!r}")

    def translate(self, handler, raw_path):
        """Handler hook: declared files, otherwise the publish directory."""
        path = unquote(urlsplit(raw_path).path)
        for prefix, _ in self._roots:
            if path == prefix.rstrip("/") or path.startswith(prefix):
                try:
                    return str(self.resolve(raw_path))
                except (UnsafePathError, FileNotFoundError):
                    # A path outside the declaration is simply absent, not a 500.
                    return str(Path(handler.directory or ".") / ".denied")
        return SimpleHTTPRequestHandler.translate_path(handler, raw_path)
