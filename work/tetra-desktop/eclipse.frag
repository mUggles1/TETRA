#version 300 es
precision highp float;
uniform sampler2D atlas;
uniform vec2 resolution;
uniform float time;
out vec4 pixel;

mat2 turn(float a) {
    float c=cos(a), s=sin(a);
    return mat2(c,s,-s,c);
}

float noise(vec2 p) {
    return textureLod(atlas,(p+.5)/512.,0.).r;
}

float clouds(vec2 p) {
    float n=0., a=.51;
    for (int i=0; i<7; i++) {
        n+=a*noise(p);
        p=mat2(1.64,1.23,-1.23,1.64)*p+17.32;
        a*=.5;
    }
    return n;
}

float hash(vec2 p) {
    vec3 q=fract(p.xyx*vec3(.1031,.1030,.0973));
    q+=dot(q,q.yzx+33.33);
    return fract((q.x+q.y)*q.z);
}

vec3 starfield(vec2 uv,float scale,float intensity) {
    vec2 p=uv*scale, cell=floor(p);
    vec3 rnd=textureLod(atlas,(cell+.5)/512.,0.).rgb;
    vec2 d=(fract(p)-.12-.76*rnd.xy)/scale;
    float r=length(d);
    float power=pow(rnd.z,12.);
    float width=max(.00023,.38/resolution.y)+power*.00042;
    vec3 tint=mix(vec3(.46,.64,1.),vec3(1.,.78,.56),rnd.x);
    float light=exp(-r*r/(width*width))+.055*exp(-r*320.);
    return tint*light*intensity*power;
}

// Dust lanes and a broken emission front, fixed in distant sky coordinates.
vec3 sky(vec2 uv) {
    vec2 q=turn(-.43)*uv;
    vec2 st=q*vec2(2.6,5.3)+vec2(53.5,30.6);
    float warp=clouds(st);
    float fine=clouds(st*3.2+warp*4.);
    float density=clouds(st*7.+fine*2.+warp*6.);
    float band=exp(-abs(q.y+.028+(warp-.5)*.45)*7.);
    float dust=smoothstep(.32,.69,density+.48*(warp-.5));
    vec3 nebula=mix(vec3(.051,.12,.27),vec3(.32,.126,.063),smoothstep(-.15,.68,q.x));
    float wisps=clouds(st*25.+density*4.);
    vec3 radiance=nebula*band*(.072+1.92*fine*fine)*(.06+dust*dust)*(.25+1.55*wisps*wisps);
    radiance+=vec3(.008,.006,.026)*smoothstep(.39,.74,warp);
    radiance+=starfield(uv,128.,.37)+starfield(uv*1.04+5.,53.,1.42)+starfield(uv+3.,18.,3.5);
    return radiance;
}

vec3 surface(vec2 v, float z, vec3 light, float reveal) {
    vec3 n=vec3(v,z);
    vec2 tex=vec2(atan(n.x,n.z),asin(clamp(n.y,-1.,1.)));
    tex=turn(.39)*tex+vec2(time*.013,0.);
    float wide=clouds(tex*vec2(3.8,6.)+20.);
    vec2 swirl=tex*vec2(12.,21.)+wide*5.;
    float vapor=clouds(swirl);
    float storm=clouds(swirl*3.8+vapor*7.);
    float haze=smoothstep(.38,.72,storm+.5*(vapor-.46));
    float ridges=clouds(swirl*12.+storm*4.);
    float terminator=dot(n,light);
    float sun=max(0.,terminator+.07*(ridges-.5));
    float rim=pow(1.-z,4.);
    vec3 color=vec3(.002,.003,.009)+vec3(.015,.024,.057)*(wide*.52+haze*.5)*(.12+.88*rim);
    color+=vec3(.036,.095,.25)*rim*(.3+.7*wide);
    vec3 cloudTint=mix(vec3(.045,.11,.23),vec3(.72,.78,.91),haze*(.25+1.25*ridges));
    color+=cloudTint*sun*mix(2.7,1.3,reveal);
    color+=vec3(.16,.34,.70)*smoothstep(-.19,.55,terminator)*(.11+.52*rim);
    float cities=pow(smoothstep(.44,.74,ridges),4.)*smoothstep(.5,.68,vapor);
    cities*=pow(noise(tex*830.),5.)*smoothstep(.18,.66,z);
    color+=vec3(1.,.44,.11)*cities*.62;
    return color;
}

