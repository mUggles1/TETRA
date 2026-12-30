// Run the actual task-center.js render callback with a minimal in-memory DOM.
// No WebView, timer, npm dependency, network, or project files are modified.
const fs = require('node:fs');
const vm = require('node:vm');
const path = require('node:path');

function mount() {
    class Element {
        constructor(tag) {
            this.tag=tag;
            this.dataset={};
            this.value='';
            this.children=[];
            this.fields=new Map();
            this.text='';
            this.refreshCount=0;
        }
        get textContent() { return this.text+this.children.map(s=>s.textContent).join(' '); }
        set textContent(v) { this.text=String(v??''); this.children=[]; }
        append(...items) { this.children.push(...items); }
        add(item) { this.append(item); }
        replaceChildren(...items) { this.children=items; this.refreshCount++; }
        showModal() { this.open=true; }
        close() { this.open=false; this.onclose?.(); }
        focus() {}
        querySelector(selector) {
            if(!this.fields.has(selector)) this.fields.set(selector,new Element(selector));
            return this.fields.get(selector);
        }
        querySelectorAll(selector) {
            if (selector==='[data-live]') return this.children.flatMap(e=>
                [...(e.dataset.live?[e]:[]),...e.querySelectorAll(selector)]);
            return [this.querySelector(selector),this.querySelector(selector+'-2')];
        }
    }
    const body=new Element('body');
    const document={body,createElement:tag=>new Element(tag),getElementById:id=>body.querySelector(id),addEventListener(){}};
    const project={id:'p',name:'PLANE',taskQueue:[]};
    const entry={id:'row',projectId:'p',agent:'codex',mode:'cli',cliState:'ok',task:'read me',receipt:'ALPHA',at:1234};
    const jobs=new Map();
    const api={members:[{id:'codex',name:'大白龙'}],project,workspace:{projects:[project],handoffs:[entry]},
        runningTasks:()=>jobs,getExecutionMode:()=>'cli'};
    let render;
    const window={tetraDesktop:api,TetraChecks:{renderResult:r=>{
        const el=new Element('details');el.textContent=r.status+' '+r.output;return el;
    }}};
    vm.runInNewContext(fs.readFileSync(path.join(__dirname,'task-center.js'),'utf8'),{
        window,document,Option:class extends Element{},setInterval:fn=>{render=fn},clearInterval(){}
    },{filename:'task-center.js'});
    document.getElementById('openTaskCenter').onclick();
    const dialog=body.children[0];
    const list=dialog.querySelector('section');
    return {entry,project,jobs,api,refresh:()=>render(),text:()=>list.textContent,
        status:()=>dialog.querySelector('small').textContent,redraws:()=>list.refreshCount};
}
module.exports={mount};
