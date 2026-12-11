#!/usr/bin/env python3
from __future__ import annotations

import argparse
import functools
import http.server
import os
from pathlib import Path


class CoopCoepHandler(http.server.SimpleHTTPRequestHandler):
    def end_headers(self) -> None:
        self.send_header("Cross-Origin-Opener-Policy", "same-origin")
        self.send_header("Cross-Origin-Embedder-Policy", "require-corp")
        self.send_header("Cross-Origin-Resource-Policy", "cross-origin")
        self.send_header("Cache-Control", "no-store")
        self.send_header("Vary", "Accept-Encoding")
        super().end_headers()

    def guess_type(self, path: str) -> str:
        if path.endswith(".br") or path.endswith(".gz"):
            # Use the remaining filename to determine MIME type.
            return self.guess_type(path[:-3])

        if path.endswith(".wasm"):
            return "application/wasm"

        return super().guess_type(path)

    def send_head(self):
        path = self.translate_path(self.path)

        if os.path.isdir(path):
            return super().send_head()

        # Pages release workers request explicit .wasm.br URLs. Chrome on
        # ordinary LAN HTTP does not advertise Brotli, even when the local
        # development origin is treated as secure. Serve the matching raw
        # Wasm representation in that case, without a Content-Encoding.
        accept_encoding = (self.headers.get("Accept-Encoding") or "").lower()
        accepts_br = accepts_encoding(accept_encoding, "br")
        if path.endswith(".wasm.br") and not accepts_br and os.path.isfile(path[:-3]):
            path = path[:-3]

        # Content negotiation for precompressed assets
        encoding = None
        if path.endswith(".br"):
            encoding = "br"
        elif path.endswith(".gz"):
            encoding = "gzip"

        if not os.path.exists(path):
            # Prefer br over gzip when browser asks for them.
            if ".br" not in path and ".gz" not in path:
                if accepts_br:
                    candidate = path + ".br"
                    if os.path.isfile(candidate):
                        path = candidate
                        encoding = "br"
                if encoding is None and accepts_encoding(accept_encoding, "gzip"):
                    candidate = path + ".gz"
                    if os.path.isfile(candidate):
                        path = candidate
                        encoding = "gzip"

        if not os.path.exists(path):
            return self.send_error(404, "File not found")

        if not os.path.isfile(path):
            return self.send_error(403, "Forbidden")

        file_size = os.path.getsize(path)
        range_header = self.headers.get("Range")

        if range_header is None:
            # Send full content.
            self.send_response(200)
            ctype = self.guess_type(path)
            self.send_header("Content-Type", ctype)
            if encoding:
                self.send_header("Content-Encoding", encoding)
            self.send_header("Accept-Ranges", "bytes")
            self.send_header("Content-Length", str(file_size))
            self.send_header("Last-Modified", self.date_time_string(os.path.getmtime(path)))
            self.end_headers()

            return open(path, "rb")

        import re
        m = re.match(r"bytes=(\d+)-(\d*)", range_header)
        if m is None:
            return self.send_error(400, "Invalid Range header")

        start = int(m.group(1))
        end = m.group(2)

        if start >= file_size:
            self.send_error(416, "Requested Range Not Satisfiable")
            return None

        if end:
            end = int(end)
            if end >= file_size:
                end = file_size - 1
        else:
            end = file_size - 1

        if end < start:
            self.send_error(416, "Requested Range Not Satisfiable")
            return None

        self.send_response(206)
        ctype = self.guess_type(path)
        self.send_header("Content-Type", ctype)
        if encoding:
            self.send_header("Content-Encoding", encoding)
        self.send_header("Content-Range", f"bytes {start}-{end}/{file_size}")
        self.send_header("Accept-Ranges", "bytes")
        self.send_header("Content-Length", str(end - start + 1))
        self.send_header("Last-Modified", self.date_time_string(os.path.getmtime(path)))
        self.end_headers()

        f = open(path, "rb")
        f.seek(start)
        self.range = (start, end)
        return f

    def copyfile(self, source, outputfile):
        if hasattr(self, "range"):
            start, end = self.range
            remaining = end - start + 1
            bufsize = 64 * 1024
            while remaining > 0:
                read = source.read(min(bufsize, remaining))
                if not read:
                    break
                outputfile.write(read)
                remaining -= len(read)
            return

        super().copyfile(source, outputfile)


def accepts_encoding(header: str, coding: str) -> bool:
    """Conservatively use a compressed representation only if negotiated."""
    for entry in header.split(","):
        parts = [part.strip() for part in entry.split(";")]
        if parts[0] != coding:
            continue
        try:
            return all(float(p.split("=", 1)[1]) > 0 for p in parts[1:] if p.startswith("q="))
        except ValueError:
            return False
    return False


def main() -> None:
    parser = argparse.ArgumentParser(description="Serve browser-wasm publish output with COOP/COEP headers.")
    # Default search paths for standard .NET Wasm publish layouts
    default_dir = "artifacts/browser/wwwroot"
    parser.add_argument(
        "--dir",
        default=default_dir,
        help="Directory to serve.",
    )
    parser.add_argument("--host", default="127.0.0.1", help="Bind host.")
    parser.add_argument("--port", type=int, default=8081, help="Bind port.")
    args = parser.parse_args()

    directory = Path(args.dir).resolve()
    handler = functools.partial(CoopCoepHandler, directory=str(directory))

    with http.server.ThreadingHTTPServer((args.host, args.port), handler) as httpd:
        print(f"Serving {directory} at http://{args.host}:{args.port}")
        httpd.serve_forever()


if __name__ == "__main__":
    main()
