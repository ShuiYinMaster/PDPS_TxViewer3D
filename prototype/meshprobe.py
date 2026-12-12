"""Tolerant mesh decoding for the multi-format viewer.

The research scripts in this repository each enforce one exact byte pattern
(one colour record shape, one normal framing, one index width).  A viewer has a
different job: show as much correct geometry as possible and report exactly
what was skipped.  So this module reuses the *verified* grammar helpers
(count / packet / xyz / triangles) but degrades instead of aborting:

  * leaf bounds fall back to the next marker when the 95 FF record is bogus
  * normal framing is optional (viewer shades flat by default)
  * any 8-byte colour record is accepted; unknown shapes become neutral grey
  * degenerate / repeated-index triangles are dropped and counted

Nothing here writes files or invents geometry.
"""
from __future__ import annotations

import math
import struct
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
PROJECT = HERE.parent
TOOLS = PROJECT / "catia_to_jt" / "tools"
# Frozen builds carry their own copy of the verified decoders under vendor/,
# so the exe does not depend on the surrounding research tree. vendor is
# appended last so it wins (insert(0) puts the newest entry first).
VENDOR = Path(getattr(sys, "_MEIPASS", HERE)) / "vendor"
for _p in (str(HERE), str(PROJECT), str(TOOLS), str(VENDOR)):
    if _p not in sys.path:
        sys.path.insert(0, _p)

from _native_primitive_decoder import count, packet  # noqa: E402
from _native_xyz_decoder import triangles, xyz  # noqa: E402

MARKER = bytes.fromhex("ffff020001")
TRANSITIONS = ("0003020a", "0002020a", "0004020a")
MAX_TRIANGLES = 3_000_000
MAX_VERTICES = 2_000_000
MAX_BYTES = 512 * 1024 * 1024


class MeshError(ValueError):
    pass


# --------------------------------------------------------------------------- #
# leaf discovery
# --------------------------------------------------------------------------- #
def find_leaf_bounds(data: bytes) -> list[tuple[int, int]]:
    """Locate mesh markers and their enclosing extents without trusting the shell."""
    starts: list[int] = []
    position = 0
    while True:
        position = data.find(MARKER, position)
        if position < 0:
            break
        starts.append(position)
        position += 5
    bounds: list[tuple[int, int]] = []
    for index, start in enumerate(starts):
        next_marker = starts[index + 1] if index + 1 < len(starts) else len(data)
        end = next_marker - 41 if index + 1 < len(starts) else len(data)
        envelope = start - 41
        if envelope >= 0 and data[envelope : envelope + 2] == b"\x95\xff":
            declared = struct.unpack_from("<I", data, envelope + 2)[0]
            candidate = envelope + 1 + declared
            if start < candidate <= len(data):
                end = candidate
        if end <= start:
            end = len(data)
        bounds.append((start, min(end, len(data))))
    return bounds


def _transition_offset(data: bytes, begin: int, end: int) -> int | None:
    hits = []
    for tag in TRANSITIONS:
        found = data.find(bytes.fromhex(tag), begin, end)
        if found >= 0:
            hits.append(found)
    return min(hits) if hits else None


def _read_colour(data: bytes, offset: int) -> tuple[int, int, int] | None:
    record = data[offset : offset + 8]
    if len(record) != 8:
        return None
    # Observed shapes: 30 04 04 ff ff B G R  and 20 04 04 ff ff B G R
    if record[1:5] == b"\x04\x04\xff\xff" and record[0] in (0x20, 0x30):
        blue, green, red = record[5], record[6], record[7]
        return (red, green, blue)
    return None


