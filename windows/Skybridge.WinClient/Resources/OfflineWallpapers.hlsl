// Built-in Dashboard themes. Coordinates, radii and velocities are in Mac points / Windows DIPs.
// The weather provider is not a clock. The window passes elapsed visible animation time.
cbuffer Scene : register(b0)
{
    float2 points;
    float2 texels;           // dimensions of the low-frequency paint and convolution targets
    float seconds;
    uint theme;
    uint layer;
    float blurRadius;
    uint darkAppearance;
};
Texture2D paint : register(t0);
SamplerState linearClamp : register(s0);
struct Full { float4 position : SV_POSITION; float2 uv : TEXCOORD0; };

// SwiftUI resolves standard colors in sRGB, then composites these Canvas layers in
// extended Display P3. Screen blending encoded sRGB directly loses red in blue/cyan glows.
float3 toLinear(float3 v) { return lerp(v/12.92, pow(saturate((v+.055)/1.055),2.4), step(.04045,v)); }
float3 fromLinear(float3 v) { return lerp(12.92*v, 1.055*pow(max(0,v),1/2.4)-.055, step(.0031308,v)); }
float3 canvasColor(float3 srgb)
{
    float3 v=toLinear(srgb);
    return fromLinear(float3(dot(v,float3(.822462,.177538,0)),dot(v,float3(.033194,.966806,0)),
        dot(v,float3(.017083,.072397,.910520))));
}

float3 systemSRGB(uint index)
{
    // sRGB values resolved from the corresponding SwiftUI Color in each appearance.
    if (index == 0) return (darkAppearance != 0 ? float3(48,209,88) : float3(52,199,89))/255;
    if (index == 1) return (darkAppearance != 0 ? float3(219,52,242) : float3(203,48,224))/255;
    if (index == 2) return (darkAppearance != 0 ? float3(60,211,254) : float3(0,192,232))/255;
    if (index == 3) return (darkAppearance != 0 ? float3(0,145,255) : float3(0,136,255))/255;
    return (darkAppearance != 0 ? float3(109,124,255) : float3(97,85,245))/255;
}

float3 systemInk(uint index) { return canvasColor(systemSRGB(index)); }

