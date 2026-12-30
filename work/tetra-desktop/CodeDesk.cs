using System.Diagnostics;
using System.Text;

internal sealed class CodeDesk : Form
{
    readonly string root;
    readonly TreeView tree = new(){Dock=DockStyle.Fill,HideSelection=false};
    readonly RichTextBox editor=Box(), original=Box(), output=Box();
    readonly TextBox line=new(){Dock=DockStyle.Bottom,PlaceholderText="PowerShell · Enter 运行，命令在本机执行"};
    readonly Label info=new(){AutoSize=true,Padding=new Padding(8)};
    readonly SplitContainer diff=new(){Dock=DockStyle.Fill,Panel1Collapsed=true};
    Process shell;
    string? path;
    byte[] disk=[];
    bool dirty;
    static RichTextBox Box()=>new(){Dock=DockStyle.Fill,WordWrap=false,DetectUrls=false,AcceptsTab=true,Font=new Font("Consolas",11),BorderStyle=BorderStyle.None};
    static void Style(Control c){
        c.ForeColor=Color.FromArgb(228,230,248);
        c.BackColor=c is Button?Color.FromArgb(55,54,90):Color.FromArgb(16,20,34);
        foreach(Control child in c.Controls)Style(child);
    }
    public CodeDesk(string root){
        this.root=Path.GetFullPath(root);
        Text="TETRA   /   开发工作台     ·     "+root;
        Size=new Size(1180,760); MinimumSize=new Size(780,490);
        StartPosition=FormStartPosition.CenterParent;
        var layout=new SplitContainer{Dock=DockStyle.Fill,Width=1150,SplitterDistance=235};
        var work=new SplitContainer{Dock=DockStyle.Fill,Orientation=Orientation.Horizontal,Height=700,SplitterDistance=465};
        var tools=new FlowLayoutPanel{Dock=DockStyle.Top,Height=42};
        Controls.Add(layout);Controls.Add(tools);
        layout.Panel1.Controls.Add(tree);layout.Panel2.Controls.Add(work);
        work.Panel1.Controls.Add(diff);diff.Panel1.Controls.Add(original);diff.Panel2.Controls.Add(editor);
        work.Panel2.Controls.Add(output);work.Panel2.Controls.Add(line);
        output.ReadOnly=original.ReadOnly=true;
        editor.ReadOnly=true;
        void ActionButton(string name,Action action){
            var b=new Button{Text=name,AutoSize=true,FlatStyle=FlatStyle.Flat,Height=32};
            b.Click+=(_,_)=>Guard(action);tools.Controls.Add(b);
        }
        ActionButton("刷新目录",()=>Fill(tree.Nodes,this.root));
        ActionButton("保存 Ctrl+S",SaveText);
        ActionButton("对照原文",Compare);
        ActionButton("重开终端",()=>{Stop();StartShell();});
        ActionButton("媒体工具设置",()=>MediaTools.Configure(this));
        ActionButton("读取素材",()=>PickMedia(false));
        ActionButton("视频抽帧",()=>PickMedia(true));
        tools.Controls.Add(info);
        tools.AutoSize=true;
        Style(this);
        tree.BeforeExpand+=(_,e)=>Guard(()=>Fill(e.Node!.Nodes,(string)e.Node.Tag!));
        tree.NodeMouseDoubleClick+=(_,e)=>Guard(()=>{
            string f=(string)e.Node!.Tag!;
            if(File.Exists(f)&&Discard())OpenText(f);
        });
        editor.TextChanged+=(_,_)=>{dirty=editor.Text!=original.Text;Title();};
        editor.KeyDown+=(_,e)=>{if(e.Control&&e.KeyCode==Keys.S){e.SuppressKeyPress=true;Guard(SaveText);}};
        line.KeyDown+=async(_,e)=>{
            if(e.KeyCode!=Keys.Enter)return;
            e.SuppressKeyPress=true;
            string command=line.Text;
            if(command.Length==0)return;
            line.Clear();Print("> "+command);
            try{await shell!.StandardInput.WriteLineAsync(command);}
            catch(Exception ex){Print(ex.Message);}
        };
        FormClosing+=(_,e)=>{if(!Discard())e.Cancel=true;};
        FormClosed+=(_,_)=>Stop();
        Fill(tree.Nodes,this.root);
        shell=StartShell();
    }
    async void PickMedia(bool frame){
        try{
            using var choose=new OpenFileDialog{InitialDirectory=root,Title="选择可信的本地素材",
                Filter=frame?"视频|*.mp4;*.mkv;*.mov;*.webm;*.avi":"媒体与场景|*.mp4;*.mov;*.avi;*.mkv;*.webm;*.png;*.jpg;*.jpeg;*.webp;*.mp3;*.flac;*.wav;*.blend"};
            if(choose.ShowDialog(this)!=DialogResult.OK)return;
            var file=choose.FileName;
            if(!frame){
                var data=await MediaTools.Describe(file);
                if(!IsDisposed)Print(Path.GetFileName(file)+Environment.NewLine+data);
                return;
            }
            using var time=new Form{Text="抽取时间（秒）",Size=new Size(320,140),StartPosition=FormStartPosition.CenterParent};
            var number=new NumericUpDown{Dock=DockStyle.Top,Maximum=86400};
            time.Controls.Add(number);
            time.Controls.Add(new Button{Text="选择输出位置",Dock=DockStyle.Bottom,DialogResult=DialogResult.OK});
            if(time.ShowDialog(this)!=DialogResult.OK)return;
            using var save=new SaveFileDialog{InitialDirectory=root,FileName=Path.GetFileNameWithoutExtension(file)+"-"+number.Value+"s.png",Filter="PNG|*.png"};
            if(save.ShowDialog(this)!=DialogResult.OK)return;
            if(File.Exists(save.FileName))throw new IOException("请使用新文件名，原文件已保留。");
            await MediaTools.Frame(file,save.FileName,(int)number.Value);
            if(!IsDisposed){Print("已导出 "+save.FileName);Fill(tree.Nodes,root);}
        }catch(Exception e){if(!IsDisposed)Print(e.Message);}
    }
    void Guard(Action action){try{action();}catch(Exception e){MessageBox.Show(this,e.Message,"TETRA");}}
    bool Discard()=>!dirty||MessageBox.Show(this,"放弃未保存修改？","TETRA",MessageBoxButtons.YesNo)==DialogResult.Yes;
    void Title()=>info.Text=(dirty?"● ":"")+(path==null?"双击打开 UTF-8 文件":Path.GetRelativePath(root,path));
    void Fill(TreeNodeCollection nodes,string dir){
        nodes.Clear();
        foreach(var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos()
            .Where(e=>e.Name!=".git"&&!e.Attributes.HasFlag(FileAttributes.ReparsePoint))
            .OrderByDescending(e=>e is DirectoryInfo).ThenBy(e=>e.Name)){
            var node=nodes.Add(entry.Name);node.Tag=entry.FullName;
            if(entry is DirectoryInfo)node.Nodes.Add("…");
        }
    }
    static byte[] Read(string file){
        if(new FileInfo(file).Length>2_000_000 || File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("仅支持 2 MB 内的普通文本文件。");
        return File.ReadAllBytes(file);
    }
    void OpenText(string file){
        var bytes=Read(file);
        var text=new UTF8Encoding(false,true).GetString(bytes).TrimStart('\uFEFF');
        if(text.Contains('\0'))throw new IOException("无法编辑二进制文件。");
        path=file;disk=bytes;
        original.Text=editor.Text=text;
        editor.ReadOnly=false;dirty=false;Title();
    }
    void SaveText(){
        if(path==null||!dirty)return;
        if(!Read(path).SequenceEqual(disk))throw new IOException("文件已被外部修改，请先重新打开。");
        var text=editor.Text.ReplaceLineEndings(Encoding.UTF8.GetString(disk).Contains("\r\n")?"\r\n":"\n");
        var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try {
            File.WriteAllText(temp,text,new UTF8Encoding(disk.AsSpan().StartsWith(Encoding.UTF8.Preamble)));
            var next=Read(temp);
            File.Replace(temp,path,null);
            disk=next;original.Text=editor.Text;dirty=false;Title();
        } finally {if(File.Exists(temp))File.Delete(temp);}
    }
    void Compare(){
        diff.Panel1Collapsed=!diff.Panel1Collapsed;
        if(diff.Panel1Collapsed)return;
        diff.SplitterDistance=diff.Width/2;
        var a=original.Lines;var b=editor.Lines;
        for(int i=0;i<Math.Max(a.Length,b.Length);i++){
            if(a.ElementAtOrDefault(i)==b.ElementAtOrDefault(i))continue;
            if(i<a.Length)original.Select(original.GetFirstCharIndexFromLine(i),a[i].Length);
            if(i<b.Length)editor.Select(editor.GetFirstCharIndexFromLine(i),b[i].Length);
            original.ScrollToCaret();editor.ScrollToCaret();
            info.Text="首处差异 · 第 "+(i+1)+" 行";break;
        }
    }
    void Print(string s){
        if(output.TextLength>150000)output.Clear();
        output.AppendText(s+Environment.NewLine);
        output.ScrollToCaret();
    }
    Process StartShell(){
        var exe=Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe");
        var proc=new Process{StartInfo=new ProcessStartInfo(exe,"-NoLogo -NoProfile -NonInteractive -Command -"){
            UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=root,RedirectStandardInput=true,
            RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8,
            StandardErrorEncoding=Encoding.UTF8,StandardInputEncoding=new UTF8Encoding(false)}};
        void Receive(object sender,DataReceivedEventArgs e){
            if(e.Data==null||!IsHandleCreated||IsDisposed)return;
            try{BeginInvoke(()=>{if(!IsDisposed)Print(e.Data);});}catch(InvalidOperationException){}
        }
        proc.OutputDataReceived+=Receive;proc.ErrorDataReceived+=Receive;
        proc.Start();proc.BeginOutputReadLine();proc.BeginErrorReadLine();
        proc.StandardInput.WriteLine("[Console]::InputEncoding=[Console]::OutputEncoding=[System.Text.UTF8Encoding]::new($false)");
        shell=proc;Print("PowerShell  /  "+root);return proc;
    }
    void Stop(){try{if(!shell.HasExited)shell.Kill(true);}catch(InvalidOperationException){}finally{shell.Dispose();}}
    internal async Task CheckAsync(){
        string file=Path.Combine(root,"probe.txt");
        File.WriteAllText(file,"first\r\nsecond",new UTF8Encoding(true));
        Fill(tree.Nodes,root);
        if(tree.Nodes.Count==0)throw new IOException("tree");
        OpenText(file);editor.Text="first\nthird";Compare();SaveText();
        if(File.ReadAllText(file)!="first\r\nthird"||!File.ReadAllBytes(file).AsSpan().StartsWith(Encoding.UTF8.Preamble))throw new IOException("editor");
        editor.Text="draft";File.WriteAllText(file,"external");
        try{SaveText();throw new InvalidOperationException("overwrite");}catch(IOException){}
        OpenText(file);
        await shell.StandardInput.WriteLineAsync("$n = 40");
        await shell.StandardInput.WriteLineAsync("Write-Output ('TETRA_' + ($n+2))");
        for(int i=0;i<100&&!output.Text.Contains("TETRA_42");i++)await Task.Delay(100);
        if(!output.Text.Contains("TETRA_42"))throw new IOException("shell: "+output.Text);
    }
}
