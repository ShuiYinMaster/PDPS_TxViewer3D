"""Read the observed CFV2 allocation records; no CATIA/COM dependency.

This is a bounded container reader, not a CATPart B-Rep/OSM decoder.
Offsets are based on the final directory addressed by the file header.
"""
from __future__ import annotations

import hashlib
import re
import struct

MAGIC = b'V5_CFV2\0'
DIRECTORY_MAGIC = b'CATIA_V5 CB0001\0'


def u32(data: bytes, offset: int) -> int:
    if offset < 0 or offset + 4 > len(data):
        raise ValueError(f'Truncated u32 at {offset:#x}')
    return struct.unpack_from('>I', data, offset)[0]


def preceding_name(data: bytes, position: int, lower: int, descriptor_start: int | None) -> str | None:
    if descriptor_start is None or descriptor_start < lower or descriptor_start + 80 > position:
        return None
    # The byte count itself can look like an ASCII character (e.g. 0x0040).
    # Do not include it in the string, as a regex string sweep would do.
    length = u32(data, descriptor_start + 76)
    text_start = descriptor_start + 80
    if length >= 2 and length % 2 == 0 and text_start + length == position:
        if data[text_start:text_start + 2] in {b'\x00\x03', b'\x00\x05'}:
            text_start += 2
    elif u32(data, descriptor_start) == 0:
        text_start = descriptor_start + 86  # observed root identity form
    else:
        return None
    raw = data[text_start:position]
    if len(raw) < 4 or len(raw) % 2 or raw[-2:] != b'\0\0':
        return None
    try:
        text = raw[:-2].decode('utf-16be')
    except UnicodeDecodeError:
        return None
    return text if text and all(c.isprintable() for c in text) else None


def read_container(data: bytes) -> dict:
    data = bytes(data)
    if len(data) < 80 or data[:8] != MAGIC:
        raise ValueError('Only the observed V5_CFV2 native container is supported')
    directory = u32(data, 8)
    directory_bytes = u32(data, 12)
    if directory < 64 or directory + directory_bytes != len(data):
        raise ValueError('Header directory range does not match file size')
    if data[directory:directory + len(DIRECTORY_MAGIC)] != DIRECTORY_MAGIC:
        raise ValueError('No directory magic at the header-selected offset')
    if data[-8:] != b'CB__END\0' or u32(data, len(data) - 12) != directory_bytes:
        raise ValueError('Final directory footer does not match header')
    records = []
    position = directory + 64
    while position + 86 <= len(data) - 12:
        length = u32(data, position)
        if length < 86 or (length - 86) % 20 or position + length > len(data) - 12:
            position += 1
            continue
        identity = u32(data, position + 4)
        kind = struct.unpack_from('>H', data, position + 8)[0]
        count = u32(data, position + 82)
        if kind > 2 or not 0 < identity < 1000000 or length != 86 + count * 20:
            position += 1
            continue
        parent = u32(data, position + 10)
        declared = u32(data, position + 14)
        extents = []
        expected_logical = 0
        for index in range(count):
            entry = position + 86 + index * 20
            physical, stored, repeated, logical, flags = struct.unpack_from('>5I', data, entry)
            if stored != repeated or (kind == 2 and logical != expected_logical):
                raise ValueError(f'Extent length/logical continuity mismatch at {entry:#x}')
            if physical < 64 or physical + stored > directory:
                raise ValueError(f'Extent outside data region at {entry:#x}')
            expected_logical += stored
            extents.append({'physical_offset': physical, 'bytes': stored,
                            'logical_offset': logical, 'flags': flags})
        if kind == 2 and expected_logical != declared:
            raise ValueError(f'Allocation total mismatch at {position:#x}')
        stream = b''.join(data[e['physical_offset']:e['physical_offset'] + e['bytes']]
                          for e in extents)
        descriptor_start = records[-1]['record_offset'] + records[-1]['record_bytes'] if records else None
        records.append({'record_offset': position, 'record_bytes': length,
                        'id': identity, 'kind': kind, 'allocation_owner_field': parent,
                        'descriptor_parent_id': u32(data, descriptor_start) if descriptor_start is not None else 0,
                        'name': preceding_name(data, position, directory, descriptor_start),
                        'declared_bytes_field': declared, 'bytes': expected_logical,
                        'extent_count': count, 'extents': extents,
                        'sha256': hashlib.sha256(stream).hexdigest(),
                        'prefix_hex': stream[:32].hex()})
        position += length
    if not records or records[0]['record_offset'] != directory + 64:
        raise ValueError('Initial allocation record was not recognized')
    ids = {r['id'] for r in records}
    if len(ids) != len(records) or ids != set(range(1, len(records) + 1)):
        raise ValueError('Directory record IDs are duplicated or non-contiguous')
    if any(r['descriptor_parent_id'] and r['descriptor_parent_id'] not in ids for r in records):
        raise ValueError('Directory record has an unknown parent ID')
    by_id = {r['id']: r for r in records}
    for record in records:
        seen = set()
        node = record['id']
        while node:
            if node in seen:
                raise ValueError('Cycle in container storage tree')
            seen.add(node)
            node = by_id[node]['descriptor_parent_id']
    return {'schema': 'catia-to-jt.cfv2.v1', 'bytes': len(data),
            'sha256': hashlib.sha256(data).hexdigest(),
            'directory_offset': directory, 'directory_bytes': directory_bytes,
            'directory_magic_offsets': [m.start() for m in re.finditer(re.escape(DIRECTORY_MAGIC), data)],
            'allocation_records': records,
            'scope': 'Observed CFV2 allocations validated; OSM, assembly semantics and geometry not decoded'}


def extract_stream(data: bytes, record: dict) -> bytes:
    stream = b''.join(data[e['physical_offset']:e['physical_offset'] + e['bytes']]
                      for e in record['extents'])
    if len(stream) != record['bytes'] or hashlib.sha256(stream).hexdigest() != record['sha256']:
        raise ValueError('Extracted stream does not match validated record')
    return stream
