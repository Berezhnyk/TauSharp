// Cuts random terminal input into random chunks and records pi's sequences: node generate-input.mjs <seed> <count> <output>
import fs from 'node:fs';import {mock} from 'node:test';
const {StdinBuffer}=await import('./src/stdin-buffer.ts');
const [,,seedArg,nArg,out]=process.argv;let s=+seedArg>>>0;const rnd=()=>{s=(s+0x6D2B79F5)>>>0;let t=s;t=Math.imul(t^t>>>15,t|1);t^=t+Math.imul(t^t>>>7,t|61);return((t^t>>>14)>>>0)/4294967296};
const int=n=>Math.floor(rnd()*n),pick=a=>a[int(a.length)];const E='\x1b';
mock.timers.enable({apis:['setTimeout']});
const parts=['a','b',' ','é','日',E,E+E,E+'a',E+'\r','\r','\x03',E+'[A',E+'[1;5D',E+'OP',E+'[97u',E+'[97;1:3u','97',E+'[97u'+'a',E+'[<0;12;5M',E+'[<35;1;1m',E+'[M !!',E+']11;rgb:1/2/3\x07',E+']11;rgb:1/2/3'+E+'\\',E+']4;1;rgb:a/b/c'+E+'\\',E+'P>|xterm'+E+'\\',E+'_Gi=1;OK'+E+'\\',E+']',E+'P',E+'_',E+'[200~pasted '+E+'[A\r\ntext'+E+'[201~',E+'[200~',E+'[201~','\x18',E+'[?62;4c',E+'[27u',';','5'];
const res=[];for(let i=0;i<+nArg;i++){const text=Array.from({length:1+int(7)},()=>pick(parts)).join('');const chunks=[];for(let p=0;p<text.length;){const n=rnd()<.5?text.length:1+int(6);chunks.push([text.slice(p,p+n),pick([0,0,5,15,55])]);p+=n}
 const got=[];const b=new StdinBuffer();b.on('data',d=>got.push(d));b.on('paste',d=>got.push('paste:'+d));for(const [c,w] of chunks){b.process(c);if(w)mock.timers.tick(w)}mock.timers.tick(300);res.push([chunks,got])}
fs.writeFileSync(out,JSON.stringify(res));process.exit(0);