// Project the ring plane back into world coordinates. A positive y is the
// far side, so its light must be occulted by the sphere.
vec3 rings(vec3 scene,vec2 p,float radius,float tilt,float sphereMask,vec2 sun) {
    vec2 plane=turn(-tilt)*p/radius;
    float opening=.23+.041*sin(time*.62);
    vec2 polar=vec2(plane.x,plane.y/opening);
    float r=length(polar);
    float visible=1.-sphereMask*step(0.,plane.y);
    if (r<1.18 || r>2.98 || visible<.001) return scene;
    float w=max(.00025,1./(resolution.y*radius*opening));
    float bands=noise(vec2(28.*r,9.));
    float strands=noise(vec2(176.*r,22.));
    float grit=noise(vec2(489.*r,14.));
    float grain=textureLod(atlas,(polar*vec2(630.,350.)+time*.22)/512.,clamp(log2(175.*w),0.,1.6)).r;
    float belt=smoothstep(1.25,1.63,r)*(1.-smoothstep(1.75,2.62,r));
    belt*=.12+.88*smoothstep(0.,.029,abs(r-1.888)-.028);
    belt*=.14+.86*smoothstep(0.,.018,abs(r-1.544)-.013);
    float strength=belt*(.05+.6*bands*bands+.18*strands+.095*grit);
    strength+=.10*exp(-abs(r-2.42)*27.)+.047*exp(-abs(r-2.65)*31.);
    strength+=.15*exp(-abs(r-1.365)*115.);
    strength*=.27+1.42*grain;
    float scatter=1./(.15+length(p-sun)*2.);
    vec3 ice=mix(vec3(.25,.42,.76),vec3(1.,.72,.48),smoothstep(-.74,1.2,plane.x));
    float shadow=mix(.08,1.,smoothstep(.54,1.18,abs(plane.x)+.18*plane.y));
    float opacity=visible*min(.74,strength*.82);
    vec3 lit=ice*shadow*scatter*(.57+2.7*pow(strands,4.)+2.5*pow(grain,9.));
    float track=abs(r-1.946);
    lit+=ice*shadow*exp(-track/max(w*.42,.002))*.52;
    return scene*(1.-opacity*.78)+opacity*lit;
}

vec3 lens(vec2 p,vec2 source,float intensity) {
    vec2 d=p-source;
    float r=length(d);
    vec3 hot=vec3(1.,.79,.58), cool=vec3(.24,.47,1.);
    vec3 f=hot*(6.0*exp(-r*100.)+.42*exp(-r*18.));
    f+=cool*(.0038/(r+.018)+.19*exp(-r*6.));
    float h=abs(d.y);
    f+=mix(cool,hot,exp(-r*9.))*(1.6*exp(-h*1080.)+.14*exp(-h*146.))*exp(-abs(d.x)*6.);
    f+=vec3(.22,.35,1.)*.028*exp(-abs(h-.003)*800.)*exp(-abs(d.x)*2.3);
    float a=atan(d.y,d.x);
    f+=hot*exp(-r*45.)*pow(abs(cos(7.*a+.2)),36.)*1.22;
    vec2 ghost=p+source*.63;
    f+=vec3(.15,.24,.64)*(.028*exp(-abs(length(ghost)-.067)*118.)+.038*exp(-length(p+source*1.54)*17.));
    return f*intensity;
}

void main() {
    vec2 uv=(gl_FragCoord.xy-.5*resolution)/resolution.y;
    float t=time;
    float pull=smoothstep(.22,4.86,t);
    float settle=1.-pow(1.-pull,2.);
    float outZoom=smoothstep(5.57,7.15,t);
    float s=min(1.,resolution.x/resolution.y*.79);
    float radius=s*(.365+1.62*pow(1.-settle,2.2)-.023*smoothstep(3.4,6.7,t)+.40*outZoom*outZoom);
    float tilt=.14+.17*(1.-settle)+.016*t;
    vec2 dir=vec2(sin(.48-.89*settle-.015*t),cos(.48-.89*settle-.015*t));
    vec2 center=vec2(.02,0.)*(1.-settle)-dir*(radius-.108)*(1.-settle);
    vec2 p=uv-center;
    vec2 v=p/radius;
    float r=length(v);
    float dist=(r-1.)*radius;
    float feather=1.25/resolution.y;
    float solid=1.-smoothstep(-feather,feather,dist);
    float emergence=smoothstep(.25,1.83,t);
    float intensity=emergence*(1.-.86*smoothstep(2.1,4.7,t));
    vec2 source=center+dir*(radius+mix(-.056,.013,emergence));
    float lightAngle=max(0.,dot(v/max(.0001,r),dir));
    vec3 scene=vec3(.00085,.00135,.0045);
    if (dist > -feather) {
        vec2 drift=uv*(.78+.22*settle)+vec2(.006*t,-.004*t);
        scene+=sky(drift);
    }
    if (solid>0.) {
        vec3 light=normalize(vec3(dir,mix(-.89,-2.45,settle)));
        scene=mix(scene,surface(v,sqrt(max(0.,1.-r*r)),light,settle),solid);
    }
    vec3 air=mix(vec3(.085,.24,1.),vec3(.47,.73,1.),lightAngle);
    float edge=exp(-abs(dist)*550.);
    float corona=exp(-abs(dist)*86.)+.24*exp(-abs(dist)*18.);
    scene+=air*(.13+pow(lightAngle,3.)*1.25)*(edge*1.17+corona*.48);
    scene+=vec3(.94,.47,.23)*pow(max(0.,-v.y/max(r,.001)),6.)*(edge+.20*corona)*.38;
    scene=rings(scene,p,radius,tilt,solid,source);
    scene+=lens(uv,source,intensity);
    scene*=1.-.58*smoothstep(.4,1.2,length(uv));
    scene*=mix(.012,1.,smoothstep(.07,1.57,t));
    scene*=1.-.58*smoothstep(2.8,4.1,t)*(1.-smoothstep(.13,.37,length(uv)));
    vec3 film=scene*(2.51*scene+.03)/(scene*(2.43*scene+.59)+.14);
    film=pow(clamp(film,0.,1.),vec3(.4545));
    film+=(hash(gl_FragCoord.xy+floor(time*24.))-.5)*.016;
    pixel=vec4(film,1.);
}
