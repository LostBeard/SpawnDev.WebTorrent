# Checks the torrents of gen_qbittorrent_test.cs against BEP 3 and BEP 52 without SpawnDev.WebTorrent (only hashlib), and prints their info hashes.
# Run in this folder: python check_bep52.py output      Exit 0: every hash is right.
import hashlib,sys
D=sys.argv[1]; sha=lambda b:hashlib.sha256(b).digest(); BLOCK=16384
def dec(b,i=0):
    c=b[i:i+1]
    if c==b'i': e=b.index(b'e',i); return int(b[i+1:e]),e+1
    if c==b'l':
        r=[];i+=1
        while b[i:i+1]!=b'e': v,i=dec(b,i); r.append(v)
        return r,i+1
    if c==b'd':
        r={};i+=1
        while b[i:i+1]!=b'e':
            k,i=dec(b,i); s=i; v,i=dec(b,i); r[k]=v
            if k==b'info': r['raw']=b[s:i]
        return r,i+1
    e=b.index(b':',i); n=int(b[i:e]); return b[e+1:e+1+n],e+1+n
def root(l):
    while len(l)>1: l=[sha(l[j]+l[j+1]) for j in range(0,len(l),2)]
    return l[0]
def v2(data,pl):
    leaves=[sha(data[i:i+BLOCK]) for i in range(0,len(data),BLOCK)]; per=pl//BLOCK; zero=bytes(32)
    n=1
    while n<len(leaves): n*=2
    layer=[root((leaves[i:i+per]+[zero]*per)[:per]) for i in range(0,len(leaves),per)]
    return root(leaves+[zero]*(n-len(leaves))),b''.join(layer)
pay=open(D+'/payload.bin','rb').read(); ok=True
def chk(n,c):
    global ok; ok&=bool(c); print(('ok    ' if c else 'WRONG ')+n)
print('payload',len(pay),hashlib.sha256(pay).hexdigest()[:16])
for t in ['v1','v2','hybrid']:
    m,_=dec(open(f'{D}/spawndev_{t}.torrent','rb').read()); inf=m[b'info']; pl=inf[b'piece length']; print(f'== {t}: piece length {pl}')
    if t!='v2':
        chk('v1 pieces (sha1 of each piece)',inf[b'pieces']==b''.join(hashlib.sha1(pay[i:i+pl]).digest() for i in range(0,len(pay),pl)))
        chk('v1 length',inf.get(b'length')==len(pay)); print('      v1 info hash',hashlib.sha1(m['raw']).hexdigest())
    if t!='v1':
        r,lay=v2(pay,pl); f=inf[b'file tree'][b'payload.bin'][b'']
        chk('meta version 2',inf[b'meta version']==2); chk('v2 length',f[b'length']==len(pay)); chk('v2 pieces root',f[b'pieces root']==r); chk('v2 piece layer',m[b'piece layers']=={r:lay}); print('      v2 info hash',hashlib.sha256(m['raw']).hexdigest())
print('ALL OK' if ok else 'NOT OK'); sys.exit(0 if ok else 1)
