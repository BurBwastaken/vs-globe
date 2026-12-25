import moderngl,struct,sys,re,math,array
import numpy as np
from PIL import Image
exec(open('/home/user/vs/shchk.py').read().split("for sh in")[0])
def src(e):
    s=exp(open('/home/user/vs/mod/vsglobe/assets/vsglobe/shaders/farland.'+e).read(),set())
    if e=='vsh':
        s,n=re.subn(r'(vec4\s+applyGlobalWarping\s*\(\s*vec4\s+worldPos\s*\)\s*\{.*?\n)(\s*)return worldPos;(\s*\})',r'\1\2return bendGlobe(worldPos);\3',s,flags=re.S); print('bent',n)
        s=re.sub(r'(#extension[^\n]*\n)',lambda m:m.group(1)+'uniform float globeCurve;\nvec4 bendGlobe(vec4 pos) {\nfloat away = max(0.0, length(pos.xz) - 8.0);\npos.y -= globeCurve * away * away;\nreturn pos;\n}\n',s,count=1)
    return re.sub(r'(#version[^\n]*\n)',lambda m:m.group(1)+D%'0',s,count=1)
ctx=moderngl.create_standalone_context(); print(ctx.info['GL_RENDERER'],ctx.version_code)
p=ctx.program(vertex_shader=src('vsh'),fragment_shader=src('fsh'))
print([n for n in p])
def U(n,v):
    if n in p:
        try: p[n].value=v
        except Exception as ex: print('uniform',n,ex)
f=open('/tmp/far.bin','rb'); M=[]
while struct.unpack('i',f.read(4))[0]==1:
    l,x,z,b,n,i=struct.unpack('=ifffii',f.read(24))
    xyz=f.read(12*n); c=f.read(4*n); fl=f.read(4*n); ix=f.read(4*i)
    if i: M.append((l,x,z,b,ctx.vertex_array(p,[(ctx.buffer(xyz),'3f','position'),(ctx.buffer(c),'4f1','colorIn'),(ctx.buffer(fl),'1i','flagsIn')],ctx.buffer(ix)),max(struct.unpack(f'{3*n}f',xyz)[1::3])))
W,H=1280,720
white=ctx.texture((1,1),4,bytes([255]*4)); white.use(5); sky=ctx.texture((1,1),4,bytes([160,192,230,255])); sky.use(6)
def shot(name,h,yaw,pitch,near,far,strength,warm,temps,mitre=(0,0,0,0),fog=0.0008):
    fbo=ctx.framebuffer([ctx.renderbuffer((W,H),4),ctx.renderbuffer((W,H),4)],ctx.depth_renderbuffer((W,H))); fbo.use(); ctx.clear(0.62,0.75,0.9,1); ctx.enable(moderngl.DEPTH_TEST|moderngl.CULL_FACE)
    fov=math.radians(70); t=1/math.tan(fov/2); n,fa=0.1,3000
    P=[t*H/W,0,0,0, 0,t,0,0, 0,0,(fa+n)/(n-fa),-1, 0,0,2*fa*n/(n-fa),0]
    cy,sy,cp,sp=math.cos(yaw),math.sin(yaw),math.cos(pitch),math.sin(pitch)
    R=np.array([[1,0,0],[0,cp,-sp],[0,sp,cp]])@np.array([[cy,0,sy],[0,1,0],[-sy,0,cy]]); V=np.eye(4); V[:3,:3]=R
    U('projectionMatrix',tuple(P)); U('modelViewMatrix',tuple(V.T.flatten()))
    for k,v in dict(rgbaFogIn=(.62,.75,.9,1),rgbaAmbientIn=(1,1,1),fogDensityIn=fog,fogMinIn=0.0,lightPosition=(.4,.8,.45),viewDistance=float(near/.72),nearEdge=float(near),farEdge=float(far),recentWarmth=warm,mitre=mitre,seaLevel=110.0,sunPosition=(.4,.8,.45),dayLight=1.0,horizonFog=0.0,liquidDepth=5,frameSize=(1280.0,720.0),terrainTexLinear=5,sky=6,glow=6,shadowIntensity=0.0,zNear=.1,zFar=3000.0,rgbaLightIn=(1,1,1,1)).items(): U(k,v)
    for k in ('globeCurve','vsglobeBend','curve'): U(k,strength)
    for l,x,z,b,va,top in M:
        U('middle',(x,-h,z)); U('turn',(1.0,0.0)); U('size',b)
        g=lambda zz:temps[0]+(temps[1]-temps[0])*(zz+4096)/8192
        U('temperatures',(g(z-b/2),g(z-b/2),g(z+b/2),g(z+b/2))); U('rains',(.6,)*4); va.render()
    ctx.finish(); print(name,'gl error',ctx.error); Image.frombytes('RGBA',(W,H),fbo.read(components=4,attachment=0)).transpose(Image.FLIP_TOP_BOTTOM).convert('RGB').save(f'/tmp/pic/{name}.png')

def strength(h,P,VD,far):
    real=P/6.2832; low=max(min(max(real,2500),16000),VD*5); high=max(min(max(real/8,350),2000),VD*.9); t=min(max((h-5)/135,0),1); t=t*t*(3-2*t); s0=.5/low+(.5/high-.5/low)*t
    if far<=VD*1.2: return s0
    ho=far*.6; return min(s0,max(.5/max(real,16000),2*max(h,5)/(2*ho*ho)))
for i,(H0,far) in enumerate([(60,4096),(200,4096),(200,0)]):
    st=strength(H0,8192,1536,far); print(H0,far,st,'drop at 1536',st*1528**2,'at 3500',st*3492**2); shot(f'far{i+1}',110+H0,.7,.12,0,4096 if far else 1300,st,0,(.45,.55))
