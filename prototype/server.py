#!/usr/bin/env python3
"""Multi-format viewer for the CGR / JT reverse-engineering workspace.

One process, standard library only:

    python viewer/server.py            # serves the workspace, opens a browser
    python viewer/server.py --port 9000 --no-browser

Everything the browser sees comes from this API, so the viewer works fully
offline and never needs a CDN.
"""
from __future__ import annotations

import argparse
import gzip
import hashlib
import json
import mimetypes
import os
import socket
import struct
import sys
import threading
import time
import traceback
import urllib.parse
import webbrowser
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

HERE = Path(__file__).resolve().parent
# In a PyInstaller one-file build, bundled assets land in _MEIPASS while
# __file__ also points there; in source mode both are this directory.
ASSETS = Path(getattr(sys, "_MEIPASS", HERE))
FROZEN = bool(getattr(sys, "frozen", False))
# The workspace to browse: the exe's own folder when packaged, the parent of
# viewer/ when run from source. --root overrides both.
ROOT = (Path(sys.executable).resolve().parent if FROZEN else HERE.parent)
sys.path.insert(0, str(HERE))

import meshprobe  # noqa: E402

TEXT_LIMIT = 2 * 1024 * 1024
HEX_LIMIT = 64 * 1024
CSV_LIMIT = 5000
SEARCH_LIMIT = 400
SKIP_DIRS = {
    ".git", ".hg", ".svn", "__pycache__", ".venv", "venv", "node_modules",
    ".runtime", ".pytest_cache", ".idea", ".vs", "obj", "bin",
}
JT_DECODER_RELATIVE = (
    "github-jt-parallel/ExportByColor/JtDirectCs/bin/Release/TxTools.JtDecoder.exe",
    "jt10_probe/TxTools.JtDecoder.exe",
    "jt_decoder_v8_baseline/TxTools.JtDecoder.exe",
)

