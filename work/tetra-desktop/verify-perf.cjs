const {spawn}=require('node:child_process'),fs=require('node:fs'),os=require('node:os'),path=require('node:path'),{pathToFileURL}=require('node:url');
const delay=ms=>new Promise(r=>setTimeout(r,ms));
(async()=>{
const profile=fs.mkdtempSync(path.join(os.tmpdir(),'tetra-profile-'));
const child=spawn('C:/Program Files/Google/Chrome/Application/chrome.exe',['--headless=new','--no-first-run','--remote-debugging-port=0','--window-size=1440,900','--user-data-dir='+profile,'about:blank'],{windowsHide:true,stdio:'ignore'});
let ws;
try{
const file=path.join(profile,'DevToolsActivePort');
for(let i=0;i<100&&!fs.existsSync(file);i++)await delay(100);
const port=fs.readFileSync(file,'utf8').split('\n')[0];
const page=(await (await fetch('http://127.0.0.1:'+port+'/json/list')).json()).find(p=>p.type==='page');
ws=new WebSocket(page.webSocketDebuggerUrl);
await new Promise(r=>ws.onopen=r);
let id=0;
function call(method,params={}){return new Promise(r=>{ws.onmessage=e=>{const m=JSON.parse(e.data);if(m.id===id)r(m.result)};ws.send(JSON.stringify({method,params,id:++id}))})}
await call('Page.enable');await call('Page.addScriptToEvaluateOnNewDocument',{source:"window.framesSeen=[];const clear=CanvasRenderingContext2D.prototype.clearRect;CanvasRenderingContext2D.prototype.clearRect=function(...a){if(this.canvas.id==='orbit')framesSeen.push(performance.now());return clear.apply(this,a)}"});
const run=async expression=>(await call('Runtime.evaluate',{expression,returnByValue:true})).result.value;
for(const arg of process.argv.slice(2)){
await call('Page.navigate',{url:pathToFileURL(path.resolve(arg)).href});
await delay(3100);
await run("document.querySelector('#tetraOpening')?.click()");
await delay(650);
await run("document.dispatchEvent(new CustomEvent('tetra-render-state',{detail:{active:true,paused:false}}));framesSeen=[]");
await delay(4500);
const data=await run("({dialogs:[...document.querySelectorAll('dialog[open]')].map(d=>d.id),hidden:document.hidden,n:framesSeen.length,elapsed:framesSeen.at(-1)-framesSeen[0],load:performance.getEntriesByType('navigation')[0].domContentLoadedEventEnd,heap:performance.memory.usedJSHeapSize})");
await run("document.dispatchEvent(new CustomEvent('tetra-render-state',{detail:{active:false,paused:true}}));framesSeen=[]");
await delay(650);data.paused=await run('framesSeen.length');
console.log(arg,data,1000*(data.n-1)/data.elapsed);
if(data.n<3||data.paused)process.exitCode=1
}
}finally{if(ws)ws.close();child.kill()}
})()

