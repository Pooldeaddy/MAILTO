// Correos legibles en modo oscuro, común a Mac y Windows. Muchos traen color de letra pensado para papel blanco pero no traen fondo:
// sobre el de Mailto no se leerían. Se mide el contraste de cada elemento y solo se aclaran (u oscurecen) los que no llegan, conservando el tono.
// Es solo para ver: al responder o reenviar viaja el original. No toca los mensajes con fondo propio, que se ven sobre blanco.
const contraste=(()=>{
  // El fondo real es translúcido o depende del tema; se toma el más desfavorable.
  const OSCURO=[58,50,60],CLARO=[240,240,240],hechos=new WeakMap();
  const lee=c=>{ // [r,g,b,alfa] de lo que devuelve getComputedStyle; null si es otro espacio de color
    const n=(c.match(/-?[\d.]+(e-?\d+)?/gi)||[]).map(Number);
    if(/^rgb/.test(c))return[n[0],n[1],n[2],n[3]??1];
    if(/^color\(srgb /.test(c))return[n[0]*255,n[1]*255,n[2]*255,n[3]??1];
    return null};
  const sobre=(c,f)=>f.map((v,i)=>c[i]*c[3]+v*(1-c[3]));
  const luz=c=>{const[r,g,b]=c.map(v=>(v/=255)<=.04045?v/12.92:((v+.055)/1.055)**2.4);return .2126*r+.7152*g+.0722*b};
  const razon=(a,b)=>{const x=luz(a),y=luz(b);return(Math.max(x,y)+.05)/(Math.min(x,y)+.05)};
  const hsl=c=>{const[r,g,b]=c.map(v=>v/255),M=Math.max(r,g,b),m=Math.min(r,g,b),d=M-m,l=(M+m)/2;
    return[d?((M===r?(g-b)/d+6:M===g?(b-r)/d+2:(r-g)/d+4)%6)*60:0,d?d/(1-Math.abs(2*l-1)):0,l]};
  const rgb=([h,s,l])=>[0,8,4].map(n=>{const k=(n+h/30)%12;return Math.round(255*(l-s*Math.min(l,1-l)*Math.max(-1,Math.min(k-3,9-k,1))))});
  const legible=(c,fondo,oscuro)=>{let[h,s,l]=hsl(c);l=oscuro?Math.max(l,1-l):Math.min(l,1-l);
    let r=rgb([h,s,l]);while(razon(r,fondo)<4.5&&l>0&&l<1){l=Math.min(1,Math.max(0,l+(oscuro?.03:-.03)));r=rgb([h,s,l])}return r};
  // Logotipos y firmas de trazo oscuro con fondo transparente: se ponen sobre blanco. Las imágenes de internet no se pueden examinar.
  const trazoOscuro=(img,fondo)=>{
    if(!/^data:/.test(img.src)||!img.complete||img.naturalWidth<8||img.naturalHeight<8)return false;
    try{const w=96,h=48,c=document.createElement('canvas');c.width=w;c.height=h;const g=c.getContext('2d',{willReadFrequently:true});g.drawImage(img,0,0,w,h);
      const p=g.getImageData(0,0,w,h).data;let vacios=0,tinta=0,oscuros=0;
      for(let i=0;i<p.length;i+=4){if(p[i+3]<40)vacios++;else if(p[i+3]>100){tinta++;if(razon([p[i],p[i+1],p[i+2]],fondo)<2)oscuros++}}
      return vacios>w*h*.1&&tinta>0&&oscuros>tinta*.3}catch{return false}};
  return doc=>{
    if(!doc.body||doc.documentElement.hasAttribute('data-fondo-propio'))return;
    // Se puede repetir (cambio de aspecto, estilos que llegan tarde): primero se deja como venía.
    for(const[e,k,v,p]of hechos.get(doc)||[])v?e.style.setProperty(k,v,p):e.style.removeProperty(k);
    const w=doc.defaultView,esquema=w.getComputedStyle(doc.documentElement).colorScheme;
    const oscuro=/dark/.test(esquema)&&(!/light/.test(esquema)||w.matchMedia('(prefers-color-scheme:dark)').matches);
    // En claro solo se corrige lo que de verdad no se ve, como la letra blanca de quien escribe en modo oscuro.
    const fondo=oscuro?OSCURO:CLARO,minimo=oscuro?4.5:1.6,cambios=[];
    // Primero se mide todo y después se escribe: así no se recalculan los estilos en cada elemento.
    for(const e of[doc.body,...doc.body.querySelectorAll('*')]){
      if(!e.style)continue;
      const s=w.getComputedStyle(e),c=lee(s.color);
      if(c&&parseFloat(s.fontSize)>=4&&razon(sobre(c,fondo),fondo)<minimo)cambios.push([e,'color',`rgb(${legible(sobre(c,fondo),fondo,oscuro)})`]);
      if(!oscuro)continue;
      for(const l of['top','right','bottom','left']){if(!parseFloat(s.getPropertyValue(`border-${l}-width`)))continue;
        const b=lee(s.getPropertyValue(`border-${l}-color`));if(!b||b[3]<=.1)continue;const v=sobre(b,fondo);if(luz(v)<luz(fondo)||razon(v,fondo)<1.3)cambios.push([e,`border-${l}-color`,'#8c8c8c'])}
      if(e.tagName==='IMG'&&trazoOscuro(e,fondo))cambios.push([e,'background-color','#fff'],[e,'box-shadow','0 0 0 4px #fff']);
    }
    hechos.set(doc,cambios.map(([e,k])=>[e,k,e.style.getPropertyValue(k),e.style.getPropertyPriority(k)]));
    for(const[e,k,v]of cambios)e.style.setProperty(k,v,'important');
  };
})();
