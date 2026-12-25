// Records what pi's renderers write in random sessions: node generate-renders.mjs <seed> <count> <output>, next to pi's packages/tui/src.
import fs from 'node:fs';import {mock} from 'node:test';
const [,,seedArg,nArg,out]=process.argv;const N=+nArg;
for(const k of ['TERM_PROGRAM','TMUX','ZELLIJ','STY','WT_SESSION','KITTY_WINDOW_ID','TERMUX_VERSION','PI_HARDWARE_CURSOR','PI_CLEAR_ON_SHRINK'])delete process.env[k];process.env.TERM='xterm';
const {TuiMainScreen}=await import('./src/tui-main-screen.ts');const {TuiAltScreen}=await import('./src/tui-alt-screen.ts');const {Container}=await import('./src/tui.ts');
const {Text}=await import('./src/components/text.ts');const {Input}=await import('./src/components/input.ts');const {Box}=await import('./src/components/box.ts');const {SelectList}=await import('./src/components/select-list.ts');
const {ScrollView}=await import('./src/components/scroll-view.ts');const {VStack}=await import('./src/components/v-stack.ts');const {HStack}=await import('./src/components/h-stack.ts');const {Image}=await import('./src/components/image.ts');const {setCapabilities}=await import('./src/terminal-image.ts');const {truncateToWidth}=await import('./src/utils.ts');
let s=+seedArg>>>0;const rnd=()=>{s=(s+0x6D2B79F5)>>>0;let t=s;t=Math.imul(t^t>>>15,t|1);t^=t+Math.imul(t^t>>>7,t|61);return((t^t>>>14)>>>0)/4294967296};
const int=n=>Math.floor(rnd()*n),pick=a=>a[int(a.length)];
const E='\x1b',w=(a,b)=>t=>`${E}[${a}m${t}${E}[${b}m`;
mock.timers.enable({apis:['setTimeout','setInterval','Date'],now:1e6});let clock=1000;globalThis.performance.now=()=>clock;
const flush=()=>new Promise(r=>setImmediate(r));
const advance=async ms=>{await flush();for(let t=0;t<ms;t+=5){clock+=5;mock.timers.tick(5);await flush()}};
const word=()=>pick(['alpha','beta','the quick brown fox','日本','👍','a/b-c.txt','x','hello world',E+'[31mred'+E+'[0m',E+'[1mbold'+E+'[22m end',E+'[44mblue bg'+E+'[49m',E+']8;;https://example.com/a\x07link'+E+']8;;\x07','e\u0301','한국어 text','find me']);
const line=()=>Array.from({length:int(6)},word).join(' ');
const content=()=>Array.from({length:1+int(pick([2,4,12]))},line);
let kitty=false,imageId=0;
const item=()=>kitty&&rnd()<.3?['img',[],++imageId,pick([8,18]),pick([1,3,5,8]),pick([90,300]),pick([72,300])]:[pick(['text','raw','prompt']),content()];
class Raw{constructor(k,l){this.set(k,l)}set(k,l){this.k=k;this.l=l;this.c=undefined}invalidate(){this.c=undefined}render(width){if(this.c?.width===width)return this.c.lines;const lines=this.l.map((l,i)=>(this.k==='prompt'&&i===0?E+']133;A\x07':'')+truncateToWidth(l,width,''));this.c={width,lines};return lines}}
const make=([k,l,id,c,r,x,y])=>k==='img'?new Image('AAAA','image/png',{fallbackColor:t=>t},{imageId:id,maxWidthCells:c,maxHeightCells:r},{widthPx:x,heightPx:y}):k==='text'?new Text(l.join('\n'),1,0):new Raw(k,l);
const list={selectedPrefix:t=>t,selectedText:w(1,22),description:w(2,22),scrollInfo:w(3,23),noMatch:w(4,24)};
const size=()=>pick([10,'50%','100%',undefined,24,'33%']);
const overlay=()=>{const o={};const set=(k,p,v)=>{if(rnd()<p)o[k]=v()};set('width',.7,size);set('minWidth',.2,()=>pick([5,20]));set('maxHeight',.3,()=>pick([3,'50%',1]));set('anchor',.7,()=>pick(['center','top-left','top-right','bottom-left','bottom-right','top-center','bottom-center','left-center','right-center']));set('offsetX',.2,()=>int(9)-4);set('offsetY',.2,()=>int(9)-4);set('row',.15,()=>pick([0,3,'25%','100%']));set('col',.15,()=>pick([0,5,'50%','100%']));set('margin',.2,()=>pick([1,{top:1,left:2},{bottom:2,right:3}]));set('nonCapturing',.25,()=>true);
 for(const k in o)if(o[k]===undefined)delete o[k];return ['ov',pick(['text','input','list']),content(),o]};
