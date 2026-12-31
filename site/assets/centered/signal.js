// 两条声带在三维空间内转向。同一套曲面用于实时渲染和低功耗设备的静态首帧。
(() => {
  'use strict';
  // 接口与着色器只维护一份，既能在独立线程渲染，也能用于本地静帧生成。
  function createRenderer() {
  const vertex = `#version 300 es
    precision highp float;
    layout(location=0) in vec2 uv;
    uniform vec4 knots[12];   // x / y / half width / roll
    uniform vec4 params;      // strand / unfolding / wave time / pulse
    uniform vec2 shape;       // aspect / portrait
    uniform vec2 drift;
    out vec2 st;
    out vec3 norm;
    out vec3 world;
    const float PI = 3.14159265;
    // Cubic B-spline sampling and a smooth local frame along the crest.
    vec3 surface(float u,float v) {
      float t=clamp(u*9.,0.,8.99999);
      int i=int(t)+1;
      t=fract(t);
      vec4 a=knots[i-1],b=knots[i],c=knots[i+1],d=knots[i+2];
      float z=1.-t;
      vec4 p=(z*z*z*a+(4.-6.*t*t+3.*t*t*t)*b+(1.+3.*t+3.*t*t-3.*t*t*t)*c+t*t*t*d)/6.;
      vec4 tangent=(-z*z*a+(3.*t*t-4.*t)*b+(1.+2.*t-3.*t*t)*c+t*t*d)*.5;
      float id=params.x, f=params.y, phase=params.z, energy=params.w;
      float portrait=shape.y;
      float side=mod(id,2.)<.5 ? 1.:-1.;
      float farBand=step(1.5,id);
      float x=p.x, y=p.y;
      float dist=abs(x-.5)*2.;
      float l=phase*1.6+side*x*10.+id*2.;
      float twist=sin(l)*energy;
      float wobble=cos(l*1.75)*energy;
      float bend=sin(l-1.2)*energy;
      
      // During the opener the strips converge at the brand mark, not at the text.
      float envelope=smoothstep(.02,mix(.64,.92,portrait),dist);
      float band=mix(.35,.48,farBand)+.11*sin(12.*x+id+phase*2.4);
      float aperture=.39+.012*side + envelope*(band-.39)*(1.-.49*portrait)-.052*portrait;
      float padding=.073*(1.-smoothstep(.31,.73,dist));
      float yr=mix(y+padding,.525+(y-.51)*.486,portrait);
      float yn=mix(aperture,yr,f);
      float k=mix(envelope*.91,1.,f);
      float width=p.z*k*mix(1.,.57,portrait)*mix(.74,1.,f)*(1.+wobble*.086);
      // 弯折处让蓝、青两个面依次翻转，避免两道深色波峰叠在同一行文字后面。
      float turn=(x-.456)*6.;
      float roll=p.w - .51*f*exp(-turn*turn)*(1.-farBand) + twist*.28+drift.x*.18+drift.y*.1;
      // Twist a gently fluted cross-section around a curved axis.
      float tilt=atan(tangent.y,tangent.x*1.64);
      float angle=mix(tilt*.11,tilt*.40,f)*mix(1.,.42,portrait);
      float fluting=sin(v*5.3+u*11.+id)*.033 + .13*(v*v-.42);
      float broad=(v*cos(roll)-fluting*sin(roll))*width;
      float deep=(v*sin(roll)+fluting*cos(roll))*width;
      float ax=x-sin(angle)*broad/1.64;
      float ay=yn+cos(angle)*broad+k*(bend*.049*(1.-.62*portrait*(1.-f)) + .011*drift.y);
      float az=deep+.066*sin(u*13.+id)+side*.025-.38*farBand;
      ax+=k*(.009*drift.x+.008*twist)*(1.-.42*farBand);
      ay+= (1.-f)*.028*sin(phase*2.8+x*23.)*envelope;
      return vec3((ax-.5)*1.64, .5-ay, az);
    }
    void main(){
      float u=uv.x,v=uv.y;
      vec3 p=surface(u,v);
      vec3 along=surface(u+.00035,v)-surface(u-.00035,v);
      vec3 across=surface(u,v+.0015)-p;
      norm=normalize(cross(across,along));
      world=p;
      st=uv;
      // 声波穿过标题中心。两种幅面只调节曲率，使用相同的材质。
      float edgeX=.5-abs(p.x/1.64);
      float center=smoothstep(.090,.348,edgeX);
      float y=.5-p.y;
      float desktop=.50+(y-.51)*.90-center*.114;
      float phone=.5+(y-.50)*1.14-center*.062;
      float landing=mix(desktop,phone,shape.y);
      float py=.5-mix(y,landing,smoothstep(.0,1.,params.y));
      gl_Position=vec4(p.x*2./1.64,py*2.,-p.z,1.);
    }`;
  const fragment = `#version 300 es
    precision highp float;
    in vec2 st;
    in vec3 norm;
    in vec3 world;
    uniform vec4 params;
    uniform vec3 base;
    uniform vec3 glow;
    uniform vec3 rim;
    uniform vec3 night;
    uniform float daylight;
    uniform vec2 shape;
    out vec4 pixel;
    float bell(float f, float w) {
      float k=f/w;
      return 1./(1.+k*k);
    }
    void main(){
      float u=st.x, v=st.y;
      float id=params.x, farBand=step(1.5,id);
      float t=params.z;
      float x=world.x/1.64+.5;
      vec3 n=normalize(norm);
      n*=n.z<0.?-1.:1.;
      vec3 eye=normalize(vec3(-world.x*.38,-world.y*.4,1.));
      vec3 r=reflect(-eye,n);
      float grazing=pow(1.-clamp(abs(dot(eye,n)),0.,1.),2.2);
      float side=(mod(id,2.)<.5) ? 1.:-1.;
      // Directional studio reflections. Vary the tint and brightness across each fold.
      float a=dot(r,vec3(.26*side,.89,-.37))+.27*sin(13.*u+id)+.37*v;
      float b=dot(r,vec3(.41*side,-.29,.85))+.21*sin(25.*u+id)+.28*v;
      float edge=1.-abs(v);
      float k=sin(u*13.4+id*.72+v*1.8)*.5+.5;
      float front=.34+.66*smoothstep(-.95,.68,dot(n,vec3(.3*side,.77,.4)));
      float flow=.5+.5*sin(14.*u+v*2.75+1.7*id);
      float soft=bell(a+.14,.32)*.51 + bell(b-.12,.30)*.24;
      float lobe=bell(a+.08,.15)*.5 + bell(b-.26,.115)*.32;
      float highlight=bell(a-.08,.09)*.14 + bell(b+.32,.19)*.1;
      float trans=pow(max(.0,1.-abs(.45*v+.41*sin(u*14.+id))),4.);
      vec3 body=mix(base,glow,clamp(.62*k+.33*flow+.22*soft,0.,1.));
      vec3 col=body*(.15+.39*front+.33*trans+soft*.65);
      col+=glow*(lobe*.67+grazing*.15);
      col+=rim*(highlight+grazing*.45);
      // Etched fibres are band limited so a narrow/mobile view never flickers.
      float thread=v*22.+sin(u*13.+v*3.)*.84;
      float footprint=fwidth(thread);
      float lines=pow(.5+.5*cos(thread*6.2831853),3.)*(1.-smoothstep(.21,.74,footprint));
      col=mix(col,night,.19*farBand+.08);
      float noise=fract(sin(dot(gl_FragCoord.xy,vec2(12.9898,78.233)))*43758.5453);
      col+=lines*(rim*.23+glow*.235)*(.35+.65*abs(v));
      col+=.030*(noise-.5);
      col+=glow*.22*pow(.5+.5*cos(5.7*thread*6.2831853),4.)*(1.-smoothstep(.07,.18,footprint));
      float width=max(fwidth(v),.00001);
      float bevel=(1.-smoothstep(.0,max(.012,width*2.),edge));
      float stripe=bell(edge-.033,max(width,.0035))*.39+bell(edge-.054,max(width,.0017))*.18;
      col+=rim*(bevel*.68+stripe*.42+bell(edge,.074)*.14);
      float traveling=smoothstep(-.35,.98,cos(x*9.-t*4.+side*1.1));
      col+=glow*traveling*params.w*.16;
      col+=rim*bell(1.-traveling,.022)*.16*params.w;
      float openMask=1.-smoothstep(mix(-.059,-.114,shape.y),mix(.048,-.03,shape.y),-world.y);
      float clearText=smoothstep(mix(.217,.400,shape.y),mix(.35,.523,shape.y),abs(x-.5));
      float fade=mix(smoothstep(.035,.24,abs(x-.5))*mix(clearText,1.,openMask),1.,smoothstep(.5,.94,params.y));
      float grounding=smoothstep(.11,.44,-world.y);
      if(daylight>.5) {
        // 浅底下的蓝绿曲面接收白色环境光，边缘保留一条饱和的透射色。
        vec3 coat=mix(vec3(.68,.82,1.),vec3(.98,1.,1.),.65*front+.35*k);
        float reflectance=clamp(.058+.27*farBand+.15*flow+.07*lines+.11*soft,.0,.56);
        col=mix(col,coat,reflectance);
        col+=vec3(.12,.17,.19)*grazing;
      } else {
        col=mix(col,night,.70*grounding);
      }
      float along=mod(id,2.)<.5?x:1.-x;
      float dissolve=smoothstep(.47,.69,along);
      float alpha=mix(.98,.68,farBand)*fade*(1.-dissolve);
      // 用交叠保留声带的前后关系，不再按标题位置或曲面高度减淡。
      if(daylight>.5) alpha*=mix(.975,.94,farBand);
      if(alpha<.002) discard;
      pixel=vec4(col,alpha);
    }`;
  const paths = [
    [[-.28,.52,.3,.15],[-.126,.264,.18,.17],[.006,.362,.19,.2],[.137,.757,.178,-.98],[.244,.45,.158,-2.52],[.334,.54,.19,-3.32],[.473,.76,.16,-4.2],[.65,.66,.15,-3.1],[.79,.74,.125,-2.4],[.936,.67,.106,-.98],[1.13,.39,.15,.12],[1.31,.31,.2,.2]],
    [[-.26,.96,.15,.63],[-.12,.78,.17,.56],[.05,.79,.125,.38],[.194,.62,.139,-.97],[.316,.75,.159,-2.76],[.46,.82,.2,-2.54],[.65,.73,.16,-.93],[.745,.857,.169,.31],[.855,.459,.204,1.1],[1.,.271,.227,2.8],[1.123,.63,.2,3.95],[1.25,.61,.2,4.8]],
    [[-.28,.65,.18,.2],[-.12,.86,.195,.93],[.012,.744,.185,2.72],[.148,.263,.149,3.45],[.272,.58,.101,5.37],[.421,.76,.2,4.51],[.599,.687,.2,3.84],[.75,.603,.14,2.95],[.886,.813,.159,1.74],[.981,.686,.14,.77],[1.16,.67,.13,.18],[1.28,.32,.22,.1]],
    [[-.28,.69,.137,.32],[-.151,.65,.16,.12],[.038,.81,.104,-.38],[.168,.735,.15,-2.71],[.317,.69,.14,-3.69],[.426,.864,.18,-4.74],[.6,.717,.19,-4.27],[.736,.676,.16,-3.69],[.839,.22,.153,-2.68],[.961,.831,.19,-.55],[1.133,.73,.21,.63],[1.31,.462,.21,.53]]
  ];
  const palette = {
    classic:[['0315bd','258aff','82e5ff'],['00468d','15f9cf','abfff4'],['2c17aa','925dff','89abff'],['2114b5','3f66ff','73cdff']],
    'bolt-lake':[['0425bd','1785fe','8eefff'],['006588','00ebc0','adfff1'],['023695','10b5e4','60e3fc'],['003887','039bba','53ffe2']],
    blue:[['0925df','4982ff','c3f9ff'],['331398','a291ff','edd4ff'],['3619bb','796aff','86a8ff'],['12159d','445bfe','85a0ff']]
  };
  const rgb = s=>[0,2,4].map(i=>parseInt(s.slice(i,i+2),16)/255);
  function makeField(canvas, daylight = true, hardwareOnly = false) {
    const gl=canvas.getContext('webgl2',{alpha:true,premultipliedAlpha:true,antialias:true,depth:true,powerPreference:'low-power'});
    if (!gl) return null;
    const info=gl.getExtension('WEBGL_debug_renderer_info');
    const software=info && /SwiftShader|Software|llvmpipe|WARP|Basic Render/i.test(gl.getParameter(info.UNMASKED_RENDERER_WEBGL));
    if (hardwareOnly && software) return null;
    const shader=(type,src)=>{
      const s=gl.createShader(type);
      gl.shaderSource(s,src);gl.compileShader(s);
      return s;
    };
    const program=gl.createProgram();
    gl.attachShader(program,shader(gl.VERTEX_SHADER,vertex));
    gl.attachShader(program,shader(gl.FRAGMENT_SHADER,fragment));
    gl.linkProgram(program);
    if (!gl.getProgramParameter(program,gl.LINK_STATUS)) throw Error(gl.getProgramInfoLog(program));
    gl.useProgram(program);
    const uniforms={};
    ['knots','params','shape','drift','base','glow','rim','night','daylight'].forEach(k=>uniforms[k]=gl.getUniformLocation(program,k));
    const N=264, M=22;
    const coords=[], indices=[];
    for(let i=0;i<=N;i++) for(let j=0;j<=M;j++) {
      coords.push(i/N,2*j/M-1);
      if (i<N&&j<M) {
        const a=i*(M+1)+j,b=a+M+1;
        indices.push(a,b,a+1,a+1,b,b+1);
      }
    }
    gl.bindBuffer(gl.ARRAY_BUFFER,gl.createBuffer());
    gl.bufferData(gl.ARRAY_BUFFER,new Float32Array(coords),gl.STATIC_DRAW);
    gl.vertexAttribPointer(0,2,gl.FLOAT,false,0,0);
    gl.enableVertexAttribArray(0);
    gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER,gl.createBuffer());
    gl.bufferData(gl.ELEMENT_ARRAY_BUFFER,new Uint16Array(indices),gl.STATIC_DRAW);
    gl.enable(gl.DEPTH_TEST);gl.depthFunc(gl.LEQUAL);
    gl.enable(gl.BLEND);
    gl.blendFuncSeparate(gl.SRC_ALPHA,gl.ONE_MINUS_SRC_ALPHA,gl.ONE,gl.ONE_MINUS_SRC_ALPHA);
    gl.clearColor(0,0,0,0);
    gl.uniform3fv(uniforms.night,rgb('070d25'));
    gl.uniform1f(uniforms.daylight,daylight?1:0);
    const knots=paths.map(path=>new Float32Array(path.flat()));
    const tints=Object.fromEntries(Object.entries(palette).map(([id,colors])=>[id,colors.map(c=>c.map(rgb))]));
    return {
      software,
      draw({w,h,tone='classic',open=1,time=0,power=0,dx=0,dy=0,portrait=0}){
        if (gl.isContextLost()) return false;
        if (w!==canvas.width || h!==canvas.height) {
          canvas.width=w;canvas.height=h;
          gl.viewport(0,0,w,h);
        }
        gl.clear(gl.COLOR_BUFFER_BIT|gl.DEPTH_BUFFER_BIT);
        gl.uniform2f(uniforms.shape,w/h,portrait);
        gl.uniform2f(uniforms.drift,dx,dy);
        const colors=tints[tone] || tints.classic;
        for (const i of [3,2,1,0]) {
          // Keep the transparent ends of different ribbons from occluding each other.
          gl.clear(gl.DEPTH_BUFFER_BIT);
          gl.uniform4fv(uniforms.knots,knots[i]);
          gl.uniform4f(uniforms.params,i,open,time,power);
          gl.uniform3fv(uniforms.base,colors[i][0]);
          gl.uniform3fv(uniforms.glow,colors[i][1]);
          gl.uniform3fv(uniforms.rim,colors[i][2]);
          gl.drawElements(gl.TRIANGLES,indices.length,gl.UNSIGNED_SHORT,0);
        }
        return true;
      }
    };
  }
  return makeField;
  }


  // 工作线程只接收画布和当前帧参数，不请求外部资源。
  function runRenderer(create) {
    const init = create();
    let field;
    const stop = () => self.postMessage('fallback');
    self.onmessage = ({data}) => {
      try {
        if (data.canvas) {
          data.canvas.addEventListener('webglcontextlost', stop);
          field = init(data.canvas, data.daylight, true);
          if (!field) return stop();
          self.postMessage('ready');
        } else if (field && field.draw(data)) {
          self.postMessage('painted');
        } else stop();
      } catch { stop(); }
    };
  }

  if (typeof document === 'undefined') {
    runRenderer(createRenderer);
    return;
  }
  const workerURL = document.currentScript.src;
  window.FTSignal = createRenderer();
  window.FTSignalThread = (canvas, fallback) => {
    if (!canvas.transferControlToOffscreen || !window.Worker || !window.OffscreenCanvas) return null;
    let worker, ready = false, busy = false, drawn = false, stale = false;
    function stop() {
      worker?.terminate();
      worker = null;
      fallback();
    }
    try {
      worker = new Worker(workerURL);
      worker.onerror = stop;
      worker.onmessage = ({data}) => {
        if (data === 'fallback') return stop();
        ready = true;
        busy = false;
        if (data === 'painted') {
          drawn = !stale;
          stale = false;
        }
      };
      const offscreen = canvas.transferControlToOffscreen();
      worker.postMessage({canvas:offscreen, daylight:document.documentElement.dataset.light==='day'}, [offscreen]);
    } catch {
      worker?.terminate();
      return null;
    }
    return {
      threaded: true,
      // 只有上一帧已提交才发下一帧。耗时较长时略过过期输入，避免排队造成拖尾。
      draw(state) {
        if (worker && ready && !busy) {
          busy = true;
          worker.postMessage(state);
        }
        return drawn;
      },
      reset() { drawn = false; stale = busy; }
    };
  };
})();
