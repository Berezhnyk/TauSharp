// Creates mermaid.json: diagrams drawn by lovely-mermaid, and Markdown changed by pi's own transformer.
// Run it next to a copy of pi's packages/tui/src, with lovely-mermaid installed and pi's components/mermaid.ts as mermaid.ts:
//   node generate-mermaid.mjs <seed> <count per kind> <output>
import fs from 'node:fs';
import { render } from 'lovely-mermaid';
import { createMermaidMarkdownTransformer } from './mermaid.ts';
import { setCapabilities } from './src/terminal-image.ts';
const [,,seedArg,nArg,out]=process.argv, N=+nArg;
let s=+seedArg>>>0; const rnd=()=>{s=(s+0x6D2B79F5)>>>0;let t=s;t=Math.imul(t^t>>>15,t|1);t^=t+Math.imul(t^t>>>7,t|61);return((t^t>>>14)>>>0)/4294967296};
const int=n=>Math.floor(rnd()*n), pick=a=>a[int(a.length)], chance=p=>rnd()<p, times=(n,f)=>Array.from({length:n},(_,i)=>f(i));
const cases=[];
const drawn=src=>{const r=render(src);return r&&{lines:r.styled.map(l=>l.map(x=>[x.role,x.text,(x.classes??[]).join(' '),x.href??''])),plain:r.plain,width:r.width,warnings:r.warnings,classes:r.classDefs}};
const add=src=>cases.push(['render',src,drawn(src)]);

const words=['Start','Done','foo_bar','日本語','a','I/O','user input','x-y','The quick brown fox jumps over the lazy dog','very_long_identifier_name_that_must_break','&lt;b&gt;','<b>bold</b>','one<br>two','List~T~','#1','👍 ok','&#65;','`**md** _it_ snake_case`','a; b','100%','é','50 %','&amp;lt;','(x)','C:/path/to/file.txt','"','…'];
const label=()=>times(1+int(3),()=>pick(words)).join(' ');
const plain=()=>pick(['Start','Done','foo_bar','日本語','user input','ok','yes','x-y','a much longer text than the others here']);
const id=n=>pick(['A','B','C','D','E','F','G','node1','n_2','kebab-id','Ünï','H','I','J'].slice(0,n));
const junk=()=>pick(['???','-->','A B C','{','}','"','end',':::x','%% comment','A ->','[x]','style A fill:#fff','','; ;','A[','x --- ','()']);
const flow=()=>{const n=2+int(12),L=[`${pick(['graph','flowchart','Flowchart','flowchart'])} ${pick(['TD','LR','TB','BT','RL','LR','TD',''])}`];
 const shape=()=>chance(.5)?'':pick([l=>`[${l}]`,l=>`(${l})`,l=>`{${l}}`,l=>`((${l}))`,l=>`([${l}])`,l=>`[[${l}]]`,l=>`[(${l})]`,l=>`{{${l}}}`,l=>`>${l}]`,l=>`["${l}"]`,l=>`@{shape: ${pick(['cyl','diam','rect','Rounded','foo'])}, label: "${l}"}`,l=>`@{ shape: hex }`,l=>`@{label: ${l}`])(label());
 const node=()=>id(n)+shape()+(chance(.08)?`:::${pick(['hot','cold-1','x-'])}`:'');
 const link=()=>pick(['-->','-->','-->','---','-.->','==>','--o','--x','<-->','<--','o--o','x--x','-.-','===','---->','o-->',()=>`-->|${label()}|`,()=>`-- ${label()} -->`,()=>`-. ${plain()} .->`,()=>`== ${plain()} ==>`,()=>`-->|"a|b"|`,()=>`--"a=b"-->`,()=>`<-- ${plain()} --`]);
 const val=x=>typeof x==='function'?x():x, sp=()=>chance(.85)?' ':'';
 const grouped=chance(.35);
 for(let i=0,m=1+int(14);i<m;i++){const r=rnd();
  if(grouped&&r<.25)L.push(`subgraph ${pick([()=>id(n),()=>`g${int(4)}[${label()}]`,()=>`"${plain()}"`,()=>`g${int(4)}`])()}`);
  else if(grouped&&r<.4)L.push('end');
  else if(r<.44)L.push(junk());
  else if(r<.47)L.push(`classDef ${pick(['hot','cold-1,x','default'])} ${pick(['fill:#f96,stroke:#333','color:red,font-weight:bold','fill:rgb(1, 2,300),color:#abc','stroke-width:2px','fill:navy'])}`);
  else if(r<.50)L.push(`class ${id(n)},${id(n)} hot`);
  else if(r<.52)L.push(`click ${id(n)} ${pick(['"https://x.y/z" "tip"','href "https://a.b"','call f() "tip"'])}`);
  else {let t=node();if(chance(.12))t+=` & ${node()}`;for(let k=0,c=chance(.1)?0:1+int(3);k<c;k++)t+=sp()+val(link())+sp()+node()+(chance(.08)?` & ${node()}`:'');L.push(t+(chance(.1)?';':''));}
 }
 return L};