# --------------------------------------------------------------------------- #
# CGR / CFV
# --------------------------------------------------------------------------- #
def decode_cgr(data: bytes) -> dict:
    if len(data) > MAX_BYTES:
        raise MeshError(f"file is {len(data) / 1048576:.0f} MB; mesh preview is limited to "
                        f"{MAX_BYTES // 1048576} MB")
    bounds = find_leaf_bounds(data)
    if not bounds:
        raise MeshError("no native mesh marker (ff ff 02 00 01) found in this container")

    vertices: list[tuple[float, float, float]] = []
    faces: list[tuple[int, int, int]] = []
    colours: list[tuple[int, int, int]] = []
    leaves: list[dict] = []
    warnings: list[str] = []
    dropped = 0

    for leaf_index, (start, end) in enumerate(bounds):
        view = data[:end]
        try:
            local, info = xyz(view, start)
        except Exception as error:  # noqa: BLE001 - tolerant by design
            warnings.append(f"leaf {leaf_index}: coordinate block rejected ({error})")
            continue
        if not local:
            warnings.append(f"leaf {leaf_index}: zero vertices")
            continue
        if any(not math.isfinite(value) for point in local for value in point):
            warnings.append(f"leaf {leaf_index}: non-finite coordinate, skipped")
            continue
        if len(vertices) + len(local) > MAX_VERTICES:
            warnings.append("vertex budget reached; remaining leaves skipped")
            break

        cursor = info["coordinates_end"]
        position = _transition_offset(data, cursor, end)
        if position is None:
            warnings.append(f"leaf {leaf_index}: no primitive transition found, skipped")
            continue
        try:
            declared, position = count(data, position + 4)
        except Exception:  # noqa: BLE001
            warnings.append(f"leaf {leaf_index}: primitive count unreadable")
            continue
        if not 0 < declared <= 1_000_000:
            warnings.append(f"leaf {leaf_index}: implausible packet count {declared}")
            continue

        base = len(vertices)
        vertices.extend(local)
        colour_cursor = None
        packets = 0
        leaf_triangles = 0
        for packet_index in range(declared):
            try:
                position, record = packet(data[:end], position, len(local), True)
            except Exception as error:  # noqa: BLE001
                warnings.append(f"leaf {leaf_index}: packet {packet_index} rejected ({error})")
                break
            if colour_cursor is None:
                colour_cursor = position
            packets += 1
            colour = _read_colour(data, colour_cursor + 8 * packet_index) or (168, 172, 180)
            for triangle in triangles(record):
                if len(set(triangle)) != 3:
                    dropped += 1
                    continue
                if max(triangle) >= len(local):
                    dropped += 1
                    continue
                faces.append((base + triangle[0], base + triangle[1], base + triangle[2]))
                colours.append(colour)
                leaf_triangles += 1
            if len(faces) > MAX_TRIANGLES:
                warnings.append("triangle budget reached; remaining packets skipped")
                break
        leaves.append({
            "index": leaf_index,
            "offset": start,
            "vertices": len(local),
            "packets": packets,
            "declared": declared,
            "triangles": leaf_triangles,
        })
        if len(faces) > MAX_TRIANGLES:
            break

    if not faces:
        raise MeshError("; ".join(warnings[:4]) or "no triangles decoded")
    if dropped:
        warnings.append(f"{dropped} degenerate or out-of-range triangles dropped")
    return _finish(vertices, faces, colours, leaves, warnings, "cgr")


def decode_stl(data: bytes) -> dict:
    vertices: list[tuple[float, float, float]] = []
    faces: list[tuple[int, int, int]] = []
    if len(data) >= 84:
        declared = struct.unpack_from("<I", data, 80)[0]
        if 84 + 50 * declared == len(data) and declared:
            for record in struct.iter_unpack("<12fH", data[84:]):
                base = len(vertices)
                vertices.extend([record[3:6], record[6:9], record[9:12]])
                faces.append((base, base + 1, base + 2))
            return _finish(vertices, faces, [], [], [], "stl")
    text = data.decode("utf-8", "replace")
    for line in text.splitlines():
        line = line.strip()
        if not line.lower().startswith("vertex"):
            continue
        parts = line.split()
        if len(parts) != 4:
            continue
        try:
            vertices.append((float(parts[1]), float(parts[2]), float(parts[3])))
        except ValueError:
            continue
    for index in range(0, len(vertices) - 2, 3):
        faces.append((index, index + 1, index + 2))
    if not faces:
        raise MeshError("no triangles in STL")
    return _finish(vertices, faces, [], [], [], "stl")


def decode_obj(data: bytes) -> dict:
    vertices: list[tuple[float, float, float]] = []
    faces: list[tuple[int, int, int]] = []
    for raw in data.decode("utf-8", "replace").splitlines():
        line = raw.strip()
        if line.startswith("v "):
            parts = line.split()
            try:
                vertices.append((float(parts[1]), float(parts[2]), float(parts[3])))
            except (ValueError, IndexError):
                continue
        elif line.startswith("f "):
            parts = line.split()[1:]
            ids = []
            for token in parts:
                try:
                    ids.append(int(token.split("/")[0]))
                except ValueError:
                    break
            if len(ids) < 3:
                continue
            resolved = [i - 1 if i > 0 else len(vertices) + i for i in ids]
            for k in range(1, len(resolved) - 1):
                faces.append((resolved[0], resolved[k], resolved[k + 1]))
    if not faces:
        raise MeshError("no faces in OBJ")
    return _finish(vertices, faces, [], [], [], "obj")


