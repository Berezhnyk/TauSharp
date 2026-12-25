import fs from 'node:fs';
import * as u from './src/utils.ts';
import * as k from './src/keys.ts';
import {fuzzyMatch,fuzzyFilter} from './src/fuzzy.ts';
import {renderLatex} from './src/latex.ts';
import {findWordBackward,findWordForward} from './src/word-navigation.ts';
import * as c from './src/colors.ts';
import {Markdown} from './src/components/markdown.ts';
import {setCapabilities} from './src/terminal-image.ts';
const [,,seedArg,nArg,out]=process.argv; const N=+nArg;
let s=+seedArg>>>0; const rnd=()=>{s=(s+0x6D2B79F5)>>>0;let t=s;t=Math.imul(t^t>>>15,t|1);t^=t+Math.imul(t^t>>>7,t|61);return((t^t>>>14)>>>0)/4294967296};
const int=n=>Math.floor(rnd()*n), pick=a=>a[int(a.length)], many=(a,n,sep='')=>Array.from({length:1+int(n)},()=>pick(a)).join(sep);
const cases=[]; const add=(f,a,fn)=>{let r;try{r=fn()}catch(e){r={error:String(e.message)}} cases.push([f,a,r===undefined?null:r])};
const E='\x1b';
const texts=['hello','world','a','I','foo_bar','3.14','x-y','日本語','你好，世界','한국어','ภาษาไทย','กำ','👨‍👩‍👧‍👦ำ','👍','👨‍👩‍👧‍👦','🇩🇪','é','e\u0301','❤️','☎','\u200b','ﷺ','—','“q”','path/to/file.ts','@user','don\'t','...','(x)','[y]','','🙂','ｆｕｌｌ','\u00ad','½','नमस्ते','⭐','✓','…','─','│'];
const codes=['[1m','[0m','[31m','[39m','[4m','[24m','[38;2;1;2;3m','[48;5;12m','[49m','[7m','[22;27m','[3m','[23m','[m'].map(x=>E+x).concat([`${E}]8;;https://x.y/z${E}\\`,`${E}]8;;${E}\\`,`${E}]8;;https://b.c\x07`,`${E}]8;;\x07`]);
const ansi=n=>{let r='';for(let i=0,m=1+int(n);i<m;i++)r+=rnd()<.25?pick(codes):rnd()<.35?' ':rnd()<.05?'\t':pick(texts);return r};
for(const t of texts.concat(['\t','a\tb','\r\n','\x07']))add('width',[t],()=>u.visibleWidth(t));
for(let i=0;i<N;i++){const t=ansi(14),w=1+int(24);
 add('width',[t],()=>u.visibleWidth(t));
}
for(let i=0;i<N;i++){const t=ansi(16)+(rnd()<.3?'\n'+ansi(6):''),w=1+int(24);add('wrap',[t,w],()=>u.wrapTextWithAnsi(t,w));}
for(let i=0;i<N;i++){const t=ansi(14),w=int(20),e=pick(['...','…','','日','>>>>']),p=rnd()<.5;add('truncate',[t,w,e,p],()=>u.truncateToWidth(t,w,e,p));
 const a=int(12),l=int(14),st=rnd()<.5;add('slice',[t,a,l,st],()=>{const r=u.sliceWithWidth(t,a,l,st);return [r.text,r.width]});
 const be=int(10),as=be+int(8),al=int(12);add('segments',[t,be,as,al,st],()=>{const r=u.extractSegments(t,be,as,al,st);return [r.before,r.beforeWidth,r.after,r.afterWidth]});
 add('strip',[t],()=>u.stripTerminalSequences(t));add('normalize',[t],()=>u.normalizeTerminalOutput(t));
 const col=int(16);add('cells',[t,col],()=>{const r=u.getGraphemeCellRange(t,col);return r?[r.start,r.end]:null});add('link',[t,col],()=>u.getOsc8LinkAtColumn(t,col));
 add('background',[t],()=>u.getActiveBackgroundAnsi(t));
}
const wt=['foo','bar_baz','foo-bar',' ','  ','.','...','()','日本','日本語','ab12','don\'t','/','path/to','"','한국어','é','👍','\t','a.b','::','x','カタカナ','1,000','—',',','e.g.'];
for(let i=0;i<N;i++){const t=many(wt,8),p=int(t.length+1); if(/[\u3040-\u30ff\u4e00-\u9fff]{2}/.test(t)||p<t.length&&/[\udc00-\udfff\u0301]/.test(t[p]))continue;add('wordBack',[t,p],()=>findWordBackward(t,p));add('wordForward',[t,p],()=>findWordForward(t,p));}
const fz=['src/components/editor.ts','claude-opus-5','sonnet-5-5','gpt-5.2','README.md','foo bar','a','Abc123','packages/tui/src/tui.ts','日本語','openai/gpt-5'];const fq=['s','ed','opus5','5opus','tui','gpt5','REA','fb','ts','123abc','abc123','55','日','src ed','openai/gpt',' ','x','comp','op'];
for(const q of fq){for(const t of fz)add('fuzzy',[q,t],()=>{const r=fuzzyMatch(q,t);return [r.matches,r.score]});add('fuzzyFilter',[q,fz],()=>fuzzyFilter(fz,q,x=>x));}
// keys
const seqs=[];for(let b=0;b<128;b++){seqs.push(String.fromCharCode(b),E+String.fromCharCode(b));}
for(const f of 'ABCDEFGHPQRSZabcdu')for(const m of ['','1;2','1;3','1;5','1;6','1;9','1;1:3','1;5:2','1;129'])seqs.push(`${E}[${m}${f}`,`${E}O${f}`);
for(let n=1;n<35;n++)for(const m of ['',';2',';3',';5',';5:3','^','$'])seqs.push(`${E}[${n}${m}${m=='^'||m=='$'?'':'~'}`);
for(const cp of [9,13,27,32,65,97,99,127,49,59,91,228,1092,1089,57344,57358,57399,57400,57409,57414,57415,57417,57441,57428,63,33,0x1f600])for(const alt of cp<33||cp===127||cp===49?['']:['',':65','::99',':1057:99'])for(const m of ['',';2',';3',';5',';6',';1:3',';5:2',';65',';9',';1;97',';2;65:66',';1;27'])seqs.push(`${E}[${cp}${alt}${m}u`);
for(const cp of [9,13,27,32,97,65,127,47,44])for(const m of [2,3,5,6,7,8,9])seqs.push(`${E}[27;${m};${cp}~`);
seqs.push(`${E}${E}[A`,`${E}${E}`,`${E}[[A`,`${E}[1;5`,`ä`,'日','👍',E+'ä','ab',`${E}[200~`,`${E}[I`);
const ids=['a','ctrl+a','enter','escape','tab','shift+tab','alt+enter','ctrl+c','up','ctrl+left','alt+b','f5','space','ctrl+space','backspace','alt+backspace','delete','shift+enter','ctrl+shift+p','super+k','ctrl+-','ctrl+/','ctrl+alt+x','ctrl+backspace','A','shift+a','ctrl+[','1','ctrl+1','/','home','pageUp','clear','insert'];
for(const active of [false,true]){k.setKittyProtocolActive(active);for(const q of [...new Set(seqs)]){if(active&&/^\x1b?[\x00-\x7f]$/.test(q)||/^\x1b\[57\d+:/.test(q))continue;const isKey=k.parseKey(q)!==undefined&&!/^[A-Z]$/.test(q);if(isKey)add('key',[q,active],()=>k.parseKey(q));if(isKey)add('keyPhase',[q],()=>k.isKeyRelease(q)?'Release':k.isKeyRepeat(q)?'Repeat':'Press');if((isKey||!/^\x1b\[1;/.test(q))&&!(q.startsWith(E+'[27')&&!active))add('keyMatches',[q,active],()=>ids.filter(i=>k.matchesKey(q,i)));if(q[0]===E)add('printable',[q],()=>k.decodePrintableKey(q));}}
// latex
const atoms=['x','y','n','2','10','ab','+','-','=','<','.',' ',',','(',')','|','\\alpha','\\beta ','\\infty','\\sum','\\int','\\prod','\\lim','\\max','\\sin','\\log','\\to','\\cdot','\\times','\\leq','\\,','\\!','\\quad','\\left(','\\right)','\\ldots','\\\\','&','\\in','\\mathbb{R}','\\not=','\\not\\in','\\limits','\\nolimits','\\text{if }','\\unknown','A','B*','\\bf ','\\{','\\}','\\%','\\hbar','~','\\big('];
const lx=d=>{const r=rnd();if(d<=0||r<.45)return many(atoms,4);const a=()=>lx(d-1);
 return pick([()=>`\\frac{${a()}}{${a()}}`,()=>`${pick(['x','A','\\sum','\\lim','\\int','\\sin',')'])}_{${a()}}`,()=>`${pick(['x','e','\\sum','\\prod','\\int','\\log'])}^{${a()}}`,()=>`x_${pick(['i','{ij}','{A}','1'])}^${pick(['2','{n+1}','{T}','\\ast'])}`,()=>`\\sum_{${a()}}^{${a()}} ${a()}`,()=>`\\sqrt${pick(['','[3]','[4]','[n]'])}{${a()}}`,()=>`${pick(['\\hat','\\bar','\\vec','\\overline','\\tilde'])}{${pick(['x','ab'])}}`,()=>`\\begin{${pick(['pmatrix','bmatrix','matrix','vmatrix','Bmatrix'])}}${a()} & ${a()} \\\\ ${a()} & ${a()}\\end{pmatrix}`.replace(/\\end\{pmatrix\}$/,m=>m),()=>{const e=pick(['pmatrix','bmatrix','matrix','cases','aligned','align*','gather','Vmatrix','alignedat','smallmatrix']);return `\\begin{${e}}${a()} & ${a()} \\\\ ${a()} & ${a()}${pick(['','\\\\ '+a()])}\\end{${e}}`},()=>`\\operatorname${pick(['','*'])}{${pick(['argmin','rank','foo'])}}_{${a()}} ${a()}`,()=>`\\binom{n}{${a()}}`,()=>`\\boxed{${a()}}`,()=>`\\overset{${a()}}{${a()}}`,()=>`\\mathbf{${a()}}`,()=>`${a()} ${a()}`,()=>`\\begin{array}{cc}${a()} & ${a()} \\\\[2pt] ${a()}\\end{array}`,()=>`\\tfrac{1}{${a()}}`,()=>`\\stackrel{a}{=}`,()=>`(${a()}) \\pmod{${a()}}`])()};
for(let i=0;i<N;i++){const t=lx(3);add('latex',[t,false],()=>renderLatex(t));add('latex',[t,true],()=>renderLatex(t,{display:true}));}
// colors
const cols=[0,7,15,16,100,231,232,255,'#ff8800','#0af','#123456','#ffffff','#000000','#7f3f00','rgb(10% 20% 30%)','oklch(0.7 0.1 200)','oklch(70% 0.2 30deg)','okhsl(200 50% 60%)','okhsl(20 1 0.5)','bogus','#12','256',''];
const nums=o=>Object.values(o).filter(x=>typeof x==='number');
for(const x of cols){let p;try{p=c.parseColor(x)}catch(e){add('color',[String(x)],()=>null);continue}add('color',[String(x)],()=>({hex:c.colorToHex(p),fg:c.foregroundAnsi(p,'256color'),tc:c.backgroundAnsi(p,'truecolor'),mix:cols.slice(0,14).map(y=>[c.colorToHex(c.mixColors(p,c.parseColor(y),.3)),c.colorToHex(c.mixColors(p,c.parseColor(y),.6,'srgb'))])}));}
// markdown
const w=(a,b)=>t=>`${E}[${a}m${t}${E}[${b}m`;
const theme={heading:w('38;5;1',39),link:w('38;5;2',39),linkUrl:w('38;5;3',39),code:w('38;5;4',39),codeBlock:w('38;5;5',39),codeBlockBorder:w('38;5;6',39),quote:w('38;5;7',39),quoteBorder:w('38;5;8',39),hr:w('38;5;9',39),listBullet:w('38;5;10',39),bold:w(1,22),italic:w(3,23),strikethrough:w(9,29),underline:w(4,24)};
const md=(t,width,o={})=>{setCapabilities({images:null,trueColor:true,hyperlinks:!!o.links});const m=new Markdown(t,o.px??0,o.py??0,theme,o.style?{color:w('38;5;11',39),bgColor:o.style==2?w('48;5;1',49):undefined,italic:o.style==2}:undefined,{preserveOrderedListMarkers:!!o.keep,preserveBackslashEscapes:!!o.keep});return m.render(width).slice()};
const inl=['word','two words','**bold**','*em*','_em_','__strong__','***both***','`code`','``a ` b``','~~del~~','~x~','[link](https://a.b/c)','[rel](./x.md)','[t](<a b> "title")','![img](x.png)','https://example.com/a_b(c).','www.x.org','me@mail.com','<https://auto.link>','<b>html</b>','<!-- c -->','\\*esc\\*','\\','$x^2$','$5','$HOME/$USER','\\(a+b\\)','&amp;','*','**','_','snake_case_word','日本語**強調**です','**「強調」**は','한국**어**','a*b*c','[ref]','[text][ref]','2 * 3 * 4','`','[','](','!','<','https://ja.jp/あ。い','  \nhard','\\\nhard','👍','[a [b](c) d](e)','**a *b* c**','*a **b***','http://','~~a~b~~','$$z$$','x_1','[**b**](https://u.v)','|','# no','1. no','---no'];
const line=()=>many(inl,5,pick([' ',' ','']));
const blk=d=>{const ind=(t,p)=>t.split('\n').map((l,i)=>i&&l?p+l:l).join('\n');const r=()=>d>0?blk(d-1):line();
 return pick([line,()=>line()+'\n'+line(),()=>'#'.repeat(1+int(7))+' '+line()+pick(['',' ##']),()=>line()+'\n'+pick(['===','---','- -']),()=>'```'+pick(['','ts','c# x'])+'\n'+pick(['code\n  more','a\n\nb','','```x'])+'\n'+pick(['```','``','````','','~~~']),()=>'~~~\nx\n~~~',()=>'    indented\n    code',()=>pick(['---','***','_ _ _','----------']),()=>'> '+r().split('\n').join(pick(['\n> ','\n>','\n'])),()=>{const m=pick(['- ','* ','+ ','1. ','3) ','10. ','- [ ] ','- [x] ']);const n=1+int(3);return Array.from({length:n},()=>m+ind(r(),' '.repeat(pick([m.length,2,0,4])))).join(pick(['\n','\n','\n\n']))},()=>{const n=1+int(4);const row=()=>'| '+Array.from({length:n},()=>pick([line,()=>'c',()=>'a\\|b',()=>''])().replace(/\n/g,' ')).join(' | ')+pick([' |','']);return row()+'\n'+'|'+Array.from({length:n+(rnd()<.05?1:0)},()=>pick(['---',':-:','--:'])).join('|')+'|\n'+Array.from({length:int(3)},row).join('\n')},()=>pick(['<div>\nx\n</div>','<!-- hidden -->','<!-- open','<p>hi</p> tail','<br/>','<script>a</script>','<x-y a="b">\nt']),()=>'[ref]: https://ref.example "T"',()=>pick(['$$\nx^2 + \\frac{1}{2}\n$$','\\[ a = b \\]','$$ open x^2','\\[ open','$$\n| a | b |\n|---|---|\n$$']),()=>r()+pick(['\n','\n\n','\n\n\n'])+r()])()};
for(let i=0;i<N;i++){const t=many([0],3).split('').map(()=>blk(2)).join(pick(['\n\n','\n','\n\n']));const wd=pick([80,40,20,10,3,1]);const o=pick([{},{},{links:1},{style:1},{style:2,px:1,py:1},{keep:1}]);add('markdown',[t,wd,o],()=>md(t,wd,o));}
// marked loses the text of a task when a heading with a checkbox follows it, and pi misplaces limits that have several lines.
const odd=x=>x[0]==='markdown'&&/\[[ xX]\]/.test(x[1][0])&&/^[ >]*(=+|-+) *$/m.test(x[1][0])||x[0]==='latex'&&x[1][1]&&x[1][0].includes('\\\\')&&/[_^]/.test(x[1][0]);
const kept=cases.filter(x=>!odd(x)&&!(x[0]==='latex'&&/[\u{f0000}-\u{f0005}]/u.test(x[2]??''))).map(x=>x[0]==='markdown'&&x[2].length===1&&x[2][0]===''?[x[0],x[1],[]]:x);
fs.writeFileSync(out,JSON.stringify(kept));
const cnt={};for(const x of cases)cnt[x[0]]=(cnt[x[0]]??0)+1;console.log(cnt);