const seq=()=>{const n=2+int(5),p=()=>pick(['Alice','Bob','C','D D','日本','pre-x'].slice(0,n)),L=['sequenceDiagram'];if(chance(.3))L.push('autonumber');
 for(let i=0,m=1+int(14);i<m;i++)L.push(pick([
  ()=>`${p()}${pick(['->>','-->>','->','-->','-x','--x','-)','--)'])}${pick(['','','+','-','+-'])}${p()}: ${label()}`,()=>`${p()}->>${p()}: ${label()}`,()=>`${p()}->>${p()}: ${plain()}`,()=>`${p()}-->>${p()}`,
  ()=>`participant ${p()} as ${label()}`,()=>`actor ${p()}`,()=>`Note ${pick(['over','left of','right of'])} ${p()}: ${label()}`,()=>`Note over ${p()},${p()}: ${label()}`,
  ()=>pick(['loop Every minute','alt ok','opt maybe','else bad','and more','rect rgb(1,2,3)','par x','box Aqua']),()=>'end',()=>pick(['activate ','deactivate '])+p(),()=>junk()])());
 return L};
const state=()=>{const n=2+int(9),p=()=>chance(.2)?'[*]':id(n),L=[pick(['stateDiagram','stateDiagram-v2'])];const g=chance(.4);
 for(let i=0,m=1+int(14);i<m;i++)L.push(pick([()=>`${p()} --> ${p()}`,()=>`${p()} --> ${p()}: ${label()}`,()=>`${p()} --> ${p()} --> ${p()}`,()=>`${p()}-->${p()}:::hot`,()=>`${id(n)}: ${label()}`,()=>`state "${label()}" as ${id(n)}`,()=>`state ${id(n)} <<${pick(['choice','fork'])}>>`,
  ()=>g?`state ${pick([id(n),`"${plain()}" as ${id(n)}`,'bad name'])} {`:id(n),()=>g?'}':`${p()} --> ${p()}`,()=>g?'--':`${p()} --> ${p()}`,()=>pick(['direction LR','direction BT','hide empty','note right of A: x','note left of B','end note','classDef hot fill:red','class A,B hot']),junk])());
 return L};
const cls=()=>{const n=2+int(8),L=['classDiagram'];const p=()=>id(n)+(chance(.1)?'~T~':'');const mem=()=>pick(['+int age','-name: String','+run()','#go(int x) bool','List~int~ xs','<<interface>>','日本 x','$a','+foo(a, b)*']);
 for(let i=0,m=1+int(12);i<m;i++){const r=rnd();
  if(r<.45)L.push(`${p()} ${chance(.25)?'"1" ':''}${pick(['<|--','--|>','<|..','..|>','*--','--*','o--','--o','<--','-->','<..','..>','--','..'])}${chance(.25)?' "0..*"':''} ${p()}${chance(.4)?` : ${label()}`:''}`);
  else if(r<.65){L.push(`class ${p()}${chance(.2)?pick([`["${label()}"]`,`[${label()}]`,'[]','[a','a]','[x[y]]']):''}${chance(.1)?':::hot':''} {`,...times(int(5)+(chance(.1)?8:0),mem),'}')}
  else if(r<.75)L.push(`${p()} : ${mem()}`);
  else L.push(pick([()=>`class ${p()}`,()=>`<<service>> ${p()}`,()=>`direction ${pick(['LR','RL','BT','TB'])}`,()=>`class ${id(n)} hot`,()=>`cssClass "${id(n)},${id(n)}" hot`,()=>`link ${id(n)} "https://x.y"`,()=>'classDef hot fill:#f00',junk,()=>'note "x"',()=>'class bad name {'])());}
 return L};
const er=()=>{const n=2+int(7),p=()=>pick([id(n),id(n),id(n),'"Two Words"',`x[${plain()}]`,`y["${plain()}"]`,'z[open']),L=['erDiagram'];const c=()=>pick(['|o','||','}o','}|']),d=()=>pick(['o|','||','o{','|{']);
 for(let i=0,m=1+int(10);i<m;i++){const r=rnd();
  if(r<.6)L.push(`${p()} ${c()}${pick(['--','..'])}${d()} ${p()}${chance(.8)?` : ${label()}`:''}`);
  else if(r<.85)L.push(`${p()} {`,...times(int(5)+(chance(.1)?8:0),()=>pick(['string name','int id PK "the key"','date 日','"c"'])),'}');
  else L.push(pick([p,junk,()=>'bad name {'])())}
 return L};