async function session(kind){
 const alt=kind==='alt';kitty=rnd()<.35;setCapabilities({images:kitty?'kitty':null,trueColor:true,hyperlinks:true});const opt={kitty,cols:pick([20,40,60]),rows:pick([6,12,20]),layout:alt?int(3):0,scrollbar:pick(['hidden','auto','always']),wheel:pick([1,3]),indicator:rnd()<.5,contain:rnd()<.5,items:Array.from({length:int(alt?12:7)},item),hw:rnd()<.2};
 let cols=opt.cols,rows=opt.rows,buffer='',onInput,onResize;const log=[];
 const term={start(a,b){onInput=a;onResize=b},stop(){},async drainInput(){},write(d){buffer+=d},get columns(){return cols},get rows(){return rows},kittyProtocolActive:false,moveBy(n){if(n)this.write(n>0?`${E}[${n}B`:`${E}[${-n}A`)},hideCursor(){this.write(E+'[?25l')},showCursor(){this.write(E+'[?25h')},clearLine(){this.write(E+'[K')},clearFromCursor(){this.write(E+'[J')},clearScreen(){this.write(E+'[2J'+E+'[H')},setTitle(){},setProgress(){},setProgramStatus(){}};
 const tui=alt?new TuiAltScreen(term,opt.hw,undefined,{wheelScrollLines:opt.wheel,scrollToEndIndicator:opt.indicator?()=>w(7,27)(' End '):undefined,openUrl:u=>log.push('url '+u),copySelection:async t=>{log.push('copy '+t);return true}}):new TuiMainScreen(term,opt.hw);
 const doc=new Container();const input=new Input({prompt:'> '});input.onSubmit=v=>log.push('submit '+v);for(const i of opt.items)doc.addChild(make(i));
 tui.addChild(doc);tui.addChild(input);
 if(alt&&opt.layout){const main=new VStack([{component:new ScrollView(doc,{follow:'end',primary:true,scrollbar:opt.scrollbar}),grow:1,basis:0},{component:input,shrink:0}]);
  tui.setLayoutRoot(opt.layout===1?main:new HStack([{component:main,grow:1,basis:0},{component:new ScrollView(new Text(Array.from({length:30},(_,i)=>'side '+i).join('\n'),0,0),{scrollbar:'always',overscroll:opt.contain?'contain':'chain'}),basis:12}],{gap:1}))}
 const overlays=[];const steps=[],frames=[];tui.setFocus(input);tui.start();
 const names=()=>{const f=tui.getFocusedComponent();return f===input?'input':f===null?null:overlays.findIndex(o=>o.component===f)>=0?overlays.findIndex(o=>o.component===f):-1};
 const record=()=>{frames.push([buffer,names(),overlays.map(o=>{const b=o.handle.getBounds();return b?[b.row,b.col,b.width,b.height]:null}),alt?[tui.viewportTop,tui.isFollowingOutput]:null]);buffer=''};
 await advance(160);record();
 const mouse=()=>{const x=1+int(cols),y=1+int(rows);const r=rnd();
  if(r<.45){const c=pick([64,65])+(rnd()<.15?8:0);return Array.from({length:1+int(4)},()=>['k',`${E}[<${c};${x};${y}M`])}
  if(r<.7){const n=1+int(3),l=[];for(let i=0;i<n;i++)l.push(['k',`${E}[<0;${x};${y}M`],['k',`${E}[<0;${x};${y}m`]);return l}
  if(r<.93){const l=[['k',`${E}[<0;${x};${y}M`]];for(let i=0;i<1+int(3);i++)l.push(['k',`${E}[<32;${1+int(cols)};${pick([1,rows,1+int(rows)])}M`]);const last=l.at(-1)[1];l.push(['k',last.replace('<32','<0').replace('M','m')]);return l}
  return [['k',`${E}[<35;${pick([x,cols])};${y}M`]]};
 const next=()=>{const r=rnd();
  if(r<.16)return[['add',int(doc.children.length+1),item()]];if(r<.2)return[['add',doc.children.length,item()]];if(r<.36)return doc.children.length?[['set',int(doc.children.length),content()]]:[];if(r<.4)return doc.children.length?[['set',doc.children.length-1,content()]]:[];if(r<.46)return doc.children.length?[['del',int(doc.children.length)]]:[];
  if(r<.53)return[['size',pick([20,40,60,31]),pick([6,12,20,rows])]];if(r<.6)return overlays.length<4?[overlay()]:[];if(r<.68){const i=overlays.findIndex((o,i)=>!o.gone&&(rnd()<.5||i===overlays.length-1));return i>=0?[['ovh',i,pick(['hide','hide','hidden','shown','focus','unfocus','unfocusInput','unfocusNone'])]]:[]}
  if(r<.71)return[['focus',pick(['input','input','none'])]];if(r<.73)return[['cos',rnd()<.5]];if(r<.75)return[['hw',rnd()<.5]];if(r<.76)return[['full']];if(r<.77)return[['hideov']];
  if(alt&&r<.93)return mouse();if(alt&&r<.97)return pick([()=>[['k',E+'[5~']],()=>[['k',E+'[6~']],()=>[['k',E+'[1;5A']],()=>[['k',E+'[1;5B']],()=>[['k',E+'[1;5H']],()=>[['k',E+'[1;5F']],()=>[['flash','Note']],()=>[['wait',1300]],()=>[['k',E+'[102;6u'],['k',pick(['a','fi','e','日'])],['k',pick(['\r','\x07',E+'[13;2u','l'])],['k',pick(['\r','\x07',E,E+'[102;6u'])]]])();
  return[['k',pick(['a','b','word ','日','\x7f','\r',E+'[A',E+'[B',E+'[D'])]]};
 const count=25;while(steps.length<count)for(const st of next()){steps.push(st);
  if(st[0]==='add')doc.children.splice(st[1],0,make(st[2]));else if(st[0]==='set'){const c=doc.children[st[1]];c instanceof Text?c.setText(st[2].join('\n')):c.set?.(c.k,st[2])}else if(st[0]==='del')doc.removeChild(doc.children[st[1]]);
  else if(st[0]==='size'){[,cols,rows]=st;onResize()}
  else if(st[0]==='ov'){const [,k,l,o]=st;const id=overlays.length;const c=k==='text'?(()=>{const b=new Box(1,0,w(44,49));b.addChild(new Text(l.join('\n'),0,0));return b})():k==='input'?new Input({prompt:'? '}):new SelectList(l.map((v,i)=>({value:'v'+i,label:'Item '+i})),4,list);if(k==='list')c.onSelect=v=>log.push(`select ${id} ${v.value}`);overlays.push({component:c,handle:tui.showOverlay(c,o)})}
  else if(st[0]==='ovh'){const h=overlays[st[1]].handle;if(st[2]==='hide')overlays[st[1]].gone=true;({hide:()=>h.hide(),hidden:()=>h.setHidden(true),shown:()=>h.setHidden(false),focus:()=>h.focus(),unfocus:()=>h.unfocus(),unfocusInput:()=>h.unfocus({target:input}),unfocusNone:()=>h.unfocus({target:null})})[st[2]]()}
  else if(st[0]==='focus')tui.setFocus(st[1]==='input'?input:null);else if(st[0]==='cos')tui.setClearOnShrink(st[1]);else if(st[0]==='hw')tui.setShowHardwareCursor(st[1]);else if(st[0]==='full')tui.requestRender(true);else if(st[0]==='hideov'){tui.hideOverlay();const o=overlays.findLast(o=>!o.gone);if(o)o.gone=true}
  else if(st[0]==='flash')tui.flash(st[1]);else if(st[0]==='k'){const f=tui.getFocusedComponent();onInput(st[1]);if(f!==tui.getFocusedComponent())tui.requestRender()}
  if(st[0]!=='k')tui.requestRender();
  await advance(st[0]==='wait'?st[1]:160);record()}
 tui.stop();await flush();record();
 return [kind,opt,steps,frames,log]}
const res=[];for(let i=0;i<N;i++)for(const kind of ['main','alt'])res.push(await session(kind));
fs.writeFileSync(out,JSON.stringify(res));console.log(res.length);process.exit(0);
