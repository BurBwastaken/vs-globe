import re,sys,subprocess
import os
S='/home/user/vs/'+os.environ.get('GAME','srv27')+'/assets/game/'
def exp(s,seen):
    def r(m):
        n=m.group(1)
        if n in seen: return ''
        seen.add(n); return exp(open(S+'shaderincludes/'+n).read(),seen)
    return re.sub(r'^\s*#include\s+(\S+)',r,s,flags=re.M)
D='#define FXAA 0\n#define SSAOLEVEL 0\n#define NORMALVIEW 0\n#define BLOOM 0\n#define GODRAYS 0\n#define FOAMEFFECT 1\n#define SHINYEFFECT 0\n#define SHADOWQUALITY %s\n#define DYNLIGHTS 0\n#define WAVINGSTUFF 1\n#define MAXANIMATEDELEMENTS 230\n#define NEARSHADOWS 0\n#define USESSBO 0\n'
for sh in ('0','2'):
  for e,st in (('vsh','vert'),('fsh','frag')):
    s=exp(open('/home/user/vs/mod/vsglobe/assets/vsglobe/shaders/farland.'+e).read(),set())
    s=re.sub(r'(#version[^\n]*\n)',lambda m:m.group(1)+D%sh,s,count=1)
    open(f'/tmp/far.{st}','w').write(s)
    r=subprocess.run(['/usr/bin/glslangValidator',f'/tmp/far.{st}'],capture_output=True,text=True); print(sh,st,r.returncode,'\n'.join(l for l in r.stdout.splitlines() if 'ERROR' in l)[:900])