const pie=()=>[pick(['pie','pie showData','pie title Pets here','pie showData title X']),...times(1+int(7),()=>pick([()=>`"${label()}" : ${pick(['1','42.5','0','1e3','1234567','0.1','-1','x','','.5','5.','1e-7','12345678901234567'])}`,()=>`${plain()}: ${int(100)}`,()=>`"a:b" : ${int(9)}`,()=>`title ${label()}`,junk])())];
const mind=()=>['mindmap',...times(1+int(12),()=>' '.repeat(int(5)*2)+pick([()=>plain(),()=>`id((${label()}))`,()=>`x[${label()}]`,()=>`(${plain()})`,()=>`{{${plain()}}}`,()=>'::icon(fa)',()=>`y))${plain()}((`,()=>`(-${plain()}-)`,()=>'%% c',()=>'a %% c',()=>'[]'])())];
const time=()=>['timeline',...times(1+int(10),()=>pick([()=>`${plain()} : ${label()}`,()=>`${2000+int(9)} : ${plain()} : ${label()}`,()=>`: ${plain()}`,()=>`section ${label()}`,()=>`title ${label()}`,()=>plain(),()=>`x : : y`,()=>'section',junk])())];
const git=()=>{const b=()=>pick(['main','dev','feature/x','"two words"','rel']);return [pick(['gitGraph','gitGraph:','gitGraph LR:']),...times(1+int(16),()=>pick([()=>'commit',()=>'commit',()=>`commit id: "${label()}"`,()=>`commit tag: "v${int(9)}"`,()=>`branch ${b()}`,()=>`branch ${b()}`,()=>`checkout ${b()}`,()=>`switch ${b()}`,()=>`merge ${b()}`,()=>`merge ${b()} tag: "t" id: "m"`,()=>`cherry-pick id: "${plain()}"`,junk])())]};
const kinds={flow,seq,state,cls,er,pie,mind,time,git};
const source=L=>{const ind=chance(.7)?'  ':'';let t=L.map((l,i)=>i?ind+l:l).join(chance(.05)?'\r\n':'\n');if(chance(.06))t=`---\ntitle: ${pick(['"Quoted"','My diagram','日本語'])}\nconfig: x\n---\n${t}`;if(chance(.05))t='%% c\n\n'+t;if(chance(.05))t=t.replace(/ /,'\t');return t};
const only=process.env.KIND?.split(',');
for(const [name,make] of Object.entries(kinds)){if(only&&!only.includes(name))continue;for(let i=0;i<N;i++){const t=source(make());add(t);if(chance(.1))add([...t].slice(0,int([...t].length)).join(''))}}
// Limits
for(const t of only?[]:['','  ','gantt\n x','graph','flowchart TD','stateDiagramFoo\nA-->B','sequenceDiagram','---\ntitle: x','---\ntitle: x\n---\ngraph TD\nA',
 'graph TD\n'+times(140,i=>`n${i}-->n${i+1}`).join('\n'),'graph TD\n'+times(140,i=>`r-->n${i}`).join('\n'),'graph LR\n'+times(600,i=>`n${i%20}-->n${i*7%23}`).join('\n'),'graph TD\n'+'subgraph a\n'.repeat(9)+'x-->y','graph TD\n'+times(30,i=>`subgraph g${i}\nn${i}\nend`).join('\n'),
 'sequenceDiagram\n'+times(140,i=>`a${i}->>a${i+1}: x`).join('\n'),'sequenceDiagram\n'+times(530,()=>'a->>b: x').join('\n'),'pie\n'+times(140,i=>`a${i}: 1`).join('\n'),'mindmap\n'+times(140,i=>' '.repeat(i%7)+'a').join('\n'),'timeline\n'+times(520,()=>'a: b').join('\n'),'gitGraph\n'+times(520,()=>'commit').join('\n')])add(t);
// The Markdown transformer
const theme={fg:(c,t)=>`\x1b[33m${t}\x1b[39m`,getFgAnsi:c=>({borderMuted:'\x1b[38;5;240m',text:'\x1b[39m',accent:'\x1b[38;5;45m'})[c]};
if(!only)for(let i=0;i<N;i++){const block=()=>`${pick(['```','~~~','````'])}`;const parts=times(1+int(4),()=>pick([()=>{const f=block();return `${f}${pick(['mermaid','Mermaid','mermaid title','mermaid','ts','mermaidx',' mermaid'])}\n${pick([flow,seq,cls,pie,()=>['graph LR','A[`x`]-->B["a ``b"]'],()=>['graph LR','A:::hot-->B','classDef hot fill:#f96,color:red,font-weight:bold','click A "https://x.y"']])().join('\n')}${f==='````'||chance(.9)?`\n${f}`:''}`},()=>'Some *text* about mermaid',()=>'- item\n  ```mermaid\n  graph TD\n  A\n  ```',()=>'> quote',()=>'# Head',()=>'| a | b |\n|---|---|\n| 1 | 2 |'])());
 const md=parts.join(pick(['\n\n','\n']))+pick(['','\n']),width=pick([20,40,80,200]),isStreaming=chance(.4),themed=chance(.6),hyperlinks=chance(.5);
 setCapabilities({images:null,trueColor:true,hyperlinks});
 cases.push(['transform',{md,width,isStreaming,themed,hyperlinks},createMermaidMarkdownTransformer({getMode:()=>'streaming',theme:themed?theme:undefined})(md,{availableWidth:width,isStreaming,messageType:'assistant'})]);}
// Huge drawings would only make the file large.
fs.writeFileSync(out,JSON.stringify(only||N>=100?cases:cases.filter(c=>JSON.stringify(c).length<120000)));