def decode_jtmesh(data: bytes) -> dict:
    """JTMESH01/02 as produced by TxTools.JtDecoder.exe."""
    if len(data) < 52:
        raise MeshError("truncated JTMESH")
    magic = data[:8]
    version = struct.unpack_from("<I", data, 8)[0]
    rgba = magic == b"JTMESH02" and version == 2
    if not rgba and not (magic == b"JTMESH01" and version == 1):
        raise MeshError("unsupported JTMESH protocol")
    nv, nf = struct.unpack_from("<II", data, 44)
    width = 32 if rgba else 31
    if not 0 < nv <= MAX_VERTICES or not 0 < nf <= MAX_TRIANGLES:
        raise MeshError("implausible JTMESH counts")
    if len(data) != 52 + 12 * nv + width * nf:
        raise MeshError("JTMESH length does not match its header")
    vertices = list(struct.iter_unpack("<3f", data[52 : 52 + 12 * nv]))
    faces = []
    colours = []
    surfaces: dict[int, int] = {}
    for index in range(nf):
        offset = 52 + 12 * nv + width * index
        tri = struct.unpack_from("<3i", data, offset)
        if any(v < 0 or v >= nv for v in tri):
            continue
        surface = struct.unpack_from("<i", data, offset + (16 if rgba else 15))[0]
        faces.append(tri)
        surfaces[surface] = surfaces.get(surface, 0) + 1
        if rgba:
            r, g, b, a = struct.unpack_from("<4B", data, offset + 12)
            colours.append((r, g, b) if a else (168, 172, 180))
        else:
            colours.append((168, 172, 180))
    if not faces:
        raise MeshError("no usable JT triangles")
    leaves = [{"surface": key, "triangles": value} for key, value in sorted(surfaces.items())]
    return _finish(vertices, faces, colours, leaves, [], "jt")


def _finish(vertices, faces, colours, leaves, warnings, kind) -> dict:
    lo = [min(point[i] for point in vertices) for i in range(3)]
    hi = [max(point[i] for point in vertices) for i in range(3)]
    extent = [hi[i] - lo[i] for i in range(3)]
    if not all(math.isfinite(value) for value in lo + hi):
        raise MeshError("non-finite bounding box")
    return {
        "kind": kind,
        "vertices": vertices,
        "triangles": faces,
        "colours": colours if len(colours) == len(faces) else [],
        "leaves": leaves,
        "warnings": warnings,
        "bbox": [lo, hi],
        "extent": extent,
        "diagonal": math.sqrt(sum(value * value for value in extent)),
    }


def decode(path: Path, jt_decoder: Path | None = None, workdir: Path | None = None) -> dict:
    suffix = path.suffix.lower()
    data = path.read_bytes()
    if suffix == ".cgr":
        return decode_cgr(data)
    if suffix == ".stl":
        return decode_stl(data)
    if suffix == ".obj":
        return decode_obj(data)
    if suffix == ".jtmesh":
        return decode_jtmesh(data)
    if suffix == ".jt":
        return _decode_jt(path, jt_decoder, workdir)
    raise MeshError(f"no 3D decoder for {suffix}")


def _decode_jt(path: Path, jt_decoder: Path | None, workdir: Path | None) -> dict:
    import shutil
    import subprocess
    import tempfile
    import uuid

    if jt_decoder is None or not Path(jt_decoder).is_file():
        raise MeshError("JT 需要 TxTools.JtDecoder.exe，未找到解码器")
    # System temp by default: decoding leaves scratch files behind and the
    # workspace should stay clean.
    work = Path(tempfile.mkdtemp(prefix=f"txviewer_jt_{uuid.uuid4().hex[:8]}_",
                                 dir=str(workdir) if workdir else None))
    target = work / "decoded.jtmesh"
    out_log, err_log = work / "stdout.log", work / "stderr.log"
    try:
        # Redirect to files instead of pipes: the decoder writes a long material
        # trace and pipe buffering inside a request thread proved unreliable.
        with out_log.open("wb") as out, err_log.open("wb") as err:
            result = subprocess.run(
                [str(jt_decoder), str(path), str(target)],
                stdout=out,
                stderr=err,
                timeout=180,
                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
            )
        if result.returncode or not target.is_file():
            raw = (out_log.read_bytes() if out_log.exists() else b"") + \
                  (err_log.read_bytes() if err_log.exists() else b"")
            lines = [line.strip() for line in raw.decode("utf-8", "replace").splitlines() if line.strip()]
            tail = " | ".join(lines[-3:]) if lines else "无诊断输出"
            raise MeshError(
                f"JT 解码器返回 {result.returncode}：{tail[:300]}"
                "（该 JT 的顶点绑定或版本可能超出 TxTools.JtDecoder 的支持范围）"
            )
        return decode_jtmesh(target.read_bytes())
    finally:
        shutil.rmtree(work, ignore_errors=True)


if __name__ == "__main__":
    import json

    sample = sys.argv[1]
    decoded = decode(Path(sample))
    print(json.dumps({k: v for k, v in decoded.items()
                      if k not in ("vertices", "triangles", "colours")}, indent=2, ensure_ascii=False))
    print("first vertex", decoded["vertices"][0], "first triangle", decoded["triangles"][0])
