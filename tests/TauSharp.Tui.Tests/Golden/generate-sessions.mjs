// Records how pi's components react to random keys: node generate-sessions.mjs <seed> <count> <output>, next to pi's packages/tui/src.
import fs from 'node:fs';import os from 'node:os';import path from 'node:path';
import {Editor} from './src/components/editor.ts';import {Input} from './src/components/input.ts';import {SelectList} from './src/components/select-list.ts';import {SettingsList} from './src/components/settings-list.ts';
import {CombinedAutocompleteProvider} from './src/autocomplete.ts';
const [,,seedArg,nArg,out]=process.argv;const N=+nArg;
let s=+seedArg>>>0;const rnd=()=>{s=(s+0x6D2B79F5)>>>0;let t=s;t=Math.imul(t^t>>>15,t|1);t^=t+Math.imul(t^t>>>7,t|61);return((t^t>>>14)>>>0)/4294967296};
const int=n=>Math.floor(rnd()*n),pick=a=>a[int(a.length)];
const E='\x1b',w=(a,b)=>t=>`${E}[${a}m${t}${E}[${b}m`;
const list={selectedPrefix:t=>t,selectedText:w(1,22),description:w(2,22),scrollInfo:w(3,23),noMatch:w(4,24)};
const words=['hello','world ','foo-bar','a','b',' ',' ','x.y','Ａ','👍','é','한','(',')','/','longerword','12','\t'.trim()||'.',':','"',"don't"];
const move=[E+'[A',E+'[B',E+'[C',E+'[D',E+'[A',E+'[B',E+'[C',E+'[D',E+'[H',E+'[F',E+'b',E+'f',E+'[1;5C',E+'[1;5D',E+'[5~',E+'[6~','\x01','\x05','\x02','\x06'];
const edit=['\x7f','\x7f','\x7f',E+'[3~','\x04','\x17',E+'\x7f',E+'d','\x15','\x0b','\x19',E+'y','\x1f','\x1f','\x0a','\x0a',E+'[13;2u'];
const paste=()=>`${E}[200~${pick(['one','two\nlines','  indented\n\tx',Array.from({length:12},(_,i)=>'line '+i).join('\n'),'z'.repeat(1100),'/path/file.txt','a\r\nb','x'.repeat(30)])}${E}[201~`;
const mouse=(wd,h)=>['m',pick(['click','click','press','release','move','wheel','drag']),pick(['left','left','right','none']),int(wd),int(h),pick([1,1,2])];
const dir=fs.mkdtempSync(path.join(os.tmpdir(),'gold-'));for(const f of ['src/main.ts','src/util/a.ts','docs/read me.md','README.md','package.json','.hidden'])
{fs.mkdirSync(path.dirname(path.join(dir,f)),{recursive:true});fs.writeFileSync(path.join(dir,f),'')}
const commands=[{name:'model',description:'Select model'},{name:'compact',description:'Compact the session',argumentHint:'<text>'},{name:'settings',description:'Open settings'},{name:'session'},{name:'new',description:'New session'},{name:'mode-line',description:'Long description that will not fit into a small width at all'}];
const wait=ms=>new Promise(r=>setTimeout(r,ms));
const ev=(m,wd,h)=>({type:m[1],button:m[2],x:m[3],y:m[4],screenX:m[3],screenY:m[4],width:wd,height:h,shift:false,alt:false,ctrl:false,wheelDelta:m[1]==='wheel'?(m[5]===2?1:-1):undefined,clickCount:m[1]==='click'?m[5]:undefined});
async function session(kind,steps,opt,make,apply,state){const c=make(),log=[];let wd=opt.width;const results=[];c.focused=true;c.render(wd);
 for(const st of steps){const before=log.length;let r;if(st[0]==='w')wd=st[1];else r=apply(c,st,wd,log);
  if(opt.auto)await wait(35);let lines=c.render(wd).slice();results.push([state(c),lines]);
  // Left out: a list of the machine's own root directory, pi not wrapping between a wide character and a paste, and pi not renumbering pastes when Delete removes one.
  if(kind==="editor"&&(/[한Ａ]\[paste/.test(c.getText())||lines.some(l=>/ (bin|boot|etc|usr|tmp)[./]/.test(l))||(st[1]===E+'[3~'||st[1]==='\x04')&&results.length>1&&(results.at(-2)[0][0].split('[paste').length!==c.getText().split('[paste').length)))return null;}
 return [kind,opt,steps,results,make.log??[]];}
const jobs=[];const push=(...a)=>jobs.push(()=>session(...a));
for(let i=0;i<N;i++){
 {const auto=i%3===0;const opt={width:pick(auto?[10,20,40,7]:[10,20,40,7,3]),px:int(3),rows:pick([24,10]),auto};const steps=[];const len=12+int(30);
  const seq=()=>{const r=rnd();return auto&&r<.12?['k','/']:auto&&r<.18?['k','\t']:auto&&r<.22?['k','\r']:auto&&r<.25?['k',E]:auto&&r<.3?['t',pick(['src','./','sr','docs/','/mo','/compact ','say src/u','"docs'])]:r<.55?['k',pick(auto?['m','o','s','e','c','d','r']:words)]:r<.72?['k',pick(move)]:r<.88?['k',pick(edit)]:r<.92?['k',paste()]:r<.94?['k','\x1d']:r<.95?['k',E+'\x1d']:r<.96?['w',pick(auto?[10,20,7]:[10,20,5])]:r<.97?['h',pick(['old one','older\nmulti line','x'])]:r<.98?['i',pick(['ins','a\nb'])]:r<.99?['t',pick(['','set text','line1\nline2 is long enough to wrap around'])]:mouse(opt.width,6)};
  while(steps.length<len){const st=seq();if(st[1]==='\x7f'&&steps.slice(-8).some(x=>x[1]?.endsWith?.('\x1d')))continue;const n=st[0]==='k'&&rnd()<.3?1+int(4):1;for(let j=0;j<n;j++)steps.push(st);}
  const log=[];const make=()=>{const e=new Editor({requestRender(){},terminal:{rows:opt.rows,columns:80}},{borderColor:w(2,22),selectList:list},{paddingX:opt.px});e.onSubmit=t=>log.push(['submit',t]);e.onChange=t=>log.push(['change',t]);if(auto)e.setAutocompleteProvider(new CombinedAutocompleteProvider(commands,dir,null));return e};make.log=log;
  push('editor',steps,opt,make,(e,st,wd)=>{if(st[0]==='k')e.handleInput(st[1]);else if(st[0]==='h')e.addToHistory(st[1]);else if(st[0]==='t')e.setText(st[1]);else if(st[0]==='i')e.insertTextAtCursor(st[1]);else e.handleMouse(ev(st,wd,6))},e=>[e.getText(),e.getCursor().line,e.getCursor().col,e.isShowingAutocomplete()]);}
 {const opt={width:pick([10,20,5]),placeholder:pick(['','type here']),prompt:pick(['> ',''])};const steps=[];for(let j=0;j<25;j++){const r=rnd();steps.push(r<.5?['k',pick(words)]:r<.7?['k',pick(move)]:r<.87?['k',pick(edit.slice(0,-3))]:r<.9?['k',paste()]:r<.93?['k','\r']:r<.95?['k',E]:mouse(opt.width,1));}
  const log=[];const make=()=>{const e=new Input({prompt:opt.prompt,placeholder:opt.placeholder,placeholderStyle:w(2,22)});e.onSubmit=t=>log.push(['submit',t]);e.onEscape=()=>log.push(['escape']);return e};make.log=log;
  push('input',steps,opt,make,(e,st,wd)=>st[0]==='k'?e.handleInput(st[1]):e.handleMouse(ev(opt.prompt?st:st.with(3,st[3]+2),wd,1)),e=>[e.getValue()]);}
 {const count=int(12);const items=Array.from({length:count},(_,j)=>({value:pick(['alpha','beta','a/b','gamma-long-value-name','日本','x'])+j,label:pick(['','Label '+j,'A very long label that does not fit '+j]),description:pick([undefined,'desc','a long description\nwith lines and many words','日本語の説明'])}));const opt={width:pick([80,45,30,24]),items,max:pick([3,5,10])};const steps=[];for(let j=0;j<14;j++){const r=rnd();steps.push(r<.6?['k',pick([E+'[A',E+'[B',E+'[B',E+'[5~',E+'[6~','\r',E,'q'])]:r<.7?['f',pick(['','a','alpha','gamma','zzz'])]:mouse(opt.width,8))}
  const log=[];const make=()=>{const e=new SelectList(items,opt.max,list);e.onSelect=x=>log.push(['select',x.value]);e.onCancel=()=>log.push(['cancel']);e.onSelectionChange=x=>log.push(['change',x.value]);return e};make.log=log;
  push('select',steps,opt,make,(e,st,wd)=>st[0]==='k'?e.handleInput(st[1]):st[0]==='f'?e.setFilter(st[1]):e.handleMouse(ev(st,wd,8)),e=>[e.getSelectedItem()?.value??null]);}
 {const count=int(9);const items=Array.from({length:count},(_,j)=>({id:'i'+j,label:pick(['Theme','Auto compact','A long label for a setting','日本'])+j,currentValue:pick(['on','off','a rather long current value of it']),description:pick([undefined,'Describes the setting in several words that wrap']),values:pick([undefined,['on','off'],['a','b','c']])}));const opt={width:pick([80,40,26]),items:structuredClone(items),max:pick([3,6]),search:rnd()<.5};const steps=[];for(let j=0;j<14;j++){const r=rnd();steps.push(r<.75?['k',pick([E+'[A',E+'[B',E+'[B',E+'[5~',E+'[6~','\r',E,' ','t','a','\x7f'])]:mouse(opt.width,10))}
  const log=[];const make=()=>new SettingsList(items,opt.max,{label:(t,x)=>x?w(1,22)(t):t,value:(t,x)=>x?w(4,24)(t):w(2,22)(t),description:w(3,23),cursor:'> ',hint:w(9,29)},(id,v)=>log.push(['change',id,v]),()=>log.push(['cancel']),{enableSearch:opt.search});make.log=log;
  push('settings',steps,opt,make,(e,st,wd)=>st[0]==='k'?e.handleInput(st[1]):e.handleMouse(ev(st,wd,10)),e=>[]);}
}
const res=await Promise.all(jobs.map(j=>j().catch(e=>{console.error(e);return null})));
fs.rmSync(dir,{recursive:true});
fs.writeFileSync(out,JSON.stringify(res.filter(Boolean)));console.log(res.length);process.exit(0);
