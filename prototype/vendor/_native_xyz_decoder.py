"""Candidate prefix-reuse XYZ decoder and independent geometry diagnostics."""
import collections, json, math, struct
from pathlib import Path
from _native_primitive_decoder import count, packet


def xyz(d, s):
    nv,p=count(d,s+5)
    secondary,p=count(d,p)
    reserved=d[p:p+4];p+=4
    bitmap=d[p:p+(nv+3)//4];p+=len(bitmap)
    nf,p=count(d,p)
    values=struct.unpack_from('<'+str(nf)+'f',d,p)
    codes=[(bitmap[i//4]>>(2*(i%4)))&3 for i in range(nv)]
    weights=(3,0,1,2)
    if sum(weights[c] for c in codes)!=nf:
        raise ValueError('coordinate count mismatch')
    vertices=[];previous=[0.,0.,0.];cursor=0
    for c in codes:
        n=weights[c]
        if n:
            previous[3-n:]=values[cursor:cursor+n];cursor+=n
        vertices.append(tuple(previous))
    return vertices,dict(nv=nv,secondary_count=secondary,nfloat=nf,coordinates_end=p+4*nf,
                         reserved=reserved.hex(),codes=dict(collections.Counter(codes)))


def triangles(rec):
    v=rec['index_values'];cur=3*rec['counts'][0]
    for p in range(0,cur,3):yield tuple(v[p:p+3])
    for group,n in enumerate(rec['lengths']):
        seq=v[cur:cur+n];cur+=n
        for j in range(2,n):
            if group<rec['counts'][1]:
                yield (seq[j-2],seq[j-1],seq[j]) if j%2==0 else (seq[j-1],seq[j-2],seq[j])
            else:yield (seq[0],seq[j-1],seq[j])


def main():
    root=Path(__file__).resolve().parent
    d=(root/'FFM170-X-0417-6-CLOSE-A3-2024.11.14.cgr').read_bytes()
    rows=json.loads((root/'_native_primitive_decode.json').read_text())['rows']
    results=[]
    for row in rows:
        vertices,info=xyz(d,row['start'])
        zero=0;area_sum=0.;nt=0;edges=collections.Counter();directions=collections.Counter()
        for old in row['packets']:
            _,rec=packet(d,old['offset'],len(vertices),True)
            for tri in triangles(rec):
                a,b,c=(vertices[i] for i in tri)
                for u0,v0 in ((a,b),(b,c),(c,a)):
                    edge=tuple(sorted((u0,v0)));edges[edge]+=1
                    directions[edge]+=1 if u0<=v0 else -1
                u=[b[i]-a[i] for i in range(3)];v=[c[i]-a[i] for i in range(3)]
                cross=(u[1]*v[2]-u[2]*v[1],u[2]*v[0]-u[0]*v[2],u[0]*v[1]-u[1]*v[0])
                area=math.sqrt(sum(x*x for x in cross))/2
                zero+=area<1e-10;area_sum+=area;nt+=1
        info.update(record=row['record'],unique_positions=len(set(vertices)),triangles=nt,
                    zero_area=zero,area_sum=area_sum,
                    edge_incidence=dict(collections.Counter(edges.values())),
                    orientation_conflicts=sum(n==2 and directions[e]!=0 for e,n in edges.items()),
                    bbox_min=[min(v[i] for v in vertices) for i in range(3)],
                    bbox_max=[max(v[i] for v in vertices) for i in range(3)])
        results.append(info)
    result=dict(records=len(results),vertices=sum(r['nv'] for r in results),
                explicit_floats=sum(r['nfloat'] for r in results),
                local_unique_positions=sum(r['unique_positions'] for r in results),
                triangles=sum(r['triangles'] for r in results),zero_area=sum(r['zero_area'] for r in results),
                closed_manifold_records=sum(set(r['edge_incidence'])=={2} for r in results),
                orientation_conflicts=sum(r['orientation_conflicts'] for r in results),rows=results)
    (root/'_native_xyz_diagnostics.json').write_text(json.dumps(result,indent=2),encoding='utf-8')
    print(json.dumps({k:v for k,v in result.items() if k!='rows'}))
    for r in results[:4]:print(json.dumps(r))


if __name__=='__main__':main()
