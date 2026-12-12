"""Bounded native cache normal section, inferred from controlled and project samples.

This recovers framing and code consumption only, not normal-to-vertex binding.
"""
from collections import Counter
import math
import struct

def compact(data,p,end):
    if p>=end:raise ValueError('Truncated compact count')
    if data[p]!=255:return data[p],p+1
    if p+5>end:raise ValueError('Truncated wide compact count')
    return struct.unpack_from('<I',data,p+1)[0],p+5

def normal_section(data,position,normal_count,end):
    if not 0<=position<=end<=len(data):raise ValueError('Invalid normal section range')
    if not 0<=normal_count<=5000000:raise ValueError('Normal count outside research limit')
    start=position
    if normal_count==0:
        # Controlled box fixtures and project leaves omit both count and bitmap.
        nw=0;word_start=position;bitmap_start=position;bitmap_bytes=0;tolerance_start=position
    else:
        nw,position=compact(data,position,end)
        word_start=position
        bitmap_start=word_start+2*nw
        bitmap_bytes=(normal_count+1)//2
        tolerance_start=bitmap_start+bitmap_bytes
    if tolerance_start+8>end:raise ValueError('Normal section outside native leaf')
    codes=Counter((data[bitmap_start+i//2]>>(4*(i%2)))&15 for i in range(normal_count))
    if any(code>11 for code in codes):raise ValueError('Unknown native normal nibble')
    expected=2*sum(n for code,n in codes.items() if code<6)
    if expected!=nw:raise ValueError('Normal nibble word accounting mismatch')
    tolerance=struct.unpack_from('<f',data,tolerance_start)[0]
    if not math.isfinite(tolerance) or tolerance<0:raise ValueError('Invalid native tessellation tolerance candidate')
    position=tolerance_start+4
    tag=data[position:position+4].hex()
    if tag not in ('0002020a','0003020a','0004020a'):raise ValueError('Unknown normal-to-primitive transition')
    return position,{'start':start,'normal_count':normal_count,'int16_words':nw,
                     'encoding':'omitted' if normal_count==0 else 'int16_words_and_nibbles',
                     'word_start':word_start,'bitmap_start':bitmap_start,'bitmap_bytes':bitmap_bytes,
                     'codes':dict(codes),'tolerance_candidate':tolerance,'transition':tag,
                     'transition_offset':position,'scope':'framing and code accounting; normal binding deferred'}
