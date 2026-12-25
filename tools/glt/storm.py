import sys
OLD=sys.argv[1]=='old'
BG=FC=(1,1,1); D=0
src=open('/home/user/vs/farpic.py').read(); a,b=src.split("f=open('/tmp/far.bin','rb'); M=[]"); a=a.replace(".read(),set())",".read().replace('280.0','0.0' if OLD else '280.0'),set())"); exec(a)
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
    fbo.use(); ctx.clear(*BG,1); ctx.enable(moderngl.DEPTH_TEST|moderngl.CULL_FACE)
    t=1/math.tan(math.radians(35)); n,fa=0.1,3000
    P=[t*H/W,0,0,0, 0,t,0,0, 0,0,(fa+n)/(n-fa),-1, 0,0,2*fa*n/(n-fa),0]
    cy,sy,cp,sp=math.cos(yaw),math.sin(yaw),math.cos(pitch),math.sin(pitch)
    V=np.eye(4); V[:3,:3]=np.array([[1,0,0],[0,cp,-sp],[0,sp,cp]])@np.array([[cy,0,sy],[0,1,0],[-sy,0,cy]])
    U('projectionMatrix',tuple(P)); U('modelViewMatrix',tuple(V.T.flatten()))
    for M,near,far,vd in parts:
        for k,v in dict(rgbaFogIn=(*FC,1),rgbaAmbientIn=(1,1,1),fogDensityIn=D,fogMinIn=0.0,lightPosition=(.4,.8,.45),viewDistance=vd,nearEdge=float(near),farEdge=1e5,recentWarmth=.3,seaLevel=110.0,sunPosition=(.4,.8,.45),dayLight=1.0,horizonFog=.5,terrainTexLinear=5,sky=6,glow=6,shadowIntensity=0.0,zNear=.1,zFar=3000.0,sunlight=1.0,airFrom=219.0,hazeReach=9000.0,dotSize=2/t/H,leftEnd=(0,0,1,0),rightEnd=(0,0,1,0),waterSolid=.67,liquidDepth=5,frameSize=(1300.0,712.0),turn=(1.,0.),temperatures=(.6,)*4,rains=(.6,)*4,globeCurve=1e-5,atlasHeight=1024.0,horizontalResolution=1300.0).items(): U(k,v)
        for l,x,z,b,va,_ in M:
            if max(0,abs(x)-b/2)**2+max(0,abs(z)-b/2)**2>far*far: continue
            U('middle',(x,-h,z)); U('size',b); va.render()
    ctx.finish(); return Image.frombytes('RGBA',(W,H),fbo.read(components=4,attachment=0)).transpose(Image.FLIP_TOP_BOTTOM).convert('RGB')

R=load("real"); M=load("newwhole"); tiles=[]
for D,w in ((.001,0),(.003,.1),(.005,.3),(.01,1),(.03,1)):
    sand=np.array([.76,.62,.42]); clear=np.array([.62,.75,.9]); FC=tuple(clear*(1-w)+sand*w)
    k=min(1,max(0,120*D-.12)+.15*min(1,5*max(0,120*D-.12))+.05); BG=tuple(np.array([160,192,230])/255*(1-k)+np.array(FC)*k)
    im=shot(260,1.05,.05,[(R,0,240,1.),(M,219,9000,288.)]); a=np.asarray(im).astype(float)
    dif=np.abs(a-np.array(BG)*255).mean(2); print(sys.argv[1],D,'over the horizon strip, difference from the sky:',round(float(dif[80:200].mean()),1),'max',round(float(np.percentile(dif[80:200],99)),1)); tiles.append(im.resize((650,356)))
o=Image.new('RGB',(650,356*5)); [o.paste(t,(0,356*i)) for i,t in enumerate(tiles)]; o.save(f'/tmp/pic/storm_{sys.argv[1]}.png')
