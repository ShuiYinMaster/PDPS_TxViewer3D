"""Strict candidate grammar for CATIA 01 4x primitive packets; no resync."""
import argparse
import collections
import json
import struct
from pathlib import Path


def count(d, p):
    if d[p] != 255:
        return d[p], p + 1
    return struct.unpack_from('<I', d, p + 1)[0], p + 5


def packet(d, p, nv, include_indices=False):
    start = p
    if d[p] != 1 or not 0x41 <= d[p+1] <= 0x4f:
        raise ValueError('not primitive header ' + d[p:p+16].hex())
    flags = d[p+1] & 15
    p += 2
    counts = []
    for bit in (1, 2, 4):
        n = 0
        if flags & bit:
            n, p = count(d, p)
        counts.append(n)
    ni, p = count(d, p)
    if ni > 10000000 or sum(counts) > 1000000:
        raise ValueError('implausible counts')
    if flags & 8:
        p += 12
    lengths = []
    for _ in range(counts[1] + counts[2]):
        n, p = count(d, p)
        lengths.append(n)
    if counts[0]*3 + sum(lengths) != ni:
        raise ValueError(f'index accounting {counts} lengths={lengths[:12]} total={ni}')
    width = 1 if nv <= 255 else 2
    end = p + ni*width
    if end > len(d):
        raise ValueError('truncated indices')
    indices = list(d[p:end]) if width == 1 else list(struct.unpack_from('>' + str(ni) + 'H', d, p))
    if indices and max(indices) >= nv:
        raise ValueError(f'index out of range max={max(indices)} nv={nv}')
    triangles = counts[0] + sum(n-2 for n in lengths)
    if any(n < 3 for n in lengths):
        raise ValueError('short strip/fan')
    degenerate = sum(len(set(indices[j:j+3])) < 3 for j in range(0, 3*counts[0], 3))
    cursor = 3*counts[0]
    for group, n in enumerate(lengths):
        seq = indices[cursor:cursor+n]
        cursor += n
        for j in range(2, n):
            tri = (seq[j-2], seq[j-1], seq[j]) if group < counts[1] else (seq[0], seq[j-1], seq[j])
            degenerate += len(set(tri)) < 3
    info = dict(offset=start, opcode=hex(0x40+flags), counts=counts,
                indices=ni, triangles=triangles, repeated_index_degenerates=degenerate, bytes=end-start)
    if include_indices:
        info.update(index_values=indices, lengths=lengths)
    return end, info


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('input', type=Path)
    ap.add_argument('output', type=Path)
    a = ap.parse_args()
    d = a.input.read_bytes()
    end = struct.unpack_from('>I', d, 8)[0]
    marker = bytes.fromhex('ffff020001')
    starts = []
    p = 64
    while True:
        p = d.find(marker, p, end)
        if p < 0:
            break
        starts.append(p)
        p += 5
    rows = []
    for i, s in enumerate(starts):
        bound = starts[i+1] if i+1 < len(starts) else end
        nv, _ = count(d, s+5)
        candidates = [(d.find(bytes.fromhex(t), s, bound), t) for t in ('0003020a','0002020a','0004020a')]
        candidates = [(p,t) for p,t in candidates if p >= 0]
        row = dict(record=i, start=s, vertices=nv, packets=[])
        rows.append(row)
        if not candidates:
            row['error'] = 'no transition'
            continue
        p, t = min(candidates)
        declared, p = count(d, p+4)
        row.update(declared=declared, transition=t)
        try:
            for k in range(declared):
                q, rec = packet(d, p, nv)
                if q > bound:
                    raise ValueError('packet crosses mesh boundary')
                row['packets'].append(rec)
                p = q
            row['end'] = p
            row['tail'] = d[p:p+24].hex()
            row['colors_match_declared'] = all(d[p+8*j] in (0x20, 0x30) and d[p+8*j+1:p+8*j+5] == bytes.fromhex('0404ffff') for j in range(declared))
            row['after_colors'] = d[p+8*declared:p+8*declared+16].hex()
        except (ValueError, struct.error, IndexError) as e:
            row['error'] = f'at 0x{p:X}: {e}'
            row['error_head'] = d[p:p+64].hex()
    packets = [p for r in rows for p in r['packets']]
    result = dict(records=len(rows), completed=sum('error' not in r for r in rows),
                  packets=len(packets), triangles=sum(p['triangles'] for p in packets),
                  repeated_index_degenerates=sum(p['repeated_index_degenerates'] for p in packets),
                  color_tables_verified=sum(r.get('colors_match_declared', False) for r in rows),
                  opcodes=dict(collections.Counter(p['opcode'] for p in packets)), rows=rows)
    a.output.write_text(json.dumps(result, indent=2), encoding='utf-8')
    print(json.dumps({k:v for k,v in result.items() if k!='rows'}))
    for r in rows:
        if 'error' in r:
            print(r['record'], len(r['packets']), r['error'], r.get('error_head',''))


if __name__ == '__main__':
    main()
