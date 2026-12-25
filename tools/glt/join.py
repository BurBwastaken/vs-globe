import sys
src=open('/home/user/vs/farpic.py').read(); a,b=src.split("f=open('/tmp/far.bin','rb'); M=[]"); exec(a)
def load(name):
    f=open(f'/tmp/join_{name}.bin','rb'); M=[]
    while struct.unpack('i',f.read(4))[0]==1:
        l,x,z,b,n,i=struct.unpack('=ifffii',f.read(24)); xyz=f.read(12*n); c=f.read(4*n); fl=f.read(4*n); ix=f.read(4*i)
        if i: M.append((l,x,z,b,ctx.vertex_array(p,[(ctx.buffer(xyz),'3f','position'),(ctx.buffer(c),'4f1','colorIn'),(ctx.buffer(fl),'1i','flagsIn')],ctx.buffer(ix)),0))
    return M
W,H=1300,712
white=ctx.texture((1,1),4,bytes([255]*4)); white.use(5); sky=ctx.texture((1,1),4,bytes([160,192,230,255])); sky.use(6)
fbo=ctx.framebuffer([ctx.renderbuffer((W,H),4),ctx.renderbuffer((W,H),4)],ctx.depth_renderbuffer((W,H)))
def shot(h,yaw,pitch,parts):
    fbo.use(); ctx.clear(0.62,0.75,0.9,1); ctx.enable(moderngl.DEPTH_TEST|moderngl.CULL_FACE)
    t=1/math.tan(math.radians(35)); n,fa=0.1,3000
    P=[t*H/W,0,0,0, 0,t,0,0, 0,0,(fa+n)/(n-fa),-1, 0,0,2*fa*n/(n-fa),0]
    cy,sy,cp,sp=math.cos(yaw),math.sin(yaw),math.cos(pitch),math.sin(pitch)
    V=np.eye(4); V[:3,:3]=np.array([[1,0,0],[0,cp,-sp],[0,sp,cp]])@np.array([[cy,0,sy],[0,1,0],[-sy,0,cy]])
    U('projectionMatrix',tuple(P)); U('modelViewMatrix',tuple(V.T.flatten()))
    for M,near,far,vd in parts:
        for k,v in dict(rgbaFogIn=(.62,.75,.9,1),rgbaAmbientIn=(1,1,1),fogDensityIn=.0004,fogMinIn=0.0,lightPosition=(.4,.8,.45),viewDistance=vd,nearEdge=float(near),farEdge=1e5,recentWarmth=.3,seaLevel=110.0,sunPosition=(.4,.8,.45),dayLight=1.0,horizonFog=0.0,terrainTexLinear=5,sky=6,glow=6,shadowIntensity=0.0,zNear=.1,zFar=3000.0,sunlight=1.0,airFrom=219.0,hazeReach=9000.0,dotSize=2/t/H,leftEnd=(0,0,1,0),rightEnd=(0,0,1,0),waterSolid=.67,liquidDepth=5,frameSize=(1300.0,712.0),turn=(1.,0.),temperatures=(.6,)*4,rains=(.6,)*4,globeCurve=1e-5,atlasHeight=1024.0,horizontalResolution=1300.0).items(): U(k,v)
        for l,x,z,b,va,_ in M:
            if max(0,abs(x)-b/2)**2+max(0,abs(z)-b/2)**2>far*far: continue
            U('middle',(x,-h,z)); U('size',b); va.render()
    ctx.finish(); return Image.frombytes('RGBA',(W,H),fbo.read(components=4,attachment=0)).transpose(Image.FLIP_TOP_BOTTOM).convert('RGB')
R=load('real'); S={n:load(n) for n in ('old2','new2','old0','new0','fine')}
views=[(150,y,.05) for y in (0.,1.05,2.1,3.14,4.2,5.2)]
hs=float(sys.argv[1]) if len(sys.argv)>1 else 170
for vi,(h,y,pi) in enumerate(views):
    ref=np.asarray(shot(hs,y,pi,[(R,0,560,1.)])).astype(float); Image.fromarray(ref.astype(np.uint8)).save(f'/tmp/pic/j{vi}_real.png'); line=''
    from PIL import ImageFilter
    for n,M in S.items():
        im=shot(hs,y,pi,[(R,0,240,1.),(M,219,560,288.)]); im.save(f'/tmp/pic/j{vi}_{n}.png'); d=np.abs(np.asarray(im).astype(float)-ref).mean(2); a=np.asarray(im).astype(float)
        g=lambda q:np.asarray(Image.fromarray(q.astype(np.uint8)).resize((W//8,H//8),Image.BOX)).astype(float)
        mask=np.abs(np.asarray(shot(hs,y,pi,[(R,0,240,1.)])).astype(float)-ref).mean(2)>0
        line+=f' {n}: {d[mask].mean():.1f}/{(np.abs(g(a)-g(ref)).mean(2).sum()*64/max(1,mask.sum())):.1f}'
    print(vi,'difference from real blocks, dots/areas:',line)
