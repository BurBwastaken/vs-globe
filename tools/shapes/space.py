"""Draws the view from space with the real shaders: python3 space.py"""
import moderngl, numpy as np, math, re
from PIL import Image
S='/home/user/vs/mod/vsglobe/assets/vsglobe/shaders/space.'; ctx=moderngl.create_standalone_context(backend='egl')
fs=open(S+'fsh').read().replace('#version 330 core\n','#version 330 core\n#define SSAOLEVEL 0\n',1)
p=ctx.program(vertex_shader=open(S+'vsh').read(),fragment_shader=fs); W,H=900,560; P=8192.
q=ctx.simple_vertex_array(p,ctx.buffer(np.array([-1,-1,0,1,-1,0,1,1,0,-1,-1,0,1,1,0,-1,1,0],'f4')),'position')
t=ctx.texture((1024,512),4,open('/tmp/planet.rgba','rb').read()); t.filter=(moderngl.LINEAR,moderngl.LINEAR); t.use(0)
fb=ctx.framebuffer([ctx.texture((W,H),4),ctx.texture((W,H),4)])
def strength(h,per,view,far):
    real=per/2/math.pi; low=max(min(max(real,2500),16000),view*5); high=max(min(max(real/8,350),2000),view*.9); a=min(1,max(0,(h-5)/135)); a=a*a*(3-2*a); s=.5/low+(.5/high-.5/low)*a
    if far<=view*1.2: return s
    hz=far*.6; return min(s,max(.5/max(real,16000),h/(hz*hz)))
def shot(h,pitch=-90,per=P,sun=(.5,.6,.3),cover=.5,lat=.35,lon=.5,view=1536,fade=None,fov=70):
    s=strength(h,per,view,min(4096,per/2)); k=math.sqrt(1+4*s*h)-1; near=min(2,h/k/(per/2/math.pi)); u=min(1,max(0,(h-900)/1700)); u=u*u*(3-2*u); zoom=math.exp(math.log(near)*(1-u))
    f=1/math.tan(math.radians(fov)/2); n_,f_=.1,3000; M=np.array([[f*H/W,0,0,0],[0,f,0,0],[0,0,-(f_+n_)/(f_-n_),-2*f_*n_/(f_-n_)],[0,0,-1,0]],'f4')
    a=math.radians(-pitch); V=np.array([[1,0,0,0],[0,math.cos(a),-math.sin(a),0],[0,math.sin(a),math.cos(a),0],[0,0,0,1]],'f4')
    p['projectionMatrix'].write(M.T.tobytes()); p['viewMatrix'].write(V.T.tobytes()); lo=lon*2*math.pi; la=lat*math.pi/2; si,co,su,cu=math.sin(lo),math.cos(lo),math.sin(la),math.cos(la)
    b=min(1,max(0,(h-900)/600)); vals=dict(depthAt=h*.5,above=k,zoom=zoom,fade=b*b*(3-2*b) if fade is None else fade,sunPosition=sun,place=(cu*si,su,cu*co),east=(co,0,-si),north=(-su*si,cu,-su*co),mapNorth=(0,-1),mapEast=(1,0),cloudCover=cover,cloudTime=2.)
    for n,v in vals.items(): p[n].value=v
    fb.use(); d=1-min(1,max(0,(h-700)/1500)); fb.clear(.45*d,.62*d,.85*d,1); ctx.enable(moderngl.BLEND); q.render(); print(h,'above %.2f zoom %.2f'%(k,zoom))
    return np.frombuffer(fb.color_attachments[0].read(),'u1').reshape(H,W,4)[::-1,:,:3]
if __name__=='__main__':
    A=[shot(1200,-55),shot(1700,-60),shot(2600,-70)]; B=[shot(4000,-90),shot(4000,-75,sun=(-.9,.05,.2)),shot(6000,-90,sun=(.3,-.4,-.9),cover=.2)]
    Image.fromarray(np.vstack([np.hstack(A),np.hstack(B)])).save('/tmp/pic/space.png')
