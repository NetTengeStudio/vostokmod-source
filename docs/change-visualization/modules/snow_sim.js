/* Vostok offline atlas — V3. No engine, network, external assets or dependencies.
 * Numerical source: Source/Shared/Weather/SnowVolume.cs, WeatherState.cs,
 * PolarSky.cs, SnowPhysics.cs. Old SnowVolume blob 1e13642fd2816d4fb45681121692e23301728bd0
 * is identical at main 8e13288 and the rework base 15949e4. Final AFTER ed81317706461953f877c2a378742e2db0f89031, blob
 * 084393d3e8d4c4d6d83dd746edf0d3409580ea91. Scope: Advance/Collect with
 * WeatherAirflow=null and Present(0); the browser scene and masks are illustrative.
 */
(function () {
  'use strict';
  const namespace = window.VostokModules = window.VostokModules || {};
  const mounted = new WeakMap();
  const f = Math.fround, plus = (a,b) => f(a+b), sub = (a,b) => f(a-b), mul = (a,b) => f(a*b), div = (a,b) => f(a/b);
  const expf = x => f(Math.exp(x)), powf = (x,y) => f(Math.pow(x,y)), sqrtf = x => f(Math.sqrt(x));
  const clamp = (x,a,b) => Math.min(b,Math.max(a,x)), sat = x => clamp(x,0,1);
  const step = 1/60, Step = f(step), tauF = f(2*Math.PI), shutter = div(1,160), gravity = f(9.81);
  const capacity = 4096, seed = 73, period = 256, fine = .5, transport = .72, meanDiameter = f(1.08);
  const layerNames = ['Средние','Дальние','Приземные','Ближние'];
  const nearColors = ['#d7f0ff','#86beef','#5dc9cf','#f0f9ff'];
  const layerOrder = [1,0,3];
  const palette = { ink:'#edf6ff', muted:'#9eb4cd', border:'#25405d', blue:'#80d9ff', green:'#65e9c2', amber:'#ffca83', rose:'#ff8d8d' };
  const formats = new Map();
  const num = (x,digits=3) => {
    if(!Number.isFinite(x))return 'н/д';
    if(!formats.has(digits))formats.set(digits,new Intl.NumberFormat('ru-RU',{maximumFractionDigits:digits}));
    return formats.get(digits).format(x);
  };
  const positive = x => x >= 0 ? '+'+num(x,2) : num(x,2);
  const point = (x,y) => `(${num(x,2)}; ${num(y,2)})`;
  function smooth(x) { x=f(sat(x)); return mul(mul(mul(x,x),x),plus(mul(x,sub(mul(x,6),15)),10)); }
  function mixf(a,b,t) { return plus(a,mul(sub(b,a),t)); }
  function hash(x) { x ^= x>>>16; x=Math.imul(x,0x7feb352d); x^=x>>>15; x=Math.imul(x,0x846ca68b); return (x^(x>>>16))>>>0; }
  function unit(x) { return (hash(x)>>>8)/16777216; }
  function mod(x,span) { return x-Math.floor(x/span)*span; }
  function wrap(x,span) { return f(x-Math.floor(x/span+.5)*span); }
  function phase(x, travel) { return mod((x-travel*transport)*fine,period); }
  function mix64(x) {
    x=BigInt.asUintN(64,x); x=BigInt.asUintN(64,(x^(x>>30n))*0xbf58476d1ce4e5b9n);
    x=BigInt.asUintN(64,(x^(x>>27n))*0x94d049bb133111ebn); return x^(x>>31n);
  }
  function identity(slot, x, y, noiseSeed) {
    const a=mix64(BigInt(x)), b=mix64(BigInt(y)+0x9e3779b97f4a7c15n);
    const c=(BigInt(noiseSeed)<<32n)|BigInt(slot);
    return mix64(a^(BigInt.asUintN(64,b<<29n)|(b>>35n))^mix64(c))&0x7fffffffffffffffn;
  }
  // SnowWindTile: the same seeded blue texels. C# float operations stay float in the old path;
  // new path reduces only after frequency AND transport scaling in double.
  class GustTile {
    constructor(noiseSeed) {
      this.blue = new Uint8Array(period*period);
      for(let i=0;i<this.blue.length;i++) this.blue[i]=(hash(noiseSeed^0xb5297a4d^Math.imul(i,747796405))>>>16)&255;
    }
    at(x,y) { return this.blue[(y&255)*period+(x&255)]; }
    curlOld(x,y,out) {
      const ix=Math.floor(x),iy=Math.floor(y),u=sub(x,ix),v=sub(y,iy),mu=sub(1,u),mv=sub(1,v);
      const du=mul(mul(mul(mul(30,u),u),mu),mu), dv=mul(mul(mul(mul(30,v),v),mv),mv), scale=f(1/255);
      const a=mul(this.at(ix,iy),scale),b=mul(this.at(ix+1,iy),scale),c=mul(this.at(ix,iy+1),scale),d=mul(this.at(ix+1,iy+1),scale);
      out[0]=mul(dv,mixf(sub(c,a),sub(d,b),smooth(u))); out[1]=mul(-du,mixf(sub(b,a),sub(d,c),smooth(v)));
    }
    curl(x,y,out) {
      const ix=Math.floor(x),iy=Math.floor(y),u=x-ix,v=y-iy;
      const du=30*u*u*(1-u)*(1-u),dv=30*v*v*(1-v)*(1-v),su=u*u*u*(u*(u*6-15)+10),sv=v*v*v*(v*(v*6-15)+10);
      const scale=1/255, a=this.at(ix,iy)*scale,b=this.at(ix+1,iy)*scale,c=this.at(ix,iy+1)*scale,d=this.at(ix+1,iy+1)*scale;
      const cross=d-c-b+a;
      out[0]=dv*((c-a)+su*cross); out[1]=-du*((b-a)+sv*cross);
    }
  }
  function rect(cx,cy,ox,oy,halfW,halfH) {
    const x=f(cx-ox),y=f(cy-oy),l=sub(x,halfW),r=plus(x,halfW),b=sub(y,halfH),t=plus(y,halfH);
    const w=sub(r,l),h=sub(t,b);
    return {l,r,b,t,w,h,cx:plus(l,mul(.5,w)),cy:plus(b,mul(.5,h)),feather:Math.max(f(.001),mul(f(.04),Math.min(w,h)))};
  }
  function oldBand(view,parity) {
    const level=mul(2,f(Math.log2(Math.max(div(view.w,32),div(view.h,20))))), lower=Math.floor(level);
    const upper=(lower&1)!==parity, frac=smooth(sub(level,lower));
    const scale=mul(f(1.52),powf(2,mul(upper?lower+1:lower,.5)));
    return {width:mul(32,scale),height:mul(20,scale),weight:upper?frac:sub(1,frac)};
  }
  const unitW=108/65536, unitH=67.5/65536;
  function band(view) {
    const scale=Math.max(view.w/32,view.h/20), level=Math.log2(scale), octave=clamp(Math.floor(level),-16,44), bits=octave+16;
    const stride=2**bits;
    return {stride,mask:(1n<<BigInt(bits))-1n, width:unitW*stride,height:unitH*stride,
      child:sub(1,smooth(f(level-octave))), area:(108*scale)*(67.5*scale)};
  }
  function weather(gust, reverse) {
    return {x:reverse?-17:17,y:f(-.4),speed:17,gust:f(gust),snow:f(.85),drifting:f(.6),temperature:-33,humidity:f(.72),cloud:f(.86)};
  }
  function opacityTarget(s) {
    const clear=sub(1,sat(s.cloud)),cold=sat(div(sub(-s.temperature,25),20));
    const diamond=mul(mul(mul(mul(mul(clear,clear),cold),sat(div(s.humidity,f(.3)))),sub(1,sat(mul(s.snow,2)))),sub(1,sat(div(s.speed,20))));
    const loft=mul(mul(f(.22),sat(s.drifting)),sat(div(sub(s.speed,3),8)));
    return sat(plus(Math.max(s.snow,loft),mul(f(.12),diamond)));
  }
  function diameterOf(noiseSeed,slot) {
    const u=unit(noiseSeed^Math.imul(slot,747796405)^0xe3294af1);
    return clamp(mul(-meanDiameter,f(Math.log(sub(1,mul(f(.98),u))))),f(.35),f(3.2));
  }
  function planes(noiseSeed,cap,isOld) {
    const far=Math.floor(cap*40/100),ne=Math.floor(cap*14/100), mi=cap-far-ne;
    return [[1,0,far,.63,.013,.60],[0,far,mi,1,.022,.94],[3,far+mi,ne,1.27,.030,.83]].map(([layer,first,count,parallax,size,opacity])=>{
      const half=Math.floor((count+1)/2);
      const p={layer,first,count,half,k:f(parallax),opacity:f(opacity),addrX:[],addrY:[],cacheX:[],cacheY:[],cacheId:[],moving:new Uint8Array(count)};
      for(const field of ['u','v','x','y','prevX','prevY','vx','vy','settle','response','drag','phase','freq','flutter','size']) p[field]=new Float64Array(count);
      for(let i=0;i<count;i++) {
        const slot=first+i, bank=i<half?0:1,rank=i-bank*half+1, h=hash(noiseSeed^Math.imul(slot,747796405));
        let x=rank*.7548776662466927+bank*.41+layer*.177+.043*unit(h^0x22f3d9),y=rank*.5698402909980532+bank*.73+layer*.283+.043*unit(h^0x1889a1);
        x-=Math.floor(x);y-=Math.floor(y);
        const d=diameterOf(noiseSeed,slot);
        p.size[i]=mul(d,f(size)); p.settle[i]=mul(f(.8),powf(Math.max(f(.05),d),f(.16)));
        if(isOld) {
          p.u[i]=f(x);p.v[i]=f(y);
          const tau=Math.max(f(.01),div(p.settle[i],gravity));
          p.drag[i]=expf(div(-Step,tau));p.response[i]=mul(tau,sub(1,p.drag[i]));
          p.phase[i]=mul(tauF,unit(h^0x1883ad8));p.freq[i]=mul(Step,plus(f(3.4),mul(p.phase[i],f(.42))));
          p.flutter[i]=mul(f(.10),sqrtf(div(d,meanDiameter)));
        } else {
          x*=65536;y*=65536;
          p.addrX[i]=(mix64(BigInt((h^0xcd13401b)>>>0))&~65535n)|BigInt(Math.floor(x));
          p.addrY[i]=(mix64(BigInt((h^0xa9181a09)>>>0))&~65535n)|BigInt(Math.floor(y));
          p.u[i]=x-Math.floor(x);p.v[i]=y-Math.floor(y);
          const tau=Math.max(.01,p.settle[i]/gravity);
          p.drag[i]=Math.exp(-step/tau);p.response[i]=tau*(1-p.drag[i]);
          p.phase[i]=2*Math.PI*unit(h^0x1883ad8);p.freq[i]=step*(3.4+p.phase[i]*.42);
          p.flutter[i]=.10*Math.sqrt(div(d,meanDiameter));
        }
      }
      return p;
    });
  }
  const densityGain=sub(1,expf(div(-Step,f(.32)))), budgetGain=sub(1,expf(div(-Step,f(.18))));
  const gustGain=1-Math.exp(-step/.32);
  // No animation clock or drawing call can move the simulation. The JavaScript API here advances
  // one C# 1f/60 per fixed tick; a float remainder remains as in SnowVolume.
  class Volume {
    constructor(isOld, tile, noiseSeed=seed, cap=capacity) {
      this.old=isOld;this.tile=tile;this.seed=noiseSeed;this.cap=cap;this.planes=planes(noiseSeed,cap,isOld);
      this.age=this.remainder=this.travelX=this.travelY=this.lastX=this.lastY=this.gust=this.lastGust=0;
      this.density=this.budget=this.wx=this.wy=0;this.initialized=false;this.stepped=false;
      this.tmp=[0,0];this.oldTmp=[0,0];
    }
    fraction(b) {
      return mul(Math.min(1,div(mul(mul(mul(b.width,b.height),f(12.8)),sqrtf(this.density)),this.cap)),div(this.budget,this.cap));
    }
    relative(p,i,b,dx,dy,pred,vx,vy,out) {
      out[0]=wrap(mul(p.u[i],b.width)+p.k*(dx+p.x[i]+mul(pred,vx)),b.width);
      out[1]=wrap(mul(p.v[i],b.height)+p.k*(dy-this.age*p.settle[i]+p.y[i]+mul(pred,vy)),b.height);
    }
    advance(view,s,limit=this.cap) {
      const target=opacityTarget(s);
      const speed=sqrtf(plus(mul(s.x,s.x),mul(s.y,s.y)));
      const gust=clamp(s.speed*s.gust*.065,0,1.4)/(1+speed*fine*(1-transport));
      if(!this.initialized) {
        this.initialized=true;this.density=target;this.budget=limit;this.wx=s.x;this.wy=s.y;
        if(!this.old) {
          this.gust=this.lastGust=gust;
          for(const p of this.planes) for(let i=0;i<p.count;i++) {p.vx[i]=s.x;p.vy[i]=s.y-p.settle[i];}
        }
      }
      this.remainder+=Step;
      const bands=this.old?[oldBand(view,0),oldBand(view,1)]:null;
      const turbulence=clamp(mul(mul(s.speed,s.gust),f(.065)),0,f(1.4));
      while(this.remainder+1e-10>=step) {
        this.remainder=Math.max(0,this.remainder-step);
        this.density=plus(this.density,mul(sub(target,this.density),densityGain));
        this.budget=plus(this.budget,mul(sub(limit,this.budget),budgetGain));
        this.wx=s.x;this.wy=s.y;
        if(this.old) { if(this.density>.0001) for(let b=0;b<2;b++) this.integrateOld(b,bands[b],view,turbulence); }
        else {
          this.lastGust=this.gust;this.gust+=(gust-this.gust)*gustGain;
          for(const p of this.planes) for(let i=0;i<p.count;i++) {
            const ph=p.phase[i]+p.freq[i];p.phase[i]=ph>=2*Math.PI?ph-2*Math.PI:ph;
            const tx=this.wx+p.flutter[i]*Math.sin(ph),ty=this.wy-p.settle[i],rx=p.vx[i]-tx,ry=p.vy[i]-ty;
            p.prevX[i]=p.x[i];p.prevY[i]=p.y[i];
            p.x[i]+=tx*step+rx*p.response[i];p.y[i]+=ty*step+ry*p.response[i];
            p.vx[i]=tx+rx*p.drag[i];p.vy[i]=ty+ry*p.drag[i];
          }
        }
        this.lastX=this.travelX;this.lastY=this.travelY;this.travelX+=this.wx*step;this.travelY+=this.wy*step;
        this.age+=step;this.stepped=true;
      }
    }
    integrateOld(bank,b,view,turbulence) {
      if(b.weight===0) return;
      const fraction=this.fraction(b),dx=this.travelX-view.cx,dy=this.travelY-view.cy;
      const ex=f(phase(view.cx,this.travelX)),ey=f(phase(view.cy,this.travelY));
      const out=this.tmp,curl=this.oldTmp;
      for(const p of this.planes) {
        const start=bank*p.half, n=bank?p.count-start:p.half,end=start+Math.min(n,Math.ceil(mul(n,fraction)));
        for(let i=start;i<end;i++) {
          this.relative(p,i,b,dx,dy,0,0,0,out);
          let x=this.wx,y=this.wy;
          if(turbulence>0) {
            this.tile.curlOld(plus(ex,mul(out[0],fine)),plus(ey,mul(out[1],fine)),curl);
            x=plus(x,mul(curl[0],turbulence));y=plus(y,mul(curl[1],turbulence));
          }
          const ph=plus(p.phase[i],p.freq[i]);p.phase[i]=ph>=tauF?sub(ph,tauF):ph;
          const tx=plus(x,mul(p.flutter[i],f(Math.sin(ph)))),ty=sub(y,p.settle[i]);
          const rx=p.moving[i]?sub(p.vx[i],tx):0,ry=p.moving[i]?sub(p.vy[i],ty):0;p.moving[i]=1;
          p.vx[i]=plus(tx,mul(rx,p.drag[i]));p.vy[i]=plus(ty,mul(ry,p.drag[i]));
          p.x[i]+=sub(tx,this.wx)*step+mul(rx,p.response[i]);p.y[i]+=sub(y,this.wy)*step+mul(ry,p.response[i]);
        }
      }
    }
    collect(view,ox=0,oy=0,exposure=null) {
      const out=[];
      if(!this.initialized || this.density<=.0001) return out;
      const opacity=sqrtf(sqrtf(this.density));
      if(this.old) {
        const bands=[oldBand(view,0),oldBand(view,1)], dx=this.travelX-view.cx,dy=this.travelY-view.cy;
        const pred=f(this.remainder);let emitted=0;
        for(const p of this.planes) for(let bank=0;bank<2;bank++) {
          const b=bands[bank];if(b.weight<=f(.002))continue;
          const start=bank*p.half,n=bank?p.count-start:p.half,need=mul(n,this.fraction(b));
          const ramp=div(1,Math.max(1,mul(f(.12),need))),end=start+Math.min(n,Math.ceil(need));
          const peak=mul(mul(b.weight,opacity),p.opacity);
          for(let i=start;i<end && emitted<this.cap;i++) {
            const vx=p.moving[i]?p.vx[i]:this.wx,vy=p.moving[i]?p.vy[i]:sub(this.wy,p.settle[i]);
            this.relative(p,i,b,dx,dy,pred,vx,vy,this.tmp);
            const qx=plus(view.cx,this.tmp[0]),qy=plus(view.cy,this.tmp[1]);
            const edge=Math.min(sub(qx,view.l),sub(view.r,qx),sub(qy,view.b),sub(view.t,qy));
            let a=mul(peak,smooth(div(edge,view.feather)));if(a<=f(.002))continue;
            a=mul(a,smooth(mul(sub(need,i-start),ramp)));if(a<=f(.002))continue;
            emitted++;
            // Old WeatherParticles.Collect clips only the drawable. The scalar
            // receiver comes from schematic geometry here, not WeatherGrid.
            if(exposure) {a=mul(a,exposure(ox+qx,oy+qy,true));if(a<=f(.003))continue;}
            const slot=p.first+i,k=mul(p.k,shutter);
            out.push({id:slot,slot, layer:p.layer,a,size:p.size[i], qx:ox+qx,qy:oy+qy,rx:this.tmp[0],ry:this.tmp[1],
              sx:mul(vx,k),sy:mul(vy,k),vx,vy});
          }
        }
      } else {
        const b=band(view),cx=ox+view.cx,cy=oy+view.cy,hw=mul(.5,view.w),hh=mul(.5,view.h),fwd=this.remainder/step;
        const guard=(1+fwd)*(1.875*this.gust)+fwd*(1.875*this.lastGust);
        const fraction=Math.min(1,b.area*12.8*Math.sqrt(this.density)/this.cap)*div(this.budget,this.cap);
        for(const p of this.planes) {
          const need=f(p.count*fraction),end=Math.min(p.count,Math.ceil(need));
          const ramp=div(1,Math.max(1,mul(f(.12),need))),peak=mul(opacity,p.opacity),w=hw/p.k+guard,h=hh/p.k+guard;
          for(let i=0;i<end&&out.length<this.cap;i++) {
            const a0=mul(peak,smooth(mul(sub(need,i),ramp)));if(a0<=f(.002))continue;
            const rx=Number(p.addrX[i]&b.mask),ry=Number(p.addrY[i]&b.mask);
            const sx=(rx+p.u[i])*unitW,sy=(ry+p.v[i])*unitH;
            const dx=this.stepped?p.x[i]-p.prevX[i]:p.vx[i]*step,dy=this.stepped?p.y[i]-p.prevY[i]:p.vy[i]*step;
            const dcx=cx-(sx+p.x[i]+fwd*dx),dcy=cy-(sy+p.y[i]+fwd*dy);
            const x0=Math.ceil((dcx-w)/b.width),x1=Math.floor((dcx+w)/b.width),y0=Math.ceil((dcy-h)/b.height),y1=Math.floor((dcy+h)/b.height);
            for(let iy=y0;iy<=y1&&out.length<this.cap;iy++) for(let ix=x0;ix<=x1&&out.length<this.cap;ix++) {
              const px=ix*b.stride+rx,py=iy*b.stride+ry;
              // Browser UI restricts these signed integer labels to the safe
              // JS range. All bitwise tests and IDs still use the real 64 bits.
              const parent=(((BigInt(px)^p.addrX[i])|(BigInt(py)^p.addrY[i]))&(b.mask+1n))===0n;
              const weight=parent?a0:mul(a0,b.child);if(weight<=f(.002))continue;
              const bx=(px+p.u[i])*unitW+p.x[i],by=(py+p.v[i])*unitH+p.y[i];
              let lx=0,ly=0,ex=0,ey=0;
              if(this.gust>0) {
                this.tile.curl(phase(bx,this.travelX),phase(by,this.travelY),this.tmp);
                lx=this.gust*this.tmp[0];ly=this.gust*this.tmp[1];
              }
              if(this.lastGust>0) {
                this.tile.curl(phase(bx-dx,this.lastX),phase(by-dy,this.lastY),this.oldTmp);
                ex=this.lastGust*this.oldTmp[0];ey=this.lastGust*this.oldTmp[1];
              }
              const vx=(dx+lx-ex)/step,vy=(dy+ly-ey)/step;
              lx+=vx*this.remainder;ly+=vy*this.remainder;
              const relX=f(((bx-cx)+lx)*p.k),relY=f(((by-cy)+ly)*p.k);
              const edge=Math.min(sub(hw,Math.abs(relX)),sub(hh,Math.abs(relY)));
              let a=mul(weight,smooth(div(edge,view.feather)));if(a<=f(.002))continue;
              const qx=plus(view.cx,relX),qy=plus(view.cy,relY);
              if(exposure) {
                const wX=f((bx-ox)+lx),wY=f((by-oy)+ly);
                let air=exposure(ox+wX,oy+wY,false);if(air<=f(.002))continue;
                if(p.k!==1&&(qx!==wX||qy!==wY))air=Math.min(air,exposure(ox+qx,oy+qy,false));
                a=mul(a,air);if(a<=f(.003))continue;
              }
              if(p.cacheX[i]!==px||p.cacheY[i]!==py) {
                p.cacheX[i]=px;p.cacheY[i]=py;p.cacheId[i]=identity(p.first+i,px,py,this.seed);
              }
              out.push({id:p.cacheId[i],slot:p.first+i,layer:p.layer,a,size:p.size[i],
                wx:bx+lx,wy:by+ly,vx,vy,qx:ox+qx,qy:oy+qy,rx:relX,ry:relY,sx:f(vx*p.k*shutter),sy:f(vy*p.k*shutter)});
            }
          }
        }
      }
      return out;
    }
  }

  function replay() {
    const tile=new GustTile(seed), a=rect(0,0,0,0,15,10), b=rect(2,0,0,0,15,10), s=weather(.68,false);
    return [true,false].map(old=>{
      const left=new Volume(old,tile),right=new Volume(old,tile);
      for(let t=0;t<60;t++) {left.advance(a,s);right.advance(b,s);}
      const index=new Map(),layers=layerOrder.map(layer=>({layer,common:0,max:0,speed:0,world:old?null:0}));
      for(const p of left.collect(a))if(p.a>f(.1))index.set(p.id,p);
      for(const q of right.collect(a)) if(q.a>f(.1)) {
        const p=index.get(q.id);if(!p)continue;
        const row=layers[layerOrder.indexOf(q.layer)];row.common++;
        row.max=Math.max(row.max,Math.hypot(q.qx-p.qx,q.qy-p.qy));
        row.speed=Math.max(row.speed,old?Math.hypot(q.sx-p.sx,q.sy-p.sy)/(shutter*[1,.63,0,1.27][p.layer]):Math.hypot(q.vx-p.vx,q.vy-p.vy));
        if(!old)row.world=Math.max(row.world,Math.hypot(q.wx-p.wx,q.wy-p.wy));
      }
      return layers;
    });
  }

  function installStyle() {
    if(document.getElementById('vostok-snowlab-style'))return;
    const css=document.createElement('style');css.id='vostok-snowlab-style';
    css.textContent=`
.vsl{color:#edf6ff;--sl-ink:#edf6ff;--sl-muted:#a8bed6;--sl-border:#2a4565;--sl-mint:#65e9c2;--sl-amber:#ffca83;display:grid;gap:14px;min-width:0;font:inherit}
.vsl *{box-sizing:border-box}.vsl h2,.vsl h3,.vsl p{margin:0}.vsl h2{color:var(--sl-ink);font-size:clamp(1.13rem,2.1vw,1.51rem);letter-spacing:-.02em}.vsl h3{color:var(--sl-ink);font-size:1rem}
.vsl .sl-card,.vsl figure{margin:0;padding:16px;border:1px solid var(--sl-border);border-radius:16px;background:linear-gradient(145deg,#17263b,#101b2c);min-width:0;box-shadow:0 12px 28px #0002}
.vsl .sl-lead{display:grid;gap:9px;padding:17px 18px;border-left:3px solid var(--sl-mint)}.vsl .sl-eyebrow{color:var(--sl-mint);font-size:.68rem;letter-spacing:.14em;font-weight:800;text-transform:uppercase}.vsl .sl-text,.vsl figcaption,.vsl .sl-note{color:var(--sl-muted);font-size:.84rem;line-height:1.55}.vsl .sl-note{font-size:.77rem}
.vsl .sl-legend{display:flex;flex-wrap:wrap;gap:7px}.vsl .sl-tag{border-radius:99px;border:1px solid #365575;color:#bdd2e7;padding:3px 9px;font-size:.67rem;font-weight:750;letter-spacing:.045em}.vsl .sl-tag.mint{color:var(--sl-mint);border-color:#2b6968;background:#163233}.vsl .sl-tag.amber{color:var(--sl-amber);border-color:#79603e;background:#342b25}
.vsl .sl-controls{display:grid;gap:12px}.vsl .sl-ranges,.vsl .sl-scenes,.vsl .sl-pair,.vsl .sl-metrics{display:grid;gap:10px;grid-template-columns:repeat(2,minmax(0,1fr))}.vsl .sl-ranges{grid-template-columns:repeat(4,minmax(0,1fr))}.vsl .sl-metrics{grid-template-columns:repeat(4,minmax(0,1fr));margin:12px 0}
.vsl .sl-range,.vsl .sl-metric{display:grid;gap:5px;border-radius:10px;background:#0d192a;border:1px solid #294361;padding:8px 10px;min-width:0}.vsl .sl-range span{display:flex;justify-content:space-between;align-items:baseline;gap:6px;color:#cadbf0;font-size:.76rem}.vsl .sl-range output,.vsl .sl-metric strong{color:var(--sl-mint);font-variant-numeric:tabular-nums;white-space:nowrap}.vsl .sl-metric strong{font-size:1.15rem}.vsl .sl-metric span{font-size:.73rem;color:var(--sl-muted)}
.vsl input[type=range]{width:100%;margin:2px 0;min-height:18px;accent-color:var(--sl-mint)}.vsl input[type=checkbox]{accent-color:var(--sl-mint);margin:0}.vsl .sl-flags,.vsl .sl-actions{display:flex;flex-wrap:wrap;gap:7px}.vsl .sl-flag,.vsl button{padding:7px 10px;border:1px solid #395a7f;border-radius:8px;background:#172a42;color:var(--sl-ink);font:inherit;font-size:.76rem;line-height:1.25;cursor:pointer}.vsl .sl-flag{display:inline-flex;gap:7px;align-items:center}.vsl button:hover{border-color:var(--sl-mint);background:#193840}.vsl .sl-primary{background:#1d4749;border-color:#419591;color:#d9fff6;font-weight:800}.vsl button:focus-visible,.vsl input:focus-visible,.vsl summary:focus-visible,.vsl canvas:focus-visible{outline:2px solid #88dcff;outline-offset:3px}.vsl button:disabled{opacity:.55;cursor:progress}
.vsl .sl-info,.vsl .sl-readout{font:.76rem/1.5 ui-monospace,Consolas,monospace;color:#bed3e9;overflow-wrap:anywhere}.vsl .sl-scene{padding:11px;display:grid;gap:7px}.vsl .sl-scene h3,.vsl .sl-chart h3{display:flex;align-items:center;gap:8px}.vsl .sl-scene h3:before{content:'';width:8px;height:8px;border-radius:50%;background:var(--sl-mint);box-shadow:0 0 12px #65e9c288}.vsl .sl-scene.old h3:before{background:var(--sl-amber);box-shadow:0 0 12px #ffca8388}
.vsl canvas{display:block;width:100%;background:#081323;border-radius:9px;border:1px solid #2d4a6b}.vsl .sl-snow-canvas{aspect-ratio:3/2;cursor:crosshair}.vsl .sl-graph-canvas{height:170px}.vsl .sl-chart{display:grid;gap:8px;padding:12px}.vsl .sl-chart .sl-readout{min-height:2.6em}.vsl .sl-graph-key{color:#c1d5e8;font-size:.72rem;display:flex;gap:10px;flex-wrap:wrap}.vsl .sl-graph-key span{white-space:nowrap}.vsl .sl-graph-key i{display:inline-block;width:9px;height:3px;vertical-align:middle;margin-right:4px}
.vsl .sl-coordinate{display:grid;gap:8px}.vsl .sl-flow{display:grid;gap:7px;grid-template-columns:repeat(4,minmax(0,1fr))}.vsl .sl-flow > div{background:#0d1d30;border:1px solid #2a496d;border-radius:9px;padding:8px 9px;min-width:0}.vsl .sl-flow b{color:#d9ecff;font-size:.78rem;display:block}.vsl .sl-flow code{display:block;color:#9bcced;font-size:.72rem;overflow-wrap:anywhere;margin-top:3px}
.vsl details{border-top:1px solid #2b4560;padding-top:8px}.vsl summary{cursor:pointer;color:#afdefd;font-size:.83rem;font-weight:700}.vsl .sl-detail{margin-top:8px;display:grid;gap:7px;overflow-wrap:anywhere}.vsl .sl-detail code{font-size:.78rem;color:#c5e0fd}.vsl .sl-data{display:grid;gap:10px}.vsl .sl-table-scroll{overflow:auto;max-width:100%}.vsl table{width:100%;min-width:390px;border-collapse:collapse;font-size:.76rem;color:#d7e8f7}.vsl th,.vsl td{padding:7px 6px;border-bottom:1px solid #29415d;text-align:right;font-variant-numeric:tabular-nums}.vsl th{color:#abcae7;font-weight:650}.vsl th:first-child,.vsl td:first-child{text-align:left}.vsl .sl-probe-result{display:grid;gap:8px}.vsl .sl-warm{color:var(--sl-amber)}.vsl .sl-good{color:var(--sl-mint)}
@media (max-width:820px){.vsl .sl-ranges,.vsl .sl-metrics{grid-template-columns:repeat(2,minmax(0,1fr))}}
@media (max-width:590px){.vsl .sl-scenes,.vsl .sl-pair{grid-template-columns:1fr}.vsl .sl-flow{grid-template-columns:repeat(2,minmax(0,1fr))}.vsl .sl-card{padding:12px}}
    `;
    document.head.append(css);
  }
  function el(tag,cl,content,parent) {
    const node=document.createElement(tag);if(cl)node.className=cl;if(content!==undefined&&content!==null)node.textContent=content;
    if(parent)parent.append(node);return node;
  }
  function button(parent,title,fn,primary=false) {
    const b=el('button',primary?'sl-primary':'',title,parent);b.type='button';b.addEventListener('click',fn);return b;
  }
  function slider(parent,label,key,min,max,delta,value,format,onChange) {
    const wrap=el('label','sl-range',null,parent), head=el('span','',label,wrap),out=el('output','',format(value),head);
    const input=el('input','',null,wrap);Object.assign(input,{type:'range',min,max,step:delta,value});input.dataset.snowControl=key;input.setAttribute('aria-label',label);
    input.addEventListener('input',()=>{out.value=format(+input.value);onChange(+input.value);});
    return {set(v){input.value=v;out.value=format(v);},input};
  }
  function flag(parent,label,key,on,onChange) {
    const wrap=el('label','sl-flag',null,parent),input=el('input','',null,wrap);input.type='checkbox';input.checked=on;input.dataset.snowControl=key;
    el('span','',label,wrap);input.addEventListener('change',()=>onChange(input.checked));return input;
  }
  function fmtCanvas(canvas) {
    // Use client dimensions, capped DPR, and CSS layout. Pixel scale is not
    // allowed to influence cadence, weather, camera view or sample membership.
    const w=canvas.clientWidth,h=canvas.clientHeight;if(!w||!h)return null;
    const dpr=clamp(window.devicePixelRatio||1,1,2), bw=Math.round(w*dpr),bh=Math.round(h*dpr);
    if(canvas.width!==bw||canvas.height!==bh){canvas.width=bw;canvas.height=bh;}
    const ctx=canvas.getContext('2d');if(!ctx)return null;
    ctx.setTransform(bw/w,0,0,bh/h,0,0);return {ctx,w,h};
  }
  function line(ctx,x1,y1,x2,y2,color,width=1) {
    ctx.strokeStyle=color;ctx.lineWidth=width;ctx.beginPath();ctx.moveTo(x1,y1);ctx.lineTo(x2,y2);ctx.stroke();
  }
  function arrow(ctx,x,y,xx,yy,color) {
    const a=Math.atan2(yy-y,xx-x),k=4;
    ctx.strokeStyle=color;ctx.lineWidth=1;ctx.beginPath();ctx.moveTo(x,y);ctx.lineTo(xx,yy);
    ctx.lineTo(xx-k*Math.cos(a-.48),yy-k*Math.sin(a-.48));ctx.moveTo(xx,yy);ctx.lineTo(xx-k*Math.cos(a+.48),yy-k*Math.sin(a+.48));ctx.stroke();
  }
  function plaque(ctx,x,y,label,color=palette.ink) {
    ctx.font='600 10px system-ui,sans-serif';ctx.textAlign='left';const w=ctx.measureText(label).width+14;
    ctx.fillStyle='#061322df';ctx.fillRect(x,y-12,w,17);ctx.fillStyle=color;ctx.fillText(label,x+7,y);return w;
  }
  const room={l:-5,r:4.7,b:-7.35,t:-1.55,gapL:-5.48,gapH:-3.86};
  function cabinMask(x,y,mode,old) {
    if(mode==='off')return 1;
    if(x>=room.l&&x<=room.r&&y>=room.b&&y<=room.t) {
      if(mode==='sealed'||x<room.r-3.7||y<=room.gapL||y>=room.gapH) return 0;
      const a=smooth(f(1-(room.r-x)/3.7));return old?mul(a,f(.16)):a;
    }
    return 1;
  }
  function drawScene(canvas,s,frame,old,displayed,pin) {
    const dims=fmtCanvas(canvas);if(!dims)return;
    const {ctx,w,h}=dims, {view,ox,oy}=frame;
    const cx=ox+view.cx,cy=oy+view.cy, px=w/view.w,py=h/view.h;
    // +Y up, then one inversion, and one viewport transform. Depth was
    // already applied by Collect, never by the pane or next tick.
    const X=x=>w*.5+(x-cx)*px,Y=y=>h*.5-(y-cy)*py;
    const backdrop=ctx.createLinearGradient(0,0,0,h);backdrop.addColorStop(0,'#08162c');backdrop.addColorStop(.72,'#24425b');backdrop.addColorStop(1,'#0c2032');
    ctx.fillStyle=backdrop;ctx.fillRect(0,0,w,h);
    const horizon=Y(-8.1);
    if(horizon>0&&horizon<h) {
      ctx.fillStyle='#162d43';ctx.beginPath();ctx.moveTo(0,h);
      for(let i=0;i<=40;i++) {
        const x=i/40*w,gx=cx+(x-w*.5)/px;
        ctx.lineTo(x,Y(-7.4+.68*Math.sin(gx*.17)+.29*Math.sin(gx*.61)));
      }
      ctx.lineTo(w,h);ctx.closePath();ctx.fill();
      ctx.fillStyle='#0a1e2c';ctx.fillRect(0,horizon,w,h-horizon);
      line(ctx,0,horizon,w,horizon,'#62829d91');
    }
    if(s.grid) {
      const space=s.zoom>=1.8?2:s.zoom>=.75?5:10;
      for(let x=Math.ceil((cx-view.w*.5)/space)*space;X(x)<=w;x+=space) {
        const screen=X(x);line(ctx,screen,0,screen,h,x===0?'#6ac9c896':'#a0c6ed35');
        if(screen>6&&screen<w-35)plaque(ctx,screen+3,h-9,'X '+num(x,0),'#a6d0f1');
      }
      for(let y=Math.ceil((cy-view.h*.5)/space)*space;Y(y)>=0;y+=space) {
        const screen=Y(y);line(ctx,0,screen,w,screen,y===0?'#6ac9c896':'#a0c6ed35');
        if(screen>36&&screen<h-26)plaque(ctx,3,screen-3,'Y '+num(y,0),'#a6d0f1');
      }
    }
    if(s.cabin!=='off'&&X(room.r)>0&&X(room.l)<w&&Y(room.b)>0&&Y(room.t)<h) {
      const l=X(room.l),r=X(room.r),b=Y(room.b),t=Y(room.t);
      ctx.fillStyle='#101926e8';ctx.fillRect(l,t,r-l,b-t);
      ctx.fillStyle='#192330';ctx.fillRect(l+4,t+5,Math.max(0,r-l-9),Math.max(0,b-t-10));
      ctx.fillStyle='#1f3140';ctx.fillRect(l+7,t+11,Math.max(0,(r-l)*.31),Math.max(0,b-t-25));
      const weld='#76a9bf';line(ctx,l,b,r,b,weld,2);line(ctx,l,t,l,b,weld,2);line(ctx,l,t,r,t,weld,2);
      if(s.cabin==='sealed')line(ctx,r,t,r,b,weld,2);
      else {
        line(ctx,r,t,r,Y(room.gapH),weld,2);line(ctx,r,Y(room.gapL),r,b,weld,2);
        line(ctx,r-3,Y(room.gapH),r+4,Y(room.gapH),palette.green,2);line(ctx,r-3,Y(room.gapL),r+4,Y(room.gapL),palette.green,2);
      }
      if(r-l>88)plaque(ctx,l+6,t+16,s.cabin==='sealed'?'ЗАКРЫТО':'ПРОЁМ','#a9c5d9');
    }
    const lampX=s.cabin==='off'?1.3:room.r,lampY=(room.gapL+room.gapH)*.5, lampEnd=lampX+15;
    if(s.light&&s.cabin!=='sealed'&&X(lampEnd)>0&&X(lampX)<w) {
      const start=X(lampX),end=X(lampEnd),lamp=Y(lampY),wing=2.8*py;
      const glow=ctx.createLinearGradient(start,lamp,end,lamp);
      glow.addColorStop(0,'#ffd99b62');glow.addColorStop(.35,'#ffc5793b');glow.addColorStop(1,'#ffc57900');
      ctx.fillStyle=glow;ctx.beginPath();ctx.moveTo(start,lamp-2);ctx.lineTo(end,lamp-wing);ctx.lineTo(end,lamp+wing);ctx.lineTo(start,lamp+2);ctx.closePath();ctx.fill();
      line(ctx,start,lamp-4,start,lamp+4,'#ffe1a0',2);
    }
    // Illumination in this Canvas is not MGFX. The highlighting below never
    // feeds displacement, opacity of the medium, terrain mass or the kernel.
    let nextVector=0;
    for(let i=0;i<displayed.length;i++) {
      const p=displayed[i],x=X(p.qx),y=Y(p.qy);if(x<0||x>w||y<0||y>h)continue;
      const lit=s.light&&s.cabin!=='sealed'&&p.qx>=lampX&&p.qx<=lampEnd&&Math.abs(p.qy-lampY)<.18*(p.qx-lampX)+.16;
      const size=clamp(.65+p.size*(px+py)*.6,.65,2.6),a=clamp(.21+p.a*.87,.18,.99);
      ctx.globalAlpha=a;ctx.strokeStyle=lit?'#ffe9b9':nearColors[p.layer];ctx.lineWidth=size;ctx.lineCap='round';
      ctx.beginPath();ctx.moveTo(x-p.sx*px,y+p.sy*py);ctx.lineTo(x+.13,y);ctx.stroke();
      if(s.vectors&&!old&&i>=nextVector&&p.a>.055) {
        nextVector=i+Math.ceil(displayed.length/37);ctx.globalAlpha=.72;
        const xx=X(p.wx),yy=Y(p.wy);arrow(ctx,xx,yy,xx+.10*p.vx*px,yy-.10*p.vy*py,palette.green);
      }
      if(s.vectors&&old&&i>=nextVector&&p.a>.055) {
        nextVector=i+Math.ceil(displayed.length/37);ctx.globalAlpha=.76;arrow(ctx,x,y,x+.10*p.vx*px,y-.10*p.vy*py,palette.amber);
      }
    }
    ctx.globalAlpha=1;ctx.lineCap='butt';
    line(ctx,w*.5-5,h*.5,w*.5+5,h*.5,'#c6e7fb85');line(ctx,w*.5,h*.5-5,w*.5,h*.5+5,'#c6e7fb85');
    arrow(ctx,w-30,30,w-11,30,'#aedaff');arrow(ctx,w-30,30,w-30,12,'#aedaff');
    ctx.fillStyle='#aedaff';ctx.font='9px system-ui,sans-serif';ctx.fillText('+X',w-23,42);ctx.fillText('+Y',w-52,16);
    plaque(ctx,9,21,'C '+point(cx,cy)+' м');
    if(pin) {
      const x=X(pin.qx),y=Y(pin.qy);ctx.strokeStyle='#ffeb99';ctx.lineWidth=1.3;ctx.beginPath();ctx.arc(x,y,6,0,2*Math.PI);ctx.stroke();
      if(!old) {
        const wx=X(pin.wx),wy=Y(pin.wy);ctx.setLineDash([3,3]);line(ctx,x,y,wx,wy,'#ffeb99');ctx.setLineDash([]);
        ctx.fillStyle=palette.green;ctx.fillRect(wx-2,wy-2,4,4);
        if(wx>=0&&wx<w&&wy>15&&wy<h)plaque(ctx,clamp(wx+4,0,w-32),wy-5,'W',palette.green);
      }
    }
    return {X,Y,w,h};
  }

  function measure(telemetry) {
    const t=telemetry||{}, after=t.after||t.documents?.['docs/telemetry/after_rework.json']||{};
    const before=t.before||t.documents?.['docs/telemetry/baseline_before.json']||{};
    const collected=t.series?.snow?.after||after.snow_after||{}, prior=t.series?.snow?.before||after.snow_before_projection_only||{};
    const c=collected.continuous||{}, subseries=t.series?.snow?.adjacent||t.series?.snow?.adjacent_frames||null;
    const goodSupplement=subseries?.schema==='vostok.atlas.snow-adjacent/1'&&subseries.after_sha===t.after_sha&&subseries.seed===c.seed;
    const raw=goodSupplement?subseries.adjacent_frames:c.adjacent_frames;
    const adjacent=Array.isArray(raw)?raw.filter(r=>Number.isFinite(r.tick)&&Number.isFinite(r.compared)):[];
    const sparse=Array.isArray(c.observations)?c.observations.filter(r=>Array.isArray(r)&&r.length>=10):[];
    return {t,oldRows:prior.experiment?.layer_order_far_mid_near||before.measured_current_baseline?.frozen_camera_history_probe?.results||[],
      newRows:collected.experiment?.layer_order_far_mid_near||[], afterSnow:collected, c, adjacent, sparse, supplement:goodSupplement?subseries:null};
  }
  function compareTable(parent,left,right,label,asLive=false) {
    const wrap=el('div','sl-table-scroll',null,parent),table=el('table','',null,wrap);table.setAttribute('aria-label',label);
    const labels=['Слой','До Δ экрана, м','До Slot, N','После Δ экрана, м','После ID, N','После Δ мира, м'];
    const h=el('tr','',null,el('thead','',null,table));for(const lab of labels)el('th','',lab,h).scope='col';
    const body=el('tbody','',null,table), prep=x=>asLive?x?.max:(x?.projected_max_m??x?.max_position_m);
    for(const layer of layerOrder) {
      const a=left.find(x=>x.layer===layer),b=right.find(x=>x.layer===layer),row=el('tr','',null,body);
      el('th','',layerNames[layer],row).scope='row';el('td','sl-warm',num(prep(a),9),row);el('td','',num(a?.common,0),row);
      el('td','sl-good',num(prep(b),9),row);el('td','',num(b?.common,0),row);el('td','sl-good',num(asLive?b?.world:b?.physical_max_m,9),row);
    }
  }
  function graph(parent,config) {
    const box=el('figure','sl-chart',null,parent);el('h3','',config.title,box);el('p','sl-note',config.note,box);
    const canvas=el('canvas','sl-graph-canvas',null,box);canvas.setAttribute('role','img');canvas.setAttribute('aria-label',config.title+'. '+config.note);
    const legend=el('div','sl-graph-key',null,box);
    for(const ser of config.series) {const s=el('span','',null,legend);el('i','',null,s).style.backgroundColor=ser.color;s.append(document.createTextNode(ser.name));}
    const pointer=el('input','',null,box);pointer.type='range';pointer.min=0;pointer.max=config.rows.length-1;pointer.step=1;
    pointer.setAttribute('aria-label','Выбор измеренного тика: '+config.title);pointer.value=Math.max(0,config.rows.length-1);
    const read=el('figcaption','sl-readout','',box);let index=+pointer.value;
    function draw() {
      const d=fmtCanvas(canvas);if(!d)return;
      const {ctx,w,h}=d, L=46,R=w-12,T=17,B=h-27;
      if(R<=L||B<=T)return;
      const end=Math.max(1,config.last), X=x=>L+(R-L)*x/end,Y=y=>B-(B-T)*y/config.yMax;
      ctx.fillStyle='#0a1729';ctx.fillRect(0,0,w,h);ctx.font='10px ui-monospace,monospace';ctx.textBaseline='middle';
      for(let i=0;i<=3;i++) {
        const v=config.yMax*i/3,y=Y(v);line(ctx,L,y,R,y,'#2c4965');ctx.fillStyle='#a5c2dd';ctx.textAlign='right';ctx.fillText(num(v,2),L-5,y);
      }
      for(let i=0;i<=4;i++) {
        const v=Math.floor(end*i/4),x=X(v);line(ctx,x,T,x,B,'#26415a76');ctx.fillStyle='#a5c2dd';ctx.textAlign='center';ctx.fillText(num(v,0),x,B+11);
      }
      for(const row of config.rows) if(row.event==='camera_cut'||row.event==='hard_zoom') {
        const x=X(row.tick);line(ctx,x,T,x,B,row.event==='camera_cut'?'#ff8d8d85':'#ffca8360');
      }
      for(const ser of config.series) {
        ctx.strokeStyle=ser.color;ctx.fillStyle=ser.color;ctx.lineWidth=1.5;ctx.beginPath();let previous=null;
        for(const row of config.rows) {
          const value=row[ser.key];if(!Number.isFinite(value)){previous=null;continue;}
          const x=X(row.tick),y=Y(clamp(value,0,config.yMax));
          if(config.dots)ctx.rect(x-1.6,y-1.6,3.2,3.2);
          else if(previous===null||row.tick-previous>1)ctx.moveTo(x,y);else ctx.lineTo(x,y);
          previous=row.tick;
        }
        if(config.dots)ctx.fill();else ctx.stroke();
      }
      const row=config.rows[index];if(row) {
        const x=X(row.tick);line(ctx,x,T,x,B,'#cad9e1aa');
        for(const ser of config.series) if(Number.isFinite(row[ser.key])) {
          ctx.fillStyle=ser.color;ctx.beginPath();ctx.arc(x,Y(clamp(row[ser.key],0,config.yMax)),3,0,2*Math.PI);ctx.fill();
        }
        read.textContent=config.readout(row);pointer.setAttribute('aria-valuetext',read.textContent);
      }
    }
    pointer.addEventListener('input',()=>{index=+pointer.value;draw();});
    canvas.addEventListener('pointermove',ev=>{
      const b=canvas.getBoundingClientRect();const tick=clamp((ev.clientX-b.left-46)/(b.width-58),0,1)*config.last;
      let lo=0,hi=config.rows.length-1;while(lo<hi){const mid=(lo+hi)>>1;if(config.rows[mid].tick<tick)lo=mid+1;else hi=mid;}
      if(lo>0&&Math.abs(config.rows[lo-1].tick-tick)<Math.abs(config.rows[lo].tick-tick))lo--;
      if(lo!==index){index=lo;pointer.value=lo;draw();}
    });
    return draw;
  }
  function charts(parent,m) {
    const rerender=[];
    const section=el('section','sl-card sl-data',null,parent);
    const preliminary=m.t.preliminary||!m.t.after_sha;
    el('div','sl-eyebrow',preliminary?'03 / ИЗМЕРЕНИЯ · ПРЕДВАРИТЕЛЬНО':'03 / ИЗМЕРЕНИЯ · C# СТЕНД',section);
    el('h2','','Мера непрерывности: сравнивать только общий ID',section);
    el('p','sl-text','Данные ниже получены из исходного C# в headless-стенде. Это не FPS игры и не результат анимации на странице.',section);
    if(Number.isFinite(m.c.ticks)) {
      const metrics=el('div','sl-metrics',null,section);
      for(const [v,k] of [[num(m.c.max_adjacent_world_delta_m,6)+' м','Наибольший сдвиг W за тик'],[num(m.c.matched_adjacent,0),'Пар соседних тиков'],
        [num(m.c.weighted_ordinary_overlap*100,2)+' %','Доля общих ID, обычные тики'],[num(m.c.max_projected_shutter_m,6)+' м','Максимальный штрих, проекция']]) {
        const box=el('div','sl-metric',null,metrics);el('strong','',v,box);el('span','',k,box);
      }
    }
    if(m.adjacent.length||m.sparse.length) {
      const pair=el('div','sl-pair',null,section);
      const rows=m.adjacent.map(r=>({tick:r.tick,compared:r.compared,value:r.frame_max_world_m,bound:r.frame_max_pair_bound_m,
        born:r.births,gone:r.deaths,event:r.event_kind,ratio:r.max_pair_ratio}));
      if(rows.length) {
        const max=Math.max(...rows.map(r=>Number.isFinite(r.bound)?r.bound:0),...rows.map(r=>Number.isFinite(r.value)?r.value:0),.01);
        rerender.push(graph(pair,{title:'Мировой сдвиг за каждый тик',note:`${rows.length} точек, соседние кадры при 60 Гц; график разрывается, когда общих ID нет.`,
          rows,last:m.c.ticks-1,yMax:Math.ceil(max*12)/12,
          series:[{key:'value',color:palette.green,name:'Макс. |ΔW|, м'},{key:'bound',color:palette.amber,name:'Наибольший предел пары, м'}],
          readout:r=>`Тик ${r.tick}: ${r.compared===0?'общих ID нет, ΔW не определён':`|ΔW|max ${num(r.value,6)} м; предел ${num(r.bound,6)} м; пар ${num(r.compared,0)}`}${r.event==='camera_cut'?' · скачок камеры':''}`}));
      } else {
        const placeholder=el('figure','sl-chart',null,pair);el('h3','','Мировой сдвиг за каждый тик',placeholder);
        el('p','sl-note','В этой офлайн-копии нет покадровой серии ΔW. Соседний график сохраняет только реально записанные счётчики; максимум выше не подставляется на каждый тик.',placeholder);
      }
      const counts=rows.length?rows:m.sparse.map(r=>({tick:r[0],compared:r[7],born:r[8],gone:r[9],event:[220,275].includes(r[0])?'camera_cut':[115,135,335,355].includes(r[0])?'hard_zoom':'ordinary'}));
      const max=Math.max(...counts.map(r=>Math.max(r.compared,r.born,r.gone)),10);
      rerender.push(graph(pair,{title:'Видимые ID: общие, вошли, вышли',note:rows.length?'Розовые линии: перенос на 23 км по X и −8 км по Y. Янтарные: резкая смена zoom.':'Записаны отдельные тики (шаг 8 и события); точки не интерполированы.',
        rows:counts,last:m.c.ticks-1,dots:!rows.length,yMax:Math.ceil(max/100)*100,
        series:[{key:'compared',color:palette.green,name:'Общие ID'},{key:'born',color:palette.blue,name:'Вошли в выборку'},{key:'gone',color:palette.rose,name:'Вышли из выборки'}],
        readout:r=>`Тик ${r.tick}: ${num(r.compared,0)} общих; +${num(r.born,0)} вошли / −${num(r.gone,0)} вышли. ${r.event==='hard_zoom'?'Резкий zoom.':r.event==='camera_cut'?'Смена точки обзора.':''}`}));
      if(m.supplement) {
        const info=el('details','',null,section);el('summary','','Источник покадрового ряда и воспроизведение',info);
        const d=el('div','sl-detail',null,info);
        el('p','sl-note',`Отдельный замер из копии tests/Vostok.SnowContinuity/Movement.cs; seed ${m.supplement.seed}, итог ${m.supplement.after_sha}. Ни один файл игрового ядра не подменён. Исходная сводка after_rework.json совпала с результатом копии.`,d);
        el('code','',m.supplement.command,d);
        el('p','sl-note','В копии примените приведённый diff к Movement.cs, возьмите Source/Shared из указанного SHA. В графике предел = максимум пределов отдельных пар; C# проверяет каждую пару отдельно, а не лишь отношение этих двух максимумов.',d);
        if(m.supplement.instrumentation_unified_diff) { const log=el('pre','sl-note',m.supplement.instrumentation_unified_diff,d);log.style.cssText='white-space:pre-wrap;max-height:180px;overflow:auto;background:#0d192a;margin:0;padding:8px;'; }
      }
    } else el('p','sl-note','Покадровый стенд в этот набор ещё не включён. Непроверенные значения не показаны как нули.',section);
    el('h3','','Разная история камеры → один финальный вид',section);
    el('p','sl-text','За 60 тиков камера B смещена на +2 м относительно A; для сравнения обе Collect используют один вид. До измерялись только общие Slot и экранные координаты, после — общие StableId. Во всех строках α > 0,1 у обеих выборок.',section);
    compareTable(section,m.oldRows,m.newRows,'Парные замеры истории камеры в C#');
    if(m.afterSnow.rebase_redraw) {
      const r=m.afterSnow.rebase_redraw;
      el('p','sl-note',`Смена начала координат: ${num(r.redraws,0)} перерисовок, ${num(r.samples,0)} выборок; ΔW ${num(r.max_world_delta_m,6)} м, максимум округления проекции ${num(r.max_projected_delta_m,6)} м, ход симуляции ${num(r.simulation_advanced_s,6)} с.`,section);
    }
    return ()=>{for(const redraw of rerender)redraw();};
  }
  function correspondence(before,after,old) {
    if(!before)return {common:0,incoming:after.length,outgoing:0,delta:null};
    const index=new Map(before.map(p=>[p.id,p]));let common=0,delta=0;
    for(const q of after) {
      const p=index.get(q.id);if(!p)continue;
      common++;
      const dx=old?q.qx-p.qx:q.wx-p.wx,dy=old?q.qy-p.qy:q.wy-p.wy;delta=Math.max(delta,Math.hypot(dx,dy));
    }
    return {common,incoming:after.length-common,outgoing:before.length-common,delta:common?delta:null};
  }
  namespace.renderSnowSim=function renderSnowSim(container,manifest,telemetry) {
    if(!container||typeof container.replaceChildren!=='function')return;
    if(mounted.has(container))mounted.get(container)();
    installStyle();
    const m=measure(telemetry),root=el('div','vsl');container.replaceChildren(root);
    const intro=el('section','sl-card sl-lead',null,root);
    el('div','sl-eyebrow','01 / ОФЛАЙН-ЛАБОРАТОРИЯ · +Y ВВЕРХ',intro);
    el('h2','','Почему снег менял траекторию при движении камеры',intro);
    el('p','sl-text','Слева расчёт порыва зависит от проекции и банка масштаба. Справа камера меняет выборку мировых траекторий, но не движение этой частицы. Отрицательные координаты сами по себе исправны в обеих версиях.',intro);
    const legend=el('div','sl-legend',null,intro);
    for(const [css,label] of [['mint','ФИКСИРОВАННЫЙ ТИК 1/60 С'],['','4096 РАНГОВ · SEED 73'],['amber','СХЕМА, НЕ КАДР ИЗ ИГРЫ']])el('span','sl-tag '+css,label,legend);
    const controls=el('section','sl-card sl-controls',null,root);
    el('h3','','Управление общим видом и погодой',controls);
    el('p','sl-note','На паузе нажмите «Сдвиг начала»: мировая камера останется на месте. Откройте проём кабины, чтобы увидеть условный луч. Δ в панелях считается между соседними выборками, а не обязательно между тиками.',controls);
    const s={vx:0,vy:0,zoom:1,gust:.68,negativeX:false,negativeY:false,light:true,grid:true,vectors:false,reverse:false,cabin:'sealed',cx:0,cy:0,ox:0,oy:0,
      paused:typeof window.matchMedia==='function'&&window.matchMedia('(prefers-reduced-motion: reduce)').matches, remote:false};
    const ranges=el('div','sl-ranges',null,controls), flags=el('div','sl-flags',null,controls), actions=el('div','sl-actions',null,controls);
    const inputs={}, keys={};
    const tile=new GustTile(seed);
    let volumes=[new Volume(true,tile),new Volume(false,tile)], ended=false, raf=0, last=0, accum=0, tick=0;
    let visible=true, frame=null, rendered=[null,null], change=[null,null], pinned=[null,null], prevCount=[0,0];
    function setRange(key,v){s[key]=v;inputs[key].set(v);}
    inputs.vx=slider(ranges,'Камера Vx','vx',-24,24,.5,0,v=>positive(v)+' м/с',v=>{s.vx=v;manual('Скорость камеры X');});
    inputs.vy=slider(ranges,'Камера Vy','vy',-24,24,.5,0,v=>positive(v)+' м/с',v=>{s.vy=v;manual('Скорость камеры Y');});
    inputs.zoom=slider(ranges,'Масштаб','zoom',.5,2.7,.01,1,v=>num(v,2)+'×',v=>{s.zoom=v;manual('Новый масштаб, без тика');});
    inputs.gust=slider(ranges,'Порывы','gust',0,1,.01,.68,v=>num(v,2),v=>{s.gust=v;manual('Порыв задан для следующего тика');});
    keys.negativeX=flag(flags,'−X','negative-x',false,v=>{s.negativeX=v;s.cx=(v?-1:1)*Math.max(7,Math.abs(s.cx));manual('Перенос камеры по X, без тика');});
    keys.negativeY=flag(flags,'−Y','negative-y',false,v=>{s.negativeY=v;s.cy=(v?-1:1)*Math.max(6,Math.abs(s.cy));manual('Перенос камеры по Y, без тика');});
    keys.light=flag(flags,'Луч фары','headlight',true,v=>{s.light=v;manual('Только оформление луча',false);});
    keys.grid=flag(flags,'Сетка мира','world-grid',true,v=>{s.grid=v;manual('Только оформление сетки',false);});
    keys.vectors=flag(flags,'Векторы v','vectors',false,v=>{s.vectors=v;manual('Векторы на 0,1 с',false);});
    keys.reverse=flag(flags,'Ветер ←','reverse-wind',false,v=>{s.reverse=v;manual('Направление ветра задано для следующего тика',false);});
    const cabin=button(actions,'Кабина: закрыта',()=>{
      s.cabin=s.cabin==='sealed'?'open':s.cabin==='open'?'off':'sealed';
      cabin.textContent='Кабина: '+({sealed:'закрыта',open:'открыт проём',off:'выключена'}[s.cabin]);manual('Смена демонстрационной маски');
    });
    cabin.dataset.snowAction='cabin';
    const pause=button(actions,s.paused?'Пуск':'Пауза',()=>{s.paused=!s.paused;updatePause();manual(s.paused?'Пауза':'Непрерывный режим',false);},true);
    pause.dataset.snowAction='pause';
    const one=button(actions,'+1 тик',()=>{s.paused=true;updatePause();advance();manual('Один фиксированный шаг');});one.dataset.snowAction='step';
    const origin=button(actions,'Сдвиг начала',()=>{
      if(!s.ox&&!s.oy){s.ox=Math.floor((s.cx+16)/16)*16;s.oy=Math.floor((s.cy-32)/16)*16;if(!s.ox&&!s.oy)s.oy=-32;}
      else{s.ox=0;s.oy=0;}
      manual('Поменялось O, мировая камера C стоит');
    });origin.dataset.snowAction='rebase';
    const cut=button(actions,'Переход +23 км',()=>{
      const direction=s.remote?-1:1;s.cx+=direction*23000;s.cy-=direction*8000;s.remote=!s.remote;
      cut.textContent=s.remote?'Вернуть камеру':'Переход +23 км';manual('Скачок камеры, начало и время не менялись');
    });cut.dataset.snowAction='cut';
    const reset=button(actions,'К исходному виду',()=>{
      s.cx=s.cy=s.ox=s.oy=0;s.negativeX=s.negativeY=s.reverse=s.remote=false;s.light=true;s.grid=true;s.vectors=false;s.cabin='sealed';
      keys.negativeX.checked=keys.negativeY.checked=keys.reverse.checked=keys.vectors.checked=false;keys.light.checked=keys.grid.checked=true;
      setRange('vx',0);setRange('vy',0);setRange('zoom',1);setRange('gust',.68);cut.textContent='Переход +23 км';cabin.textContent='Кабина: закрыта';
      volumes=[new Volume(true,tile),new Volume(false,tile)];rendered=[null,null];pinned=[null,null];tick=0;advance();manual('Явный сброс по кнопке, тот же seed');
    });reset.dataset.snowAction='reset';
    const timing=el('p','sl-info sl-ticker','',controls),event=el('p','sl-info sl-event','',controls);event.setAttribute('aria-live','polite');
    const panes=el('div','sl-scenes',null,root);
    const views=[true,false].map(old=>{
      const card=el('figure','sl-scene'+(old?' old':''),null,panes);
      el('h3','',old?'До · камера в расчёте':'После · камера в проекции',card);
      const c=el('canvas','sl-snow-canvas',null,card);c.setAttribute('role','img');c.setAttribute('aria-label',old?'Снег: старая модель, Slot и проекционные координаты':'Снег: новые мировые траектории со StableId');
      const info=el('div','sl-readout','',card);
      el('figcaption','',old?'Янтарные стрелки: скорость, использованная старой моделью, в точке проекции. Один Slot мог соответствовать разным образам.':'Бирюзовые стрелки: скорости в мире W, до параллакса. Штрих от одной частицы, без соединения при смене ID.',card);
      return {c,info,dim:null};
    });
    const inspect=el('p','sl-readout','Нажмите на снежинку: экранная точка отмечена кольцом, мировая W (если есть) — квадратом.',root);
    inspect.setAttribute('aria-live','polite');
    const formula=el('section','sl-card sl-coordinate',null,root);
    el('div','sl-eyebrow','02 / КООРДИНАТЫ И ПРИЧИНА',formula);el('h2','','Мировая траектория ≠ точка на экране',formula);
    const flow=el('div','sl-flow',null,formula);
    for(const [name,math] of [['1. Абсолютный мир','W [м], +Y вверх'],['2. Начало системы','local = W − O'],['3. Оптическая глубина','relative = (W − C) · k'],['4. Вьюпорт','px = cx + Sx·rel.x; py = cy − Sy·rel.y']]) {
      const cell=el('div','',null,flow);el('b','',name,cell);el('code','',math,cell);
    }
    const formulaState=el('div','sl-readout','',formula);
    const notes=el('details','',null,formula);el('summary','','Формулы из исходников и граница модели',notes);
    const d=el('div','sl-detail',null,notes);
    el('p','sl-text','До: rel = centeredWrap(u·L + k·(travel − C + offset + prediction·v), L); ось Y дополнительно учитывает оседание. Вихрь выбирается в C + rel, а банк масштаба выбирает активные ранги. Старый wrap уже использовал x − floor(x/L + 0,5)·L. В коде нет сброса времени при движении камеры и не используется ошибочный остаток для отрицательных координат.',d);
    el('p','sl-text','После: физическая метка = (rank, signed image X, signed image Y); родительский набор масштабирования — подмножество дочернего. x += target·dt + (v − target)·τ·(1 − e^(−dt/τ)); мировая история не сворачивается. Periodic phase = mod((W − travel·0,72)·0,5, 256). Смена начала передаёт новый абсолютный O и не меняет мировую историю. Только Collect применяет k = 0,63 / 1 / 1,27.',d);
    const snowFile=Array.isArray(manifest?.files)?manifest.files.find(x=>x.path==='Source/Shared/Weather/SnowVolume.cs'):null;
    el('p','sl-note',`Код: Source/Shared/Weather/SnowVolume.cs → Band, Plane, Integrate, Displacement, Collect.${snowFile?' Запись в полном реестре: '+num(snowFile.additions,0)+' добавлений / '+num(snowFile.deletions,0)+' удалений.':''} Старый blob 1e13642fd281, новый 084393d3e8d4; старый файл одинаков в main и 15949e4.`,d);
    el('p','sl-note','Перенос свободного потока: Advance/Collect с WeatherAirflow = null и Present(0); арифметика float/double и seeded curl перенесены, возможны единицы младшего разряда MathF/JS. Канвас, квадратная кабина, скалярная маска, луч, подсказки и цвета схематичны. MAC-решатель, реальные поверхности, снег с массой, интерполированный DrawFrame, поворот камеры и фактический GPU-проход не запускаются. Игра проверяет проницаемость и в W, и в проекции; стенд иллюстрирует именно это различие.',d);
    const chartDraw=charts(root,m);
    const probe=el('section','sl-card sl-data',null,root);el('div','sl-eyebrow','04 / ПЕРЕЗАПУСК В БРАУЗЕРЕ',probe);
    el('h2','','Повторить контрпример независимо от текущей сцены',probe);
    el('p','sl-text','Два свежих экземпляра каждого ядра, seed 73, 60 тиков, ветер (17; −0,4) м/с, порывы 0,68. В контрольном прогоне упрощённые кабина и фара не участвуют.',probe);
    const probeResult=el('div','sl-probe-result',null,probe);
    const probeBtn=button(probe,'Прогнать 60 тиков и сравнить с C#',()=>{
      probeBtn.disabled=true;probeResult.textContent='Расчёт портированных ядер…';
      window.setTimeout(()=>{
        if(ended)return;
        try {
          const rows=replay();probeResult.replaceChildren();compareTable(probeResult,rows[0],rows[1],'Контрольный браузерный повтор',true);
          const worst=Math.max(...rows[0].map((r,i)=>{
            const p=m.oldRows.find(x=>x.layer===layerOrder[i]);return Math.abs(r.max-(p?.projected_max_m??p?.max_position_m));
          }));
          if(Number.isFinite(worst)) {
            const oldOk=worst<=1e-6&&rows[0].every(r=>r.common===m.oldRows.find(x=>x.layer===r.layer)?.common);
            const afterOk=m.newRows.length!==3?null:rows[1].every(r=>{
              const ref=m.newRows.find(x=>x.layer===r.layer);return r.common===ref?.common&&Math.abs(r.max-ref.projected_max_m)<=1e-6&&Math.abs(r.world-ref.physical_max_m)<=1e-8;
            });
            const details=afterOk===true?' После: все 3 числа общих ID, Δ экрана и Δ мира совпали.':afterOk===null?' C# «после» не приложен.':' C# «после» не совпало.';
            el('p',oldOk&&afterOk!==false?'sl-note sl-good':'sl-note sl-warm',oldOk?`До: числа общих Slot совпали; наибольшая разность с C# ${worst.toExponential(2)} м.${details}`:'Старые значения не совпали с приложенными C# данными; проверьте версии источников.',probeResult);
          } else el('p','sl-note','Стендовые данные к этой копии не приложены. Выше только вычисление в браузере.',probeResult);
        } finally { probeBtn.disabled=false; }
      },20);
    });probeBtn.dataset.snowAction='replay';

    function updatePause(){pause.textContent=s.paused?'Пуск':'Пауза';pause.setAttribute('aria-pressed',String(s.paused));last=0;accum=0;}
    function rebuild() {
      const halfW=f(15/s.zoom),halfH=f(10/s.zoom),view=rect(s.cx,s.cy,s.ox,s.oy,halfW,halfH);
      frame={view,ox:s.ox,oy:s.oy};return view;
    }
    function advance() {
      const nextX=s.cx+s.vx*step,nextY=s.cy+s.vy*step;
      // Entire interactive range is far below the safe double/BigInt labels.
      s.cx=clamp(nextX,-1000000,1000000);s.cy=clamp(nextY,-1000000,1000000);
      const r=rebuild(), gusting=weather(s.gust,s.reverse);
      for(const v of volumes)v.advance(r,gusting);
      tick++;
    }
    function sample() {
      const r=rebuild(), exp=s.cabin==='off'?null:(x,y,old)=>cabinMask(x,y,s.cabin,old);
      for(let i=0;i<2;i++) {
        const s0=rendered[i],next=volumes[i].collect(r,s.ox,s.oy,exp);prevCount[i]=s0?.length||0;
        change[i]=correspondence(s0,next,i===0);rendered[i]=next;
      }
    }
    function paint(label) {
      if(!frame||!rendered[0])return;
      const cam='C='+point(frame.ox+frame.view.cx,frame.oy+frame.view.cy),o='O='+point(s.ox,s.oy);
      const local='C−O='+point(frame.view.cx,frame.view.cy);
      timing.textContent=`Тик ${num(tick,0)} · ${num(volumes[1].age,3)} с · ${cam} м · ${o} м · ${s.paused?'пауза':'1/60 с, Canvas до 60 кадр/с'}`;
      formulaState.textContent=`${cam} м → ${local} м → масштаб ${num(s.zoom,2)}× → −Y только на Canvas`;
      if(label)event.textContent=label;
      keys.negativeX.checked=s.cx<0;keys.negativeY.checked=s.cy<0;
      views.forEach((v,i)=>{
        const arr=rendered[i],p=pinned[i]===null?null:arr.find(p=>p.id===pinned[i]);
        const comm=change[i]||{},opt=i===0?'Slot':'ID';
        const dx=comm.delta==null?'нет пар':num(comm.delta,6)+' м';
        v.dim=drawScene(v.c,s,frame,i===0,arr,p);
        v.info.textContent=`${arr.length} видимых · ${opt} общих ${comm.common||0}/${Math.min(prevCount[i],arr.length)} · +${comm.incoming||0} / −${comm.outgoing||0} · Δ${i===0?'проекция':'W'} ${dx}`;
      });
    }
    function manual(label,recollect=true) {
      if(recollect||!rendered[0])sample();paint(label);ensure();
    }
    function loop(now) {
      raf=0;
      if(ended||!visible||document.hidden||s.paused)return;
      if(last===0)last=now;
      accum+=Math.min(.066,Math.max(0,(now-last)/1000));last=now;
      if(accum>=step) {
        while(accum>=step){advance();accum-=step;}
        sample();paint();
      }
      ensure();
    }
    function ensure() {if(!raf&&!ended&&visible&&!document.hidden&&!s.paused)raf=window.requestAnimationFrame(loop);}
    for(let i=0;i<2;i++) views[i].c.addEventListener('click',e=>{
      const v=views[i];if(!v.dim)return;const rect=v.c.getBoundingClientRect();let best=100,picked;
      for(const p of rendered[i]) {
        const dx=v.dim.X(p.qx)-(e.clientX-rect.left),dy=v.dim.Y(p.qy)-(e.clientY-rect.top),d2=dx*dx+dy*dy;
        if(d2<best){best=d2;picked=p;}
      }
      if(!picked){pinned[i]=null;inspect.textContent='Рядом нет видимой частицы. Увеличьте масштаб или остановите вид.';paint();return;}
      pinned[i]=picked.id;
      inspect.textContent=i===0?`Slot ${picked.slot} · проекция ${point(picked.qx,picked.qy)} м · физический ID в «до» отсутствует.`:
        `ID ${picked.id.toString()} · W ${point(picked.wx,picked.wy)} м · v ${point(picked.vx,picked.vy)} м/с · проекция ${point(picked.qx,picked.qy)} м.`;
      paint();
    });
    updatePause();advance();sample();paint('Сцена готова: обе панели используют одинаковые камеру и ветер.');chartDraw();
    const intersection='IntersectionObserver' in window?new IntersectionObserver(entries=>{
      visible=entries.some(e=>e.isIntersecting); if(!visible){if(raf)window.cancelAnimationFrame(raf);raf=0;last=0;accum=0;}else{paint();ensure();}
    }):null;
    intersection?.observe(panes);
    const resize=()=>{if(!ended){paint();chartDraw();}};
    const resizer='ResizeObserver' in window?new ResizeObserver(resize):null;
    if(resizer)resizer.observe(container);else window.addEventListener('resize',resize);
    const visibility=()=>{if(document.hidden){if(raf)window.cancelAnimationFrame(raf);raf=0;last=0;accum=0;}else ensure();};
    document.addEventListener('visibilitychange',visibility);
    const tab=()=>{if(container.clientWidth){resize();ensure();}};window.addEventListener('vostok:tabchange',tab);
    ensure();
    const destroy=()=>{
      ended=true;if(raf)window.cancelAnimationFrame(raf);intersection?.disconnect();resizer?.disconnect();
      document.removeEventListener('visibilitychange',visibility);window.removeEventListener('resize',resize);window.removeEventListener('vostok:tabchange',tab);mounted.delete(container);
    };
    mounted.set(container,destroy);return destroy;
  };
})();