IMAGE_EXT = {".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".ico", ".tif", ".tiff", ".svg"}
MESH_EXT = {".cgr", ".stl", ".obj", ".jt", ".jtmesh", ".3drep", ".3dxml", ".catpart"}
TABLE_EXT = {".csv", ".tsv"}
TEXT_EXT = {
    ".py", ".cs", ".md", ".txt", ".log", ".json", ".xml", ".vbs", ".ps1", ".sh", ".bat",
    ".cmd", ".yml", ".yaml", ".ini", ".cfg", ".toml", ".html", ".htm", ".js", ".ts", ".css",
    ".c", ".h", ".cpp", ".hpp", ".java", ".sql", ".rsp", ".lock", ".patch", ".diff", ".sln",
    ".csproj", ".config", ".manifest", ".props", ".targets", ".xaml", ".gitignore", ".editorconfig",
}
CODE_LANG = {
    ".py": "python", ".cs": "csharp", ".js": "javascript", ".ts": "typescript",
    ".json": "json", ".xml": "xml", ".html": "html", ".htm": "html", ".css": "css",
    ".md": "markdown", ".ps1": "powershell", ".sh": "shell", ".sql": "sql",
    ".yml": "yaml", ".yaml": "yaml", ".c": "c", ".h": "c", ".cpp": "cpp", ".hpp": "cpp",
}


def kind_of(path: Path) -> str:
    suffix = path.suffix.lower()
    if suffix in IMAGE_EXT:
        return "image"
    if suffix in TABLE_EXT:
        return "table"
    if suffix in MESH_EXT:
        return "mesh"
    if suffix in TEXT_EXT:
        return "text"
    if suffix == "" and path.is_file():
        return "binary"
    return "binary"


def safe_resolve(rel: str) -> Path:
    rel = (rel or "").strip().replace("\\", "/").lstrip("/")
    target = (ROOT / rel).resolve()
    try:
        target.relative_to(ROOT.resolve())
    except ValueError:
        raise PermissionError("path escapes the workspace")
    return target


def rel_of(path: Path) -> str:
    return path.resolve().relative_to(ROOT.resolve()).as_posix()


def decode_text(data: bytes) -> tuple[str, str]:
    for encoding in ("utf-8-sig", "utf-8", "gb18030", "utf-16"):
        try:
            return data.decode(encoding), encoding
        except (UnicodeDecodeError, UnicodeError):
            continue
    return data.decode("latin-1"), "latin-1"


def human_size(value: int) -> str:
    for unit in ("B", "KB", "MB", "GB"):
        if value < 1024 or unit == "GB":
            return f"{value:.0f} {unit}" if unit == "B" else f"{value:.1f} {unit}"
        value /= 1024
    return f"{value:.1f} GB"


def find_jt_decoder() -> Path | None:
    for relative in JT_DECODER_RELATIVE:
        candidate = ROOT / relative
        if candidate.is_file():
            return candidate
    return None


# --------------------------------------------------------------------------- #
# mesh payload
# --------------------------------------------------------------------------- #
def mesh_payload(path: Path) -> bytes:
    started = time.perf_counter()
    decoded = meshprobe.decode(path, jt_decoder=find_jt_decoder(), workdir=None)
    elapsed = (time.perf_counter() - started) * 1000

    vertices = decoded["vertices"]
    faces = decoded["triangles"]
    colours = decoded["colours"]
    positions = bytearray(12 * len(vertices))
    for index, (x, y, z) in enumerate(vertices):
        struct.pack_into("<3f", positions, 12 * index, x, y, z)
    indices = bytearray(12 * len(faces))
    for index, (a, b, c) in enumerate(faces):
        struct.pack_into("<3I", indices, 12 * index, a, b, c)
    palette = bytearray()
    if colours:
        palette = bytearray(3 * len(colours))
        for index, (r, g, b) in enumerate(colours):
            palette[3 * index : 3 * index + 3] = bytes((r, g, b))

    header = {
        "kind": decoded["kind"],
        "vertices": len(vertices),
        "triangles": len(faces),
        "hasColours": bool(palette),
        "bbox": decoded["bbox"],
        "extent": decoded["extent"],
        "diagonal": decoded["diagonal"],
        "leaves": decoded["leaves"][:200],
        "leafCount": len(decoded["leaves"]),
        "warnings": decoded["warnings"][:20],
        "decodeMs": round(elapsed, 1),
        "name": path.name,
        "size": path.stat().st_size,
    }
    raw = json.dumps(header, ensure_ascii=False).encode("utf-8")
    # Typed-array views in the browser require 4-byte alignment of the binary
    # blocks that follow the header, so pad the JSON with trailing whitespace
    # (legal in JSON) instead of shifting the payload.
    raw += b" " * ((-len(raw)) % 4)
    return b"MSH1" + struct.pack("<I", len(raw)) + raw + bytes(positions) + bytes(indices) + bytes(palette)


# --------------------------------------------------------------------------- #
# HTTP
# --------------------------------------------------------------------------- #
class Handler(BaseHTTPRequestHandler):
    server_version = "TxViewer/1.0"
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt: str, *args) -> None:  # quieter console
        if "/api/mesh" in (self.path or "") or "/api/raw" in (self.path or ""):
            return
        sys.stderr.write("  %s %s\n" % (self.command, self.path))

    # -- helpers ---------------------------------------------------------- #
    def send_bytes(self, payload: bytes, content_type: str, status: int = 200,
                   cache: bool = False, download_name: str | None = None) -> None:
        body = payload
        if len(payload) > 4096 and "gzip" in (self.headers.get("Accept-Encoding") or ""):
            compressed = gzip.compress(payload, 5)
            if len(compressed) < len(payload) * 0.92:
                body = compressed
                self.send_response(status)
                self.send_header("Content-Encoding", "gzip")
                self.send_header("Content-Length", str(len(body)))
                self.send_header("Content-Type", content_type)
                self.send_header("Cache-Control", "no-store" if not cache else "max-age=60")
                if download_name:
                    self.send_header("Content-Disposition", f'attachment; filename="{download_name}"')
                self.end_headers()
                self.wfile.write(body)
                return
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store" if not cache else "max-age=60")
        if download_name:
            self.send_header("Content-Disposition", f'attachment; filename="{download_name}"')
        self.end_headers()
        if self.command != "HEAD":
            self.wfile.write(body)

    def send_json(self, value, status: int = 200) -> None:
        self.send_bytes(json.dumps(value, ensure_ascii=False).encode("utf-8"),
                        "application/json; charset=utf-8", status)

    def fail(self, status: int, message: str) -> None:
        self.send_json({"error": message}, status)

    def query(self) -> dict:
        parsed = urllib.parse.urlsplit(self.path)
        pairs = urllib.parse.parse_qs(parsed.query, keep_blank_values=True)
        return {key: values[0] for key, values in pairs.items()}

    # -- routes ----------------------------------------------------------- #
    def do_GET(self) -> None:  # noqa: N802
        parsed = urllib.parse.urlsplit(self.path)
        route = parsed.path
        try:
            if route in ("/", "/index.html"):
                self.send_bytes((ASSETS / "app.html").read_bytes(), "text/html; charset=utf-8")
            elif route == "/favicon.ico":
                self.send_bytes(b"", "image/x-icon", 204)
            elif route == "/api/tree":
                self.api_tree()
            elif route == "/api/search":
                self.api_search()
            elif route == "/api/meta":
                self.api_meta()
            elif route == "/api/raw":
                self.api_raw()
            elif route == "/api/text":
                self.api_text()
            elif route == "/api/hex":
                self.api_hex()
            elif route == "/api/csv":
                self.api_csv()
            elif route == "/api/mesh":
                self.api_mesh()
            elif route == "/api/health":
                self.send_json({"ok": True, "app": "TxViewer", "root": str(ROOT),
                                "jt": str(find_jt_decoder() or "")})
            else:
                self.fail(404, "not found")
        except PermissionError as error:
            self.fail(403, str(error))
        except FileNotFoundError as error:
            self.fail(404, str(error))
        except Exception as error:  # noqa: BLE001
            traceback.print_exc()
            self.fail(500, f"{type(error).__name__}: {error}")

    def do_HEAD(self) -> None:  # noqa: N802
        self.do_GET()

    # -- endpoints -------------------------------------------------------- #
    def api_tree(self) -> None:
        params = self.query()
        target = safe_resolve(params.get("path", ""))
        if not target.exists():
            return self.fail(404, "path not found")
        if not target.is_dir():
            return self.fail(400, "not a directory")
        show_all = params.get("all") == "1"
        entries = []
        with os.scandir(target) as iterator:
            for item in iterator:
                try:
                    is_dir = item.is_dir()
                    if not show_all and item.name in SKIP_DIRS:
                        continue
                    stat = item.stat()
                    entry = {
                        "name": item.name,
                        "path": rel_of(Path(item.path)),
                        "dir": is_dir,
                        "size": 0 if is_dir else stat.st_size,
                        "sizeText": "" if is_dir else human_size(stat.st_size),
                        "mtime": int(stat.st_mtime),
                    }
                    if is_dir:
                        try:
                            entry["children"] = sum(1 for _ in os.scandir(item.path))
                        except OSError:
                            entry["children"] = 0
                    else:
                        entry["kind"] = kind_of(Path(item.path))
                    entries.append(entry)
                except OSError:
                    continue
        entries.sort(key=lambda e: (not e["dir"], e["name"].lower()))
        parent = rel_of(target.parent) if target != ROOT.resolve() else ""
        self.send_json({"path": rel_of(target) if target != ROOT.resolve() else "",
                        "parent": parent, "entries": entries[:4000],
                        "truncated": len(entries) > 4000})

    def api_search(self) -> None:
        params = self.query()
        needle = (params.get("q") or "").strip().lower()
        if len(needle) < 2:
            return self.send_json({"results": []})
        results = []
        deadline = time.time() + 6.0
        for current, dirs, files in os.walk(ROOT):
            dirs[:] = [d for d in dirs if d not in SKIP_DIRS and not d.startswith("$")]
            if time.time() > deadline or len(results) >= SEARCH_LIMIT:
                break
            for name in files:
                if needle in name.lower():
                    full = Path(current) / name
                    try:
                        stat = full.stat()
                    except OSError:
                        continue
                    results.append({"name": name, "path": rel_of(full), "dir": False,
                                    "size": stat.st_size, "sizeText": human_size(stat.st_size),
                                    "mtime": int(stat.st_mtime), "kind": kind_of(full)})
                    if len(results) >= SEARCH_LIMIT:
                        break
        results.sort(key=lambda r: (len(r["path"]), r["path"]))
        self.send_json({"results": results, "limit": SEARCH_LIMIT})

    def api_meta(self) -> None:
        params = self.query()
        target = safe_resolve(params.get("path", ""))
        if not target.is_file():
            return self.fail(404, "file not found")
        stat = target.stat()
        info = {
            "name": target.name,
            "path": rel_of(target),
            "size": stat.st_size,
            "sizeText": human_size(stat.st_size),
            "mtime": int(stat.st_mtime),
            "kind": kind_of(target),
            "suffix": target.suffix.lower(),
            "lang": CODE_LANG.get(target.suffix.lower(), ""),
        }
        if stat.st_size <= 32 * 1024 * 1024:
            digest = hashlib.sha256()
            with target.open("rb") as handle:
                for chunk in iter(lambda: handle.read(1024 * 1024), b""):
                    digest.update(chunk)
            info["sha256"] = digest.hexdigest()
        if target.suffix.lower() in MESH_EXT:
            info["meshSupported"] = target.suffix.lower() in {".cgr", ".stl", ".obj", ".jt", ".jtmesh"}
        self.send_json(info)

    def api_raw(self) -> None:
        params = self.query()
        target = safe_resolve(params.get("path", ""))
        if not target.is_file():
            return self.fail(404, "file not found")
        content_type = mimetypes.guess_type(target.name)[0] or "application/octet-stream"
        if target.suffix.lower() == ".bmp":
            content_type = "image/bmp"
        download = params.get("download") == "1"
        self.send_bytes(target.read_bytes(), content_type,
                        download_name=target.name if download else None)

    def api_text(self) -> None:
        params = self.query()
        target = safe_resolve(params.get("path", ""))
        if not target.is_file():
            return self.fail(404, "file not found")
        size = target.stat().st_size
        offset = max(0, int(params.get("offset", 0) or 0))
        limit = min(TEXT_LIMIT, max(1024, int(params.get("limit", TEXT_LIMIT) or TEXT_LIMIT)))
        with target.open("rb") as handle:
            handle.seek(offset)
            data = handle.read(limit)
        text, encoding = decode_text(data)
        self.send_json({
            "text": text, "encoding": encoding, "offset": offset, "size": size,
            "truncated": offset + len(data) < size,
            "nextOffset": offset + len(data),
            "name": target.name,
            "lang": CODE_LANG.get(target.suffix.lower(), ""),
        })

    def api_hex(self) -> None:
        params = self.query()
        target = safe_resolve(params.get("path", ""))
        if not target.is_file():
            return self.fail(404, "file not found")
        size = target.stat().st_size
        offset = max(0, int(params.get("offset", 0) or 0))
        count = min(HEX_LIMIT, max(256, int(params.get("count", 8192) or 8192)))
        with target.open("rb") as handle:
            handle.seek(offset)
            data = handle.read(count)
        rows = []
        for index in range(0, len(data), 16):
            chunk = data[index : index + 16]
            rows.append({
                "offset": offset + index,
                "hex": " ".join(f"{byte:02x}" for byte in chunk),
                "ascii": "".join(chr(byte) if 32 <= byte < 127 else "." for byte in chunk),
            })
        self.send_json({"rows": rows, "offset": offset, "size": size,
                        "nextOffset": offset + len(data), "truncated": offset + len(data) < size})

    def api_csv(self) -> None:
        params = self.query()
        target = safe_resolve(params.get("path", ""))
        if not target.is_file():
            return self.fail(404, "file not found")
        import csv

        offset = max(0, int(params.get("offset", 0) or 0))
        limit = min(CSV_LIMIT, max(10, int(params.get("limit", 300) or 300)))
        delimiter = "\t" if target.suffix.lower() == ".tsv" else ","
        rows = []
        with target.open("r", encoding="utf-8-sig", errors="replace", newline="") as handle:
            reader = csv.reader(handle, delimiter=delimiter)
            header = next(reader, [])
            for index, row in enumerate(reader):
                if index < offset:
                    continue
                if len(rows) >= limit:
                    break
                rows.append(row)
        self.send_json({"columns": header, "rows": rows, "offset": offset,
                        "nextOffset": offset + len(rows), "name": target.name,
                        "hasMore": len(rows) == limit})

    def api_mesh(self) -> None:
        params = self.query()
        target = safe_resolve(params.get("path", ""))
        if not target.is_file():
            return self.fail(404, "file not found")
        payload = mesh_payload(target)
        self.send_bytes(payload, "application/octet-stream")


