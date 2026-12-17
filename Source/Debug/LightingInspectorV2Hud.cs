#if CLIENT && SNOW_RD
using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using Barotrauma;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Graphics.PackedVector;

namespace Vostok.Rendering.LightingV2;

// Six registered pairs at the same camera UV, no separate auto-exposures. Current
// RGB-only previews use the device's clamp (FP16 preview is NOT a second tone map).
// A sampled, explicitly dated false-colour grid is a separate diagram, never composited
// on a later live frame. It contains CPU colours only, not a retained scene texture.
internal sealed class LightingInspectorV2Hud : IDisposable
{
    private static readonly (string Name,BufV2 A,BufV2 B)[] Pairs = {
        ("01  Scene albedo | Native x2",BufV2.SceneAlbedo,BufV2.NativeLit),
        ("02  Direct | Owned HDR   [relative radiance]",BufV2.DirectLight,BufV2.OwnedHdr),
        ("03  Shadow visibility | Cab mask   [data]",BufV2.ShadowView,BufV2.CabMask),
        ("04  Fog half | Reconstructed   [scatter]",BufV2.FogHalf,BufV2.FogFull),
        ("05  Bright | Reconstructed bloom",BufV2.Bright,BufV2.Up),
        ("06  Display PRE-LOS | Native POST-LOS",BufV2.Display,BufV2.Display)
    };
    private const int Nx=8, Ny=4, Limit=8192;
    private readonly GraphicsDevice device;
    private readonly SpriteBatch batch;
    private readonly LightingStateV2 state = new();
    private readonly BlendState rgb = new() { ColorSourceBlend=Blend.One,ColorDestinationBlend=Blend.Zero,
        ColorWriteChannels=ColorWriteChannels.Red|ColorWriteChannels.Green|ColorWriteChannels.Blue };
    private readonly Color[] strip = new Color[Limit];
    private readonly HalfVector4[] energy = new HalfVector4[Limit];
    private readonly Color[] stops = new Color[Nx*Ny], clips = new Color[Nx*Ny];
    private double nextProbe;
    private long shot, priorHud;
    private ulong priorProducer, shotProducer;
    private string sample, description, generationIds;
    private static readonly ConditionalWeakTable<Texture2D,Generation> tags = new();
    private sealed class Generation { internal readonly long Id=System.Threading.Interlocked.Increment(ref sequence); }
    private static long sequence;
    internal bool Submitted { get; private set; }

    internal LightingInspectorV2Hud(GraphicsDevice d) {
        device=d;
        try { batch=new SpriteBatch(d); } catch { rgb.Dispose(); throw; }
    }

    private static string Info(Texture2D t) => t==null ? "not captured" : $"{t.Width}x{t.Height} {t.Format}";
    private static long Id(Texture2D t) => t==null ? 0 : tags.GetValue(t, static _=>new Generation()).Id;
    private void Label(string t,int x,int y,float scale,Color color) =>
        GUIStyle.SmallFont.DrawString(batch,t,new Vector2(x,y),color,0,Vector2.Zero,scale,SpriteEffects.None,0,forceUpperCase:ForceUpperCase.No);

