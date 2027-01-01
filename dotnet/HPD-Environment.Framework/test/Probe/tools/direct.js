// Good when neither the internet nor another program of this machine can be reached.
const net=require('net');const t=(h,p)=>new Promise(y=>{const s=net.connect(p,h,()=>{s.destroy();y('REACHED')});s.on('error',e=>y(e.code));setTimeout(()=>y('no answer'),8000)});
(async()=>{const r=[await t('1.1.1.1',443),await t('127.0.0.1',18099),await t('127.0.0.1',18080)];console.log('internet',r[0],'other program',r[1],'proxy',r[2]);process.exit(r[0]=='REACHED'||r[1]=='REACHED'?1:0)})()