def free_port(preferred: int) -> int:
    for port in range(preferred, preferred + 40):
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as probe:
            probe.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            try:
                probe.bind(("127.0.0.1", port))
                return port
            except OSError:
                continue
    raise SystemExit("no free port found")


def fatal(message: str) -> None:
    """Report a startup failure even when running without a console."""
    try:
        print(message)
    except Exception:  # noqa: BLE001
        pass
    if FROZEN:
        try:
            import ctypes
            ctypes.windll.user32.MessageBoxW(None, message, "TxViewer", 0x10)
        except Exception:  # noqa: BLE001
            pass


def existing_instance() -> int | None:
    """Find an already-running viewer so a second double-click just opens it."""
    for port in range(8765, 8806):
        try:
            with socket.create_connection(("127.0.0.1", port), timeout=0.12) as probe:
                probe.sendall(b"GET /api/health HTTP/1.0\r\n\r\n")
                data = probe.recv(400)
                if b'"app": "TxViewer"' in data or b'"app":"TxViewer"' in data:
                    return port
        except OSError:
            continue
    return None


def minimize_console() -> None:
    """A console build keeps the .NET JT decoder working; minimise it so the
    tool behaves like a windowed app while staying closable from the taskbar."""
    if not FROZEN:
        return
    try:
        import ctypes
        hwnd = ctypes.windll.kernel32.GetConsoleWindow()
        if hwnd:
            ctypes.windll.user32.ShowWindow(hwnd, 6)  # SW_MINIMIZE
    except Exception:  # noqa: BLE001
        pass


