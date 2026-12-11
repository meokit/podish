"""Declared static roots with containment checks, shared by the qualification servers.

Each harness serves a small, explicit set of trees (the prepared fixture, the
frontend sources, the publish wwwroot) to a loopback Chrome. Building the path
by concatenation lets `..%2f`, an absolute path, or a symlink inside a declared
tree escape to the rest of the filesystem, so every request is decoded, checked
for traversal before normalization, resolved, and then required to stay under
the root it was declared against.
"""
from http.server import SimpleHTTPRequestHandler
import os
from pathlib import Path
from urllib.parse import unquote, urlsplit


class UnsafePathError(PermissionError):
    """A request path left the root it was declared against."""


def resolve_within(root, relative, require_file=True):
    """Map `relative` under `root`, refusing traversal and escaping links.

    With `require_file=False` a missing path is allowed (the caller is about to
    serve 404 or probe a precompressed variant), but the resolved location must
    still be inside the root, so a symlinked directory cannot escape.
    """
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
    if require_file and not candidate.is_file():
        raise FileNotFoundError(f"No such static file under {root}: {relative!r}")
    return candidate


def denied_path(root):
    """A path inside `root` that no request path can reach, including via negotiation.

    The refusal placeholder must not become a file the handler later serves.
    `send_head` appends `.br`/`.gz` when the client offers them, so those variants
    are checked too: if any of the three exists (or is a symlink) the next name is
    tried, and every variant must resolve inside the root.
    """
    root = Path(root).resolve()
    for attempt in range(16):
        candidate = root / f".denied-{os.getpid()}-{abs(hash(root)) & 0xffff:x}-{attempt}"
        for suffix in ("", ".br", ".gz"):
            probe = Path(str(candidate) + suffix)
            if probe.exists() or probe.is_symlink():
                break
            relative = Path(str(candidate.name) + suffix)
            if resolve_within(root, relative.as_posix(), require_file=False) != probe:
                break
        else:
            return candidate
    raise UnsafePathError(f"Cannot pick a contained placeholder under {root}")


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
        """Handler hook: every path is resolved and root-checked before opening.

        Declared prefixes serve only regular files. Everything else is served
        from the publish directory, including the standard directory/index case
        and the `.br`/`.gz` variants that `send_head` may negotiate, so a symlink
        inside the publish directory cannot escape it either.
        """
        path = unquote(urlsplit(raw_path).path)
        for prefix, _ in self._roots:
            if path == prefix.rstrip("/") or path.startswith(prefix):
                try:
                    return str(self.resolve(raw_path))
                except (UnsafePathError, FileNotFoundError):
                    # A path outside the declaration is simply absent, not a 500.
                    return str(denied_path(handler.directory or "."))

        root = Path(handler.directory or ".")
        relative = path.lstrip("/")
        try:
            resolved = resolve_within(root, relative, require_file=False)
            # send_head may append a negotiation suffix; those candidates are
            # opened later, so their containment is checked here as well.
            for suffix in (".br", ".gz"):
                probe = Path(str(resolved) + suffix)
                if probe.exists() or probe.is_symlink():
                    resolve_within(root, probe.relative_to(root.resolve()).as_posix())
            # A directory request is answered from an index file that send_head
            # opens later. Mirror the stdlib choice exactly (`isfile`, html before
            # htm) and contain the file it will actually open; a broken symlink is
            # not a file there either, so the next candidate is the one to check.
            if resolved.is_dir():
                for index in ("index.html", "index.htm"):
                    candidate = resolved / index
                    if candidate.is_file():
                        resolve_within(root, candidate.relative_to(root.resolve()).as_posix())
                        break
        except (UnsafePathError, FileNotFoundError, ValueError):
            return str(denied_path(root))
        return str(resolved)
