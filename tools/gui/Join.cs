using System; using System.Collections.Generic; using System.IO; using System.Linq; using VSGlobe;
/// gui join: hills with grass, soil, gravel and rock, drawn by far land in /tmp/join_<name>.bin, next to what the real blocks look like
static class Join{
 public static void Go(){
  // 0 air 1 grass 2 soil 3 gravel 4 rock 5 leaves 6 log 7 water 8 sand
  var kinds=new[]{FarKind.None,FarKind.Ground,FarKind.Ground,FarKind.Ground,FarKind.Ground,FarKind.Thing,FarKind.Thing,FarKind.Water,FarKind.Ground};
  FarLook L(int r,int g,int b,FarKind k,int sr=-1,int sg=0,int sb=0)=>new FarLook{R=(byte)r,G=(byte)g,B=(byte)b,SideR=(byte)(sr<0?r:sr),SideG=(byte)(sr<0?g:sg),SideB=(byte)(sr<0?b:sb),Kind=k,Colors=k==FarKind.Water?0:1<<12,Leaves=k==FarKind.Thing&&g>r};
  var looks=new[]{default,L(105,150,50,FarKind.Ground,95,105,55),L(125,95,65,FarKind.Ground),L(170,150,125,FarKind.Ground),L(120,120,125,FarKind.Ground),L(50,95,40,FarKind.Thing),L(95,70,45,FarKind.Thing),L(50,95,130,FarKind.Water),L(205,190,140,FarKind.Ground)};
  double Nz(double x,double z){ double q=0,a=1,f=1/420.0; for(int i=0;i<6;i++){ q+=a*(1-Math.Abs(Math.Sin(x*f+i*1.7+1.3*Math.Sin(z*f*.7+i))+Math.Sin(z*f*1.1+i*2.3))/2); a*=.45; f*=2.1; } return q; }
  int H(int x,int z)=>(int)(108+Math.Max(-6,(Nz(x,z)-.95)*150)); const int sea=110; uint R(int x,int z){ uint h=(uint)(x*374761393+z*668265263); h=(h^h>>13)*1274126177; return h^h>>16; }
  const int S=2048; int[] hs=new int[S*2*S*2]; System.Threading.Tasks.Parallel.For(0,S*2,z=>{ for(int x=0;x<S*2;x++) hs[z*S*2+x]=H(x-S,z-S); }); int G(int x,int z)=>hs[Math.Clamp(z+S,0,S*2-1)*S*2+Math.Clamp(x+S,0,S*2-1)];
  int Block(int x,int y,int z){ int h=G(x,z); if(y<=h){ int d=h-y; bool rock=h>205+(int)(R(x>>4,z>>4)%12); return rock?4:h<sea+1?8:d==0?1:d==1?2:d<4?3:4; } if(y<sea) return 7; for(int i=0;i<4;i++){ int tx=((x+4*(i%2*2-1))>>3)*8+4,tz=((z+4*(i/2*2-1))>>3)*8+4; if(R(tx,tz)%9>0) continue; int th=G(tx,tz); if(th<=sea+1||th>195) continue; if(y<=th+7&&x==tx&&z==tz) return 6; int k=y-th; if(k>3&&k<14&&Math.Abs(x-tx)+Math.Abs(z-tz)<=(14-k)/2) return 5; } return 0; }
  int Top(int x,int z){ for(int y=G(x,z)+16;y>0;y--) if(Block(x,y,z)!=0) return y; return 0; }
  const int cc=S*2/32; FarPiece[] All(int l){ var p=new FarPiece[cc*cc]; System.Threading.Tasks.Parallel.For(0,cc*cc,i=>{ int ox=i%cc*32-S,oz=i/cc*32-S; p[i]=FarCapture.Read((x,y,z)=>Block(ox+x,y,oz+z),(x,z)=>Top(ox+x,oz+z),384,kinds); }); return p; }
  var p0=All(0); bool old=Environment.GetEnvironmentVariable("OLD")!=null; 
#if OLD
  old=true; FarPiece C(FarPiece q)=>q.Coarser();
#else
  FarPiece C(FarPiece q)=>q.Coarser(kinds);
#endif
 var lv=new[]{p0,p0.Select(C).ToArray(),null}; lv[2]=lv[1].Select(C).ToArray();
  FarPiece[] Sec(FarPiece[] all,int l,int X,int Z){ int n=FarSection.Chunks(l); var r=new FarPiece[n*n]; for(int i=0;i<n*n;i++){ int cx=X*n+i%n,cz=Z*n+i/n; if(cx>=0&&cz>=0&&cx<cc&&cz<cc) r[i]=all[cz*cc+cx]; } return r; }
  // Real blocks: twice as far apart, so that cells of "two" blocks are one
  var real=new FarPiece[cc*2*cc*2]; System.Threading.Tasks.Parallel.For(0,real.Length,i=>{ int ox=i%(cc*2)*16-S,oz=i/(cc*2)*16-S; real[i]=FarCapture.Read((x,y,z)=>Block(ox+x/2,y,oz+z/2),(x,z)=>Top(ox+x/2,oz+z/2),384,kinds); });
  void Write(string name,Action<Action<int,int,int,bool>,BinaryWriter> what){ using var f=new BinaryWriter(File.Create($"/tmp/join_{name}.bin")); long quads=0; double ms=0; int n=0;
   void Out(int l,int X,int Z,bool fine){ var w=System.Diagnostics.Stopwatch.StartNew(); var m=l<0?null:FarMesher.Make(l,Sec(lv[l],l,X,Z),new[]{Sec(lv[l],l,X,Z-1),Sec(lv[l],l,X+1,Z),Sec(lv[l],l,X,Z+1),Sec(lv[l],l,X-1,Z)},looks
#if !OLD
  ,fine
#endif
  ); float b=FarSection.Blocks(Math.Max(l,0)),scale=1;
     if(l<0){ FarPiece[] Q(int A,int B){ var r=new FarPiece[16]; for(int i=0;i<16;i++){ int cx=A*4+i%4,cz=B*4+i/4; if(cx>=0&&cz>=0&&cx<cc*2&&cz<cc*2) r[i]=real[cz*cc*2+cx]; } return r; } m=FarMesher.Make(0,Q(X,Z),new[]{Q(X,Z-1),Q(X+1,Z),Q(X,Z+1),Q(X-1,Z)},looks.Select(q=>q).ToArray()); b=64; scale=.5f; }
     ms+=w.Elapsed.TotalMilliseconds; n++; quads+=m.Quads; f.Write(1); f.Write(l<0?0:l); f.Write((X+.5f)*b-S); f.Write((Z+.5f)*b-S); f.Write(b); f.Write(m.Flags.Length); f.Write(m.Indices.Length); for(int i=0;i<m.Xyz.Length;i++) f.Write(i%3==1?m.Xyz[i]:m.Xyz[i]*scale); f.Write(m.Rgba); foreach(var v in m.Flags) f.Write(v); foreach(var v in m.Indices) f.Write(v); }
   what(Out,f); f.Write(0); Console.WriteLine($"{name}: {n} meshes, {quads} quads, {ms/n:0.0} ms each"); }
  double Near(int l,int X,int Z){ double b=l<0?64:FarSection.Blocks(l),cx=(X+.5)*b-S,cz=(Z+.5)*b-S; return Math.Sqrt(Math.Pow(Math.Max(0,Math.Abs(cx)-b/2),2)+Math.Pow(Math.Max(0,Math.Abs(cz)-b/2),2)); }
  if(old) Write("real",(o,_)=>{ for(int Z=0;Z<S*2/64;Z++) for(int X=0;X<S*2/64;X++) if(Near(-1,X,Z)<640) o(-1,X,Z,false); });
  void Land(string name,int only,bool fine)=>Write(name,(o,_)=>{ int l=only; for(int Z=0;Z<S*2/FarSection.Blocks(l);Z++) for(int X=0;X<S*2/FarSection.Blocks(l);X++){ double d=Near(l,X,Z); if(d<640) o(l,X,Z,fine&&d<448); } });
  string t=old?"old":"new"; Land(t+"2",2,false); Land(t+"1",1,false); Land(t+"0",0,false); if(!old) Land("fine",0,true);
  // The way the game shows it: small blocks close by, bigger ones behind, all the way to the end
  void Whole(string name,double small,double middle)=>Write(name,(o,_)=>{ void Pick(int l,int X,int Z){ if(l>0&&Near(l,X,Z)<(l==1?small:middle)){ for(int i=0;i<4;i++) Pick(l-1,X*2+(i&1),Z*2+(i>>1)); return; } o(l,X,Z,l==0&&Near(0,X,Z)<448); } for(int Z=0;Z<S*2/512;Z++) for(int X=0;X<S*2/512;X++) Pick(2,X,Z); });
  if(old) Whole("oldwhole",0,0); else Whole("newwhole",1024,2200);
 } }
