import moderngl, numpy as np, re, sys
from PIL import Image, ImageDraw
W,H=640,360; near,zf=0.1,3000.; fov=np.radians(70)
ctx=moderngl.create_context(standalone=True)
vs=open('/home/user/vs/srv27/assets/game/shaders/cloudvolumetric.vsh').read().lstrip()
cs=open('/tmp/valk.cs').read(); conf={a:float(b) for a,b in re.findall(r'public float (swg_\w+) = ([-\d.]+)f',cs)}
f=1/np.tan(fov/2); P=np.array([[f*H/W,0,0,0],[0,f,0,0],[0,0,-(zf+near)/(zf-near),-2*zf*near/(zf-near)],[0,0,-1,0]])
before=(P[2,3]-P[2,2]*2000)/2000
def scene(name,far,vd,squares,eye,pitch,curve,globe):
    c,s=np.cos(pitch),np.sin(pitch); V=np.array([[1,0,0,0],[0,c,s,0],[0,-s,c,0],[0,0,0,1.]])
    inv=np.linalg.inv(P@V)
    y,x=np.mgrid[0:H,0:W]; nx=(x+.5)/W*2-1; ny=(y+.5)/H*2-1
    d=np.stack([nx/(f*H/W),ny/f,-np.ones_like(nx)],-1); w0=1.0; n=np.linalg.norm(d,axis=-1); dv=d@V[:3,:3]; dv/=n[...,None]
    hd=np.hypot(dv[...,0],dv[...,2]); k=curve*hd**2   # -eye - k t^2 = dy t
    disc=dv[...,1]**2-4*k*eye; t=np.where(disc>=0,(-dv[...,1]-np.sqrt(np.maximum(disc,0)))/(2*k+1e-20),np.inf); t=np.where((t>0)&(t*hd<far),t,np.inf)
    w=t/n; z=np.where(np.isfinite(w),P[2,2]*-1+P[2,3]/np.maximum(w,1e-3),1.0)
    if far>vd: z=np.where(np.isfinite(w)&(w>2000),before+(.99999-before)*(1-2000/np.maximum(w,1)),z)
    else: z=np.where(w>zf,1,z)
    dep=((z+1)/2).astype('f4')
    N=squares; rng=np.random.default_rng(5); big=rng.random((40,40))
    img=np.array(Image.fromarray((big*255).astype('u1')).resize((400,400),Image.BICUBIC))/255.; o=200-N//2; m=img[o:o+N,o:o+N]
    g=(np.arange(N)+.5)/N*2-1; fade=np.clip((.95-np.hypot(*np.meshgrid(g,g)))/.05,0,1); th=np.clip((m-.5)*2.5,0,1)
    mp=np.stack([np.minimum(1,10*th)*fade*1.0,0*m,(-12.5-250*th**2*.05)/50,(12.5+250*th**2)/50],-1).astype('f4')
    col=np.ones((N,N,4),'f4')*np.array([.8,.8,.8,1],'f4')
    try: prog=ctx.program(vertex_shader=vs,fragment_shader=re.sub(r'(#extension[^\n]*)',r'\1\n#define USEOIT 1',open('/tmp/cc/%s.frag'%name).read().lstrip('\ufeff\n\r '),count=1))
    except Exception as e: print(name,str(e)[:600]); return None
    def u(n_,v):
        if n_ in prog: prog[n_].value=v
    if 'iMvpMatrix' in prog: prog['iMvpMatrix'].write(inv.T.astype('f4').tobytes())
    T=lambda a,ch,i,flt:(lambda t:(setattr(t,'filter',(flt,flt)),setattr(t,'repeat_x',False),setattr(t,'repeat_y',False),t.use(i),t)[-1])(ctx.texture((a.shape[1],a.shape[0]),ch,a.tobytes(),dtype='f4'))
    lin=moderngl.LINEAR if 'valk' in name else moderngl.NEAREST
    keep=[T(dep.copy(),1,0,moderngl.NEAREST),T(np.ones((H//4+1,W//4+1),'f4'),1,1,moderngl.NEAREST),T(mp,4,2,lin),T(col,4,3,lin)]
    for q,i in (('depthTex',0),('liquidDepth',1),('cloudMap',2),('cloudCol',3)): u(q,i)
    u('cloudMapWidth',float(N));u('cloudOffset',(0.,256.-110-eye,0.));u('frame',3);u('time',10.);u('FrameWidth',W);u('PerceptionEffectIntensity',0.)
    u('globeCurve',curve if globe else 0.);u('globeSqueezeDepth',before if globe else 0.)
    for a,b in conf.items(): u(a,b)
    tex=[ctx.texture((W,H),4,dtype='f4') for _ in range(6)]; fb=ctx.framebuffer(tex); fb.use(); fb.clear(0,0,0,0)
    # reveal cleared to 1
    vao=ctx.simple_vertex_array(prog,ctx.buffer(np.array([-1,-1,1,-1,-1,1,1,1],'f4').tobytes()),'p'); tex[1].write(np.ones((H,W,4),'f4').tobytes())
    q=ctx.query(time=True)
    with q: vao.render(moderngl.TRIANGLE_STRIP)
    rd=lambda i:np.frombuffer(tex[i].read(),'f4').reshape(H,W,4)
    a=1-rd(1)[...,:1]; acc=rd(3)+rd(4)+rd(5); colr=np.clip(acc[...,:3]/np.maximum(acc[...,3:],1e-4),0,1)
    bg=np.where(np.isfinite(w)[...,None],[.25,.45,.2],[.45,.65,.9]); fog=np.clip(np.where(np.isfinite(t),t,0)/6000,0,1)[...,None]; bg=bg*(1-fog)+np.array([.6,.7,.8])*fog
    out=(bg*(1-a)+colr*a)[::-1]; bad=int(np.isnan(out).sum())
    print(name,'ms',round(q.elapsed/1e6),'cloud',round(float(a.mean()),3),'nan',bad)
    return Image.fromarray((np.clip(np.nan_to_num(out),0,1)*255).astype('u1'))
for tag,eye,pitch in (('ground',40.,np.radians(6)),('high',900.,np.radians(-12))):
    cur=(0.5/16000 if eye<100 else 1.5e-4*1.2)
    sh=Image.new('RGB',(W*2,H*2))
    for r,b in enumerate(('game','valk')):
        for cx,(ver,far,N) in enumerate((('old',4096,200),('new',4096,200))):
            im=scene(b+'.'+ver,far,1536,N,eye,pitch,cur,ver=='new')
            if im: ImageDraw.Draw(im).text((5,5),b+' '+ver,fill='red'); sh.paste(im,(cx*W,r*H))
    sh.save('/tmp/cc/%s.png'%tag)
