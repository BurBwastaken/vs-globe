import re,glob,os
# Names in quotes the mod and its test use to reach into the game: which are gone in the new version?
idx={o:{} for o in('out27','out23')}
for o in idx:
    for f in glob.glob(o+'/**/*.cs',recursive=True):
        idx[o].setdefault(os.path.basename(f)[:-3],[]).append(f)
txt={}
def has(o,n):
    if o not in txt: txt[o]=set(re.findall(r'\w+',''.join(open(f,errors='ignore').read() for fs in idx[o].values() for f in fs)))
    return n in txt[o]
def inc(o,t,n):
    # class + base classes
    seen=set(); st=[t]
    while st:
        t=st.pop()
        if t in seen: continue
        seen.add(t)
        for f in idx[o].get(t,[]):
            s=open(f,errors='ignore').read()
            if re.search(r'\b'+re.escape(n)+r'\b',s): return True
            m=re.search(r'class '+t+r'\b[^{\n]*?:\s*([\w, .<>]+)',s)
            if m: st+=[x.strip().split('<')[0] for x in m[1].split(',')]
    return False
for f in sorted(glob.glob('mod/vsglobe/src/*.cs')+glob.glob('mod/test/src/*.cs')):
    s=open(f).read()
    for m in re.finditer(r'"([A-Za-z_]\w+)"',s):
        n=m[1]; ln=s.count('\n',0,m.start())+1
        if has('out27',n) and not has('out23',n): print('GONE',f[4:],ln,n)
    for m in re.finditer(r'(?:typeof\(|FieldRefAccess<)([\w.]+)[^"\n;]{0,60}?"(\w+)"',s):
        t=m[1].split('.')[-1]; n=m[2]
        if inc('out27',t,n) and not inc('out23',t,n): print('NOT IN CLASS',f[4:],s.count('\n',0,m.start())+1,t,n)
