import sys,re,subprocess,os,glob
d=sys.argv[1]; bad=0
P='#define FXAA 1\n#define SSAOLEVEL %d\n#define NORMALVIEW 0\n#define BLOOM 1\n#define GODRAYS 2\n#define FOAMEFFECT 1\n#define SHINYEFFECT 1\n#define SHADOWQUALITY %d\n#define DYNLIGHTS 8\n#define USEOIT 1\n#define USESSBO 0\n#define WAVINGSTUFF 1\n#define MINBRIGHT 0\n#define MAXANIMATEDELEMENTS 230\n'
for ss,sq in ((2,2),(0,0)):
 for f in sorted(glob.glob(d+'/*sh')):
  s=re.sub(r'(#version[^\n]*\n)',lambda m:m.group(1)+P%(ss,sq),open(f).read(),count=1)
  t='/tmp/shmix'+str(os.getpid())+'.'+('vert' if f.endswith('.vsh') else 'frag'); open(t,'w').write(s)
  r=subprocess.run(['/usr/bin/glslangValidator',t],capture_output=True,text=True)
  if r.returncode:
   bad+=1; L=s.split('\n'); e=[l for l in r.stdout.splitlines() if 'ERROR' in l][:2]
   for l in e:
    m=re.search(r':(\d+):',l); print(os.path.basename(f),ss,sq,l[:150],'|',L[int(m.group(1))-1].strip()[:110] if m else '')
print(d,'files with errors:',bad)
