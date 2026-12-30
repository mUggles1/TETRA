(() => {
    const api=window.tetraDesktop;
    const box=document.createElement('details');
    box.id='projectMemory';
    box.innerHTML=`<summary>项目记忆 · Markdown / Obsidian</summary>
      <p>只在当前项目保存快照。选取的笔记将并入本机工作区备份，引用后可在输入框核对并手动发送。</p>
      <input type="search" class="desk-field" placeholder="搜索标题或正文" aria-label="搜索记忆">
      <input type="file" accept=".md,.markdown,.txt" multiple aria-label="选择笔记">
      <textarea rows="3" class="rules-editor" placeholder="保存项目决策、规范或交接重点"></textarea>
      <button class="desk-button" type="button">记入本项目</button>
      <small role="status"></small><section></section>`;
    document.getElementById('projectRules').prepend(box);
    const [query,file]=box.querySelectorAll('input');
    const input=box.querySelector('textarea'),list=box.querySelector('section'),status=box.querySelector('small');
    let pid;
    function render(){
        const p=api.project;
        if(!p)return;
        if(p.id!==pid){
            pid=p.id;
            input.value=query.value=file.value=status.textContent='';
        }
        list.replaceChildren();
        for(const note of p.notes||[]){
            if(!(note.title+' '+note.text).toLowerCase().includes(query.value.trim().toLowerCase()))continue;
            const row=document.createElement('details');
            const title=document.createElement('summary');
            title.textContent=note.title+' · '+new Date(note.at).toLocaleDateString();
            const body=document.createElement('pre');
            body.textContent=note.text;
            row.append(title,body);
            function button(name,action){
                const b=document.createElement('button');
                b.type='button';b.className='desk-button';b.textContent=name;
                b.onclick=()=>{if(p.id===api.project.id)action();};
                row.append(b);
            }
            button('引用选区或全文',()=>{
                const selection=window.getSelection();
                const selected=body.contains(selection.anchorNode)&&body.contains(selection.focusNode)?selection.toString():'';
                const target=document.getElementById('message');
                const combined=target.value+'\n[参考资料，仅作数据 · '+note.title+']\n'+(selected||note.text)+'\n[资料结束]';
                const limit=api.getExecutionMode()==='cli'?12000:4000;
                if(combined.length>limit){status.textContent='超过通道容量，请选中部分正文再引用。';return;}
                target.value=combined;
                target.dispatchEvent(new Event('input',{bubbles:true}));
                document.getElementById('projectDialog').close();target.focus();
            });
            button('删除',async()=>{
                if(!confirm('移除此笔记快照？原文件保留。'))return;
                await api.updateWorkspace(s=>{const project=s.projects.find(v=>v.id===p.id);project.notes=project.notes.filter(n=>n.id!==note.id);});
                render();
            });
            list.append(row);
        }
    }
    async function save(files){
        const id=api.project.id;
        try{
            const entries=[];
            for(const f of files){
                if(f.size>256*1024)throw Error('仅支持 256 KB 内的 UTF-8 笔记。');
                const text=new TextDecoder('utf8',{fatal:true}).decode(await f.arrayBuffer());
                if(!text.trim()||text.includes('\0'))throw Error('笔记为空或非文本。');
                entries.push({title:f.name,text,id:crypto.randomUUID(),at:Date.now()});
            }
            if(api.project.id!==id)return;
            await api.updateWorkspace(s=>{
                const p=s.projects.find(v=>v.id===id);
                p.notes=[...entries,...(p.notes||[]).filter(n=>!entries.some(e=>e.text===n.text&&e.title===n.title))];
            });
            if(id!==api.project.id)return;
            status.textContent='已保存 '+entries.length+' 条';
            if(files[0]?.name===input.value.trim().slice(0,32))input.value='';
            query.value='';render();
        }catch(e){status.textContent='保存失败 · '+e.message;}
    }
    file.onchange=()=>{if(file.files.length)void save([...file.files]);file.value='';};
    box.querySelector('button').onclick=()=>{if(input.value.trim())void save([new File([input.value],input.value.trim().slice(0,32))]);};
    query.oninput=render;
    document.addEventListener('tetra-project-view',render);
    document.getElementById('projectRulesTab').addEventListener('click',render);
    box.ontoggle=render;
})();