def setup_logging() -> Path | None:
    """Keep a log file; only redirect when the build has no console streams."""
    if not FROZEN:
        return None
    if sys.stdout is not None and sys.stderr is not None:
        return None
    import tempfile

    base = Path(os.environ.get("LOCALAPPDATA") or tempfile.gettempdir()) / "TxViewer"
    target = base / "txviewer.log"
    try:
        base.mkdir(parents=True, exist_ok=True)
        handle = open(target, "w", encoding="utf-8", buffering=1)
    except OSError:
        try:
            handle = open(os.devnull, "w")
        except OSError:
            return None
    sys.stdout = handle
    sys.stderr = handle
    return target


def main() -> int:
    global ROOT
    parser = argparse.ArgumentParser(description="Multi-format viewer for this workspace")
    parser.add_argument("--port", type=int, default=8765)
    parser.add_argument("--no-browser", action="store_true")
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--root", help="工作区目录（默认：exe 所在目录）")
    parser.add_argument("--allow-multiple", action="store_true", help="跳过单实例检测")
    args = parser.parse_args()

    log_path = setup_logging()

    if args.root:
        candidate = Path(args.root).expanduser()
        try:
            candidate = candidate.resolve()
        except OSError:
            pass
        if not candidate.is_dir():
            fatal(f"指定的工作区目录不存在：{candidate}")
            return 2
        ROOT = candidate
    if not ROOT.is_dir():
        fatal(f"找不到工作区目录：{ROOT}\n请把 exe 放到要浏览的目录里，或用 --root 指定。")
        return 2

    if not args.allow_multiple:
        running = existing_instance()
        if running:
            url = f"http://127.0.0.1:{running}/"
            print(f"already running at {url}")
            if not args.no_browser:
                webbrowser.open(url)
            return 0

    try:
        port = free_port(args.port)
        server = ThreadingHTTPServer((args.host, port), Handler)
    except Exception as error:  # noqa: BLE001
        fatal(f"启动失败：{type(error).__name__}: {error}")
        return 1

    server.daemon_threads = True
    url = f"http://{args.host}:{port}/"
    print("=" * 68)
    print("  TxViewer  ·  multi-format workspace viewer")
    print(f"  root      : {ROOT}")
    print(f"  address   : {url}")
    print(f"  jt decoder: {find_jt_decoder() or 'not found (JT preview disabled)'}")
    if log_path:
        print(f"  log       : {log_path}")
    print("  关闭本窗口即退出")
    print("=" * 68)
    minimize_console()
    if not args.no_browser:
        threading.Timer(0.6, lambda: webbrowser.open(url)).start()
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        print("\nstopped")
    finally:
        server.server_close()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
