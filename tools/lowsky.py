import re,subprocess
exec(open('/home/user/vs/shchk.py').read().split("for sh in")[0])
LV='vec3 V2 = normalize(vec3(skyPosition.x, skyPosition.y + sealevelOffsetFactor * playerToSealevelOffset, skyPosition.z));'
for ver in('srv27','srv28','srv23'):
  S='/home/user/vs/'+ver+'/assets/game/'
  for n in('sky','celestialobject','chunkopaque','clouds','cloudmap'):
    for lower in (0,1):
      s=exp(open(S+'shaders/'+n+'.fsh').read(),set()); c=s.count(LV)
      if lower:
        s=s.replace(LV,LV+' if (globeDip > 0.0) V2 = normalize(normalize(skyPosition) + vec3(0.0, globeDip, 0.0));')
        e=[m.end() for m in re.finditer(r'^[ \t]*#(version|extension)[^\n]*',s,re.M)][-1]; s=s[:e]+'\nuniform float globeDip;\n'+s[e:]
      s=re.sub(r'(#version[^\n]*\n)',lambda m:m.group(1)+D%'2',s,count=1); open('/tmp/ls.frag','w').write(s)
      r=subprocess.run(['/usr/bin/glslangValidator','/tmp/ls.frag'],capture_output=True,text=True); print(ver,n,lower,'places',c,'ok' if r.returncode==0 else [l for l in r.stdout.splitlines() if 'ERROR' in l][:3])