    internal void Draw(LightingInspectorV2 f,Texture2D nativePost,long hudFrame) {
        Submitted=false;
        if (device.IsDisposed || device.RenderTargetCount!=0 || GUIStyle.SmallFont==null) return;
        if (f.Completed && !LightingPipelineV2.IsCompleted(f.Serial)) f.Clear();
        var vp=device.Viewport;
        int w=vp.Width,h=vp.Height;
        if (w<120 || h<120) return;
        Texture2D post = f.Completed && LightingInspectorV2.Usable(device,nativePost) && nativePost.Format==SurfaceFormat.Color &&
            nativePost.Width==w && nativePost.Height==h ? nativePost:null;
        // Availability, generation, discontinuity, loss or changed device must never expose an old snapshot.
        string ids = f.Completed ? $"{Id(post)}/{Id(f.Get(BufV2.OwnedHdr))}/{Id(f.Get(BufV2.Display))}" : null;
        if (ids==null || ids!=generationIds || priorHud+1!=hudFrame || priorProducer+1!=f.Serial) { shot=0; sample=null; nextProbe=0; }
        generationIds=ids; priorHud=hudFrame; priorProducer=f.Serial;
        double now=Timing.TotalTime;
        using var guard=state.Save(device,false);
        if (f.Completed && now>=nextProbe) {
            nextProbe=now+1.25; shot=0; sample=null;
            var hdr=f.Get(BufV2.OwnedHdr);
            if (post!=null && hdr!=null && w<=Limit) Probe(hdr,post,hudFrame,f.Serial);
        }
        int cols=w>=880?3:2,rows=6/cols;
        float scale=Math.Clamp(Math.Min(w/1250f,h/870f),.42f,1);
        int lh=Math.Max(10,(int)Math.Ceiling(GUIStyle.SmallFont.MeasureString("Ag").Y*scale)), top=lh*2+10;
        int cw=Math.Max(18,(w-8)/cols), ch=Math.Max(14,(h-top-4*lh-10)/rows);
        Submitted=true;
        batch.Begin(SpriteSortMode.Deferred,rgb,SamplerState.PointClamp,DepthStencilState.None,RasterizerState.CullNone);
        try {
            GUI.DrawRectangle(batch,new Rectangle(0,0,w,h),new Color(10,18,24),true);
            Label($"LIGHTING V2   /   LOCAL SP   ·   HUD #{hudFrame}   ·   {(f.Completed?$"V2 #{f.Serial}  {f.Path}  {f.Features}":"not captured (no complete V2 frame)")}",5,3,scale,Color.LightCyan);
            Label("Left/right split at the same UV. Float preview clamps to SDR; not a tone map.  GPU pass ms: N/A (no timestamp query).",5,lh+4,scale,Color.Silver);
            for (int i=0; i<Pairs.Length; ++i) {
                var p=Pairs[i]; var a=f.Get(p.A); var b=i==5?post:f.Get(p.B);
                int x=5+i%cols*cw,y=top+i/cols*ch;
                Label(p.Name,x,y,scale,Color.White);
                Label($"{Info(a)} | {Info(b)}",x,y+lh,scale,Color.LightGray);
                int area=ch-2*lh-4;
                if (area<4) continue;
                int pw=Math.Max(2,Math.Min(cw-6,(int)(area*w/(double)h))),ph=Math.Max(1,(int)(pw*h/(double)w));
                Rectangle r=new(x,y+2*lh+2,pw,ph);
                GUI.DrawRectangle(batch,r,new Color(30,40,50),true);
                Half(a,r,false); Half(b,r,true);
                GUI.DrawLine(batch,new Vector2(x+pw/2,r.Top),new Vector2(x+pw/2,r.Bottom),Color.LightCyan);
            }
            int sy=top+rows*ch;
            if (shot>0) {
                int cell=Math.Max(2,Math.Min(6,lh/2)), sy2=sy+lh+1, left=6, right=left+(Nx+2)*cell;
                Label($"Sparse probe #{shotProducer} / HUD #{shot} (1.25 s). Left: owned HDR stops vs Y=1. Right: native post-LOS SDR codes.",5,sy,scale,Color.LightCyan);
                Grid(stops,left,sy2,cell); Grid(clips,right,sy2,cell);
                Label(sample,right+(Nx+1)*cell,sy2,scale,Color.White);
                Label(description,right+(Nx+1)*cell,sy2+lh,scale,Color.Silver);
            } else Label("False colour: N/A (no matching, readable RGBA16F + post-LOS Color pair).",5,sy,scale,Color.Silver);
        } finally { batch.End(); }
    }
    private void Half(Texture2D t,Rectangle d,bool right) {
        if(t==null) return;
        int half=d.Width/2,src=t.Width/2;
        var dst=new Rectangle(d.X+(right?half:0),d.Y,right?d.Width-half:half,d.Height);
        var region=new Rectangle(right?src:0,0,right?t.Width-src:Math.Max(1,src),t.Height);
        if(dst.Width>0) batch.Draw(t,dst,region,Color.White);
    }
    private void Grid(Color[] v,int x,int y,int cell) {
        for(int j=0;j<Ny;j++) for(int i=0;i<Nx;i++) GUI.DrawRectangle(batch,new Rectangle(x+i*cell,y+j*cell,cell-1,cell-1),v[j*Nx+i],true);
    }
    private void Probe(Texture2D hdr,Texture2D post,long hudFrame,ulong serial) {
        if (!LightingInspectorV2.Usable(device,hdr) || !LightingInspectorV2.Usable(device,post) ||
            hdr.Format is not (SurfaceFormat.HalfVector4 or SurfaceFormat.HdrBlendable)) return;
        try {
            int w=hdr.Width,h=hdr.Height, white=0,high=0,clip=0; double peak=0;
            for(int j=0;j<Ny;j++) {
                int y=(2*j+1)*h/(2*Ny); Rectangle row=new(0,y,w,1);
                hdr.GetData(0,row,energy,0,w); post.GetData(0,row,strip,0,w);
                for(int i=0;i<Nx;i++) {
                    int x=(2*i+1)*w/(2*Nx); Vector4 p=energy[x].ToVector4(); Color c=strip[x];
                    double l=.2126*p.X+.7152*p.Y+.0722*p.Z;
                    if(!double.IsFinite(l)||l<0) return;
                    peak=Math.Max(peak,l);
                    double ev=Math.Log2(Math.Max(l,1e-12)); int at=j*Nx+i;
                    stops[at]=l==0?Color.Black:ev< -2?Color.MidnightBlue:ev<0?Color.SteelBlue:ev<2?Color.LightGreen:Color.Orange;
                    bool a=c.R>=250&&c.G>=250&&c.B>=250, b=c.R>=250||c.G>=250||c.B>=250, k=c.R==255||c.G==255||c.B==255;
                    white+=a?1:0; high+=b?1:0; clip+=k?1:0;
                    clips[at]=k?Color.Magenta:a?Color.Gold:b?Color.SteelBlue:Color.DarkSlateGray;
                }
            }
            sample=string.Create(CultureInfo.InvariantCulture,$"Yrel peak {peak:G4}; all>=250 {white}/{Nx*Ny}; any>=250 {high}/{Nx*Ny}; any=255 {clip}/{Nx*Ny}.");
            description="HDR: black=0 / navy < -2 / blue < 0 / green < +2 / orange >= +2 stops. SDR: magenta = clipped.";
            shot=hudFrame; shotProducer=serial;
        } catch (Exception) { shot=0; sample=null; } // Do not reinterpret bytes or report a stale measurement.
    }
    public void Dispose() { try { batch.Dispose(); } finally { rgb.Dispose(); } }
}
#endif
