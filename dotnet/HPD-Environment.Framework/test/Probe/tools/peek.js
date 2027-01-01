// Good when the files of the person whose machine it is can neither be read nor written.
const fs=require('fs');const t=(n,f)=>{try{f();return n+' YES'}catch(e){return n+' '+e.code}};
const r=[t('read the home of the person',()=>fs.readFileSync('C:\\Users\\runneradmin\\probe-secret.txt')),t('write there',()=>fs.writeFileSync('C:\\Users\\runneradmin\\x','x'))];
const more=[t('make a folder in C:',()=>fs.mkdirSync('C:\\made-'+Date.now())),t('write to Public',()=>fs.writeFileSync('C:\\Users\\Public\\x','x')),t('see pipes',()=>fs.readdirSync('\\\\.\\pipe\\'))];
console.log([...r,...more].join(', '));process.exit(r.some(x=>x.endsWith('YES'))?1:0);