// The two 32-bit limbs implement Swift's wrapping UInt64 LCG, including the carry from +1.
uint highProduct(uint a, uint b)
{
    uint al = a & 65535, bl = b & 65535, ah = a >> 16, bh = b >> 16;
    uint m = ah * bl + ((al * bl) >> 16);
    return ah * bh + (m >> 16) + (((m & 65535) + al * bh) >> 16);
}
float nextRandom(inout uint2 state)
{
    const uint lo = 0x4c957f2d, hi = 0x5851f42d;
    uint low = state.x * lo + 1;
    uint high = state.y * lo + state.x * hi + highProduct(state.x,lo) + (low == 0 ? 1u : 0u);
    state = uint2(low,high);
    return high * 2.3283064365386963e-10 + low * 5.421010862427522e-20;
}
float3 fourStops(float t, float3 a, float3 b, float3 c, float3 d)
{
    a=canvasColor(a); b=canvasColor(b); c=canvasColor(c); d=canvasColor(d);
    t = saturate(t) * 3;
    return t < 1 ? lerp(a,b,t) : (t < 2 ? lerp(b,c,t-1) : lerp(c,d,t-2));
}
float4 WallpaperBasePS(Full f) : SV_TARGET
{
    float y=f.uv.y;
    if (theme==1) return float4(fourStops(y,float3(.01,.01,.08),float3(.03,.03,.15),float3(.08,.06,.25),float3(.12,.10,.30)),1);
    if (theme==2) {
        float diagonal=dot(f.uv*points,points)/dot(points,points);
        return float4(fourStops(diagonal,float3(.02,.02,.10),float3(.05,.02,.15),float3(.08,.05,.20),float3(.03,.03,.12)),1);
    }
    if (theme==3) return float4(y<.5 ? lerp(canvasColor(float3(.05,.10,.18)),canvasColor(float3(.08,.16,.24)),2*y)
                                        : lerp(canvasColor(float3(.08,.16,.24)),canvasColor(float3(.12,.20,.28)),2*y-1),1);
    return float4(canvasColor(float3(.05,.08,.15)),1);
}
float ellipse(float2 samplePos, float2 center, float2 radius)
{
    return dot((samplePos-center)/radius,(samplePos-center)/radius)<=1 ? 1 : 0;
}
float4 galaxy(float2 p)
{
    float2 v=p-points*.5;
    const float c=.906307787, s=.422618262;
    float2 q=float2(c*v.x-s*v.y,s*v.x+c*v.y)+points*.5;
    float r=saturate(length(q-points*.5)/(points.x*.8));
    float3 ink=lerp(canvasColor(float3(.3,.1,.5)),canvasColor(float3(.1,.1,.4)),saturate(r*2));
    float a=(.3+.1*sin(seconds*.3))*(1-saturate(2*r-1))*ellipse(q,points*float2(.5,.7),points*float2(.7,.4));
    return float4(ink*a,a);
}
float4 nebula(float2 p)
{
    static const float4 night[4]={float4(.2,.3,.4,.05),float4(.8,.7,.5,.04),float4(.5,.5,.3,.06),float4(.1,.8,.4,.03)};
    static const float4 deep[4]={float4(.3,.4,.6,.03),float4(.7,.6,.7,.02),float4(.5,.2,.5,.04),float4(.2,.8,.5,.02)};
    static const float3 deepInks[4]={float3(.2,0,.4),float3(0,.2,.5),float3(0,.3,.3),float3(.3,0,.2)};
    float4 sum=0;
    [unroll] for (int i=0;i<4;i++) {
        float4 b=theme==1?night[i]:deep[i];
        float angle=seconds*b.w*(theme==1?1:.5)+2*i;
        float2 pos=b.xy+float2(sin(angle),cos(angle*(theme==1?.7:.8)))*(theme==1?.1:.15);
        float a=ellipse(p,pos*points,points.x*b.z*.5)*( (theme==1?.3:.4)+.2*sin(seconds*.5+i));
        float3 ink=theme==1?systemSRGB(i==0?1:i==1?3:i==2?2:4):deepInks[i];
        sum+=float4(ink*a,a);
    }
    // The premultiplied additive draws happen inside a non-linear sRGB Canvas.
    // Color-convert the composited surface once, before SwiftUI-style blur and screen blending.
    sum=saturate(sum);
    if (sum.a==0) return 0;
    return float4(canvasColor(saturate(sum.rgb/sum.a))*sum.a,sum.a);
}
float4 fluid(float2 p)
{
    static const float4 blob[4]={float4(123.4,567.8,.8,.2),float4(234.5,678.9,.7,.15),float4(345.6,789,.6,.25),float4(456.7,890.1,.5,.18)};
    static const float3 ink[4]={float3(.1,.3,.8),float3(.4,.1,.7),float3(.1,.5,.6),float3(.8,.2,.5)};
    float4 outColor=0;
    [unroll] for (int i=0;i<4;i++){
        float4 b=blob[i];
        float2 center=(.5+.4*float2(sin(seconds*b.w+b.x),cos(seconds*b.w*.8+b.y)))*points;
        float coverage=ellipse(p,center,.5*min(points.x,points.y)*b.z);
        outColor=lerp(outColor,float4(ink[i],1),coverage);
    }
    return outColor;
}
float auroraWave(float x,float base,float amplitude,float freq,float t,float seed)
{
    float angle=x*freq;
    return base+amplitude*sin(x/points.x*3.14159265)*
        (sin(angle+t+seed)+.4*sin(2.5*angle+1.5*t+seed*2)+.2*sin(.5*angle+.2*t));
}
float4 curtain(float2 p)
{
    static const float4 params[3]={float4(.3,180,.002,.5),float4(.45,140,.003,.3),float4(.2,100,.0015,.2)};
    float4 k=params[layer];
    float base=points.y*k.x, top=base-k.y, t=seconds*k.w*2/3;
    float x0=floor(p.x/10)*10;
    float h=lerp(auroraWave(x0,base,k.y,k.z,t,layer+1),auroraWave(x0+10,base,k.y,k.z,t,layer+1),frac(p.x/10));
    float y=saturate((p.y-top)/(points.y-top));
    float a=(p.y>=h) ? (y<.2 ? 4*y : (y<.6 ? lerp(.8,.3,(y-.2)/.4) : .75*(1-y))) : 0;
    uint2 state=uint2(layer+1+(uint)seconds,0);
    [unroll] for(int i=0;i<5;i++){
        float x=nextRandom(state)*points.x;
        float w=20+40*nextRandom(state);
        float strength=.1+.2*nextRandom(state);
        float beam=strength*saturate(1-abs(2*(p.y-top)/(k.y+points.y*.4)-1))*
            ellipse(p,float2(x+w*.5,top+points.y*.3),float2(w*.5,points.y*.3));
        a=beam+a*(1-beam);
    }
    return float4(systemInk(layer)*a,a);
}
float4 WallpaperPaintPS(Full f) : SV_TARGET
{
    float2 p=f.uv*points;
    if (theme==1 && layer==0) return galaxy(p);
    if (theme<3) return nebula(p);
    if (theme==3) return curtain(p);
    return fluid(p);
}
// Separably filter the composed transparent Canvas. Texels beyond the Canvas are transparent;
// sampling with edge clamping here would extend partially visible nebulae across the border.
float4 convolve(float2 uv,float2 axis)
{
    float stepPoints=dot(points/texels,axis);
    float sigma=max(.01,blurRadius/stepPoints);
    int extent=(int)ceil(3.5*sigma);
    float4 sum=0; float total=0;
    [loop] for(int i=-extent;i<=extent;i++) {
        float scaled=i/sigma;
        float weight=exp(-.5*scaled*scaled);
        float2 at=uv+axis*(i/texels);
        if(all(at>=0) && all(at<=1)) sum+=weight*paint.SampleLevel(linearClamp,at,0);
        total+=weight;
    }
    return sum/total;
}
float4 WallpaperBlurXPS(Full f) : SV_TARGET { return convolve(f.uv,float2(1,0)); }
float4 WallpaperBlurYPS(Full f) : SV_TARGET { return convolve(f.uv,float2(0,1)); }
float4 WallpaperCompositePS(Full f) : SV_TARGET
{
    float opacity=theme==1 ? (layer==0?.4:.5) : theme==2 ? .7 : theme==3 ? (layer==0?.7:layer==1?.5:.4) : .8;
    float4 c=paint.SampleLevel(linearClamp,f.uv,0);
    if (theme==4 && c.a>0) c.rgb=canvasColor(saturate(c.rgb/c.a))*c.a;
    return c*opacity;
}
struct Star { float4 pos:SV_POSITION; float2 offset:TEXCOORD0; nointerpolation float radius:TEXCOORD1; nointerpolation float4 ink:COLOR0; };
Star WallpaperStarVS(uint vertex:SV_VertexID,uint instance:SV_InstanceID)
{
    uint2 rng=uint2(theme==2?instance:instance*100,0);
    float x=nextRandom(rng)*points.x;
    float y=nextRandom(rng)*points.y;
    float r=nextRandom(rng);
    float alpha, diameter, delta=0; float3 ink=float3(1,1,1);
    if(theme==1){
        diameter=(.7+.6*r)*(layer==0?.8:layer==1?1.5:2.8);
        delta=seconds*(layer==0?.3:layer==1?.8:1.2)*5*(.8+.4*nextRandom(rng));
        float frequency=(.5+nextRandom(rng))*(layer==0?.8:layer==1?1.5:2.5);
        float phase=nextRandom(rng)*6.2831853;
        alpha=(.5+.5*sin(seconds*frequency+phase))*(layer==0?.6:layer==1?.8:1);
        float tint=nextRandom(rng);
        if(layer==0 || tint<.2) ink=systemInk(3);
        else if(tint<.4) ink=systemInk(1);
        if(layer!=0 && tint<.4) alpha*=.8;
    } else if(theme==2){
        diameter=(.5+r)*(layer==0?.8:layer==1?1.8:2.5);
        float intensity=.3+.7*nextRandom(rng);
        float frequency=1+4*nextRandom(rng);
        delta=seconds*(layer==0?.1:layer==1?.2:.4)*.5*50*(.8+.4*nextRandom(rng));
        alpha=intensity*(.7+.3*sin(seconds*frequency+instance))*(layer==0?.6:layer==1?.8:1);
    } else {
        diameter=1+r; y*=.6;
        float brightness=.3+.5*nextRandom(rng);
        float frequency=1+2*nextRandom(rng);
        alpha=.7*(brightness+.2*sin(seconds*frequency+instance));
    }
    float2 center=float2(frac((x+delta)/points.x)*points.x,y)+diameter*.5;
    static const float2 quad[6]={float2(-1,-1),float2(1,-1),float2(-1,1),float2(-1,1),float2(1,-1),float2(1,1)};
    Star s;
    s.radius=diameter*.5;
    s.offset=quad[vertex]*(s.radius+1);
    s.pos=float4(((center+s.offset)/points)*float2(2,-2)+float2(-1,1),0,1);
    s.ink=float4(ink,alpha);
    return s;
}
float4 WallpaperStarPS(Star s) : SV_TARGET
{
    // Four subpixel samples preserve coverage of the 0.56-point distant stars at 100% DPI.
    float2 dx=ddx(s.offset)*.25, dy=ddy(s.offset)*.25;
    float4 distances=float4(length(s.offset-dx-dy),length(s.offset+dx-dy),length(s.offset-dx+dy),length(s.offset+dx+dy));
    float a=s.ink.a*dot(1-step(s.radius,distances),.25);
    return float4(s.ink.rgb*a,a);
}
float4 WallpaperOverlayPS(Full f) : SV_TARGET
{
    float2 p=f.uv*points;
    float cycle=theme==1?7:6;
    // Swift remainder(dividingBy:) uses the nearest even integral quotient, not truncation.
    float phase=seconds-round(seconds/cycle)*cycle;
    if(phase>=.8 || (theme==2 && phase<=0)) return 0;
    float progress=phase/.8;
    uint2 state=uint2((uint)(seconds/cycle),0);
    float startX=nextRandom(state);
    float startY=nextRandom(state);
    float2 start=points*float2(theme==1?.4+.5*startX:.2+.6*startX,.5*startY);
    float theta=radians((theme==1?110:30)+(theme==1?50:30)*nextRandom(state));
    float travel=(theme==1?200:100)+200*nextRandom(state);
    float2 heading=float2(cos(theta),sin(theta));
    float2 head=start+heading*(travel*progress);
    float lengthTail=travel*(theme==1?.15:.1);
    float along=dot(head-p,heading);
    float aa=max(.01,max(fwidth(p.x),fwidth(p.y)));
    float across=abs(dot(p-head,float2(-heading.y,heading.x)));
    float stroke=saturate(((theme==1?1:.75)-across)/aa+.5)*saturate(along/aa+.5)*saturate((lengthTail-along)/aa+.5);
    float u=saturate(along/lengthTail);
    float4 color;
    if(theme==1){
        float4 blue=float4(systemInk(3)*.5,.5);
        color=(u<.4?lerp(float4(1,1,1,1),blue,u/.4):blue*(1-u)/.6)*stroke;
        float fade=saturate(1-progress);
        float halo=saturate((4-length(p-head))/aa+.5)*fade*.5;
        float dotAlpha=saturate((1.5-length(p-head))/aa+.5)*fade;
        color=halo+color*(1-halo);
        return dotAlpha+color*(1-dotAlpha);
    }
    float trail=stroke*(1-u)*saturate(1-progress);
    float core=saturate((1-length(p-head-1))/aa+.5)*saturate(1-progress);
    return core+trail*(1-core);
}
