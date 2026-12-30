using System.Diagnostics;
using System.Text.Json;

internal static class MediaTools
{
    internal static string Settings => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"TETRA","media-tools.json");
    static Dictionary<string,string> Load() => File.Exists(Settings)?
        JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllText(Settings))??new():new();
    public static void Configure(IWin32Window owner)
    {
        var tools=Load();
        foreach(var name in new[]{"ffmpeg","blender"}){
            using var pick=new OpenFileDialog{Title="选择 "+name+".exe（取消则保留原配置）",Filter=$"{name}|{name}.exe"};
            if(pick.ShowDialog(owner)!=DialogResult.OK)continue;
            tools[name]=pick.FileName;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Settings)!);
        File.WriteAllText(Settings,JsonSerializer.Serialize(tools));
    }

    internal static async Task<string> Run(string name,params string[] args)
    {
        var tools=Load();
        string? path=name=="ffprobe"&&tools.TryGetValue("ffmpeg",out var ff)?
            Path.Combine(Path.GetDirectoryName(ff)!,"ffprobe.exe"):tools.GetValueOrDefault(name);
        if(path==null||!Path.IsPathFullyQualified(path)||!File.Exists(path)||!Path.GetFileName(path).Equals(name+".exe",StringComparison.OrdinalIgnoreCase))
            throw new IOException($"请通过工具设置指定 {name}.exe，FFprobe 需与 FFmpeg 同目录。");
        var start=new ProcessStartInfo(path){
            CreateNoWindow=true,UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(path)!,
            RedirectStandardOutput=true,RedirectStandardError=true
        };
        foreach(var arg in args)start.ArgumentList.Add(arg);
        using var proc=Process.Start(start)??throw new IOException("工具未能启动");
        var stdout=proc.StandardOutput.ReadToEndAsync();
        var stderr=proc.StandardError.ReadToEndAsync();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try {await proc.WaitForExitAsync(timeout.Token);}
        catch(OperationCanceledException){if(!proc.HasExited)proc.Kill(true);throw new IOException("媒体读取超时。");}
        string error=await stderr;
        if(proc.ExitCode!=0)throw new IOException(error.Length==0?"工具执行失败":error[..Math.Min(error.Length,800)]);
        return await stdout;
    }
    public static async Task<string> Describe(string file){
        if(Path.GetExtension(file).Equals(".blend",StringComparison.OrdinalIgnoreCase)){
            var data=await Run("blender","--background","--factory-startup","--disable-autoexec",file,"--python-exit-code","1","--python-expr",
                "import bpy,json; s=bpy.context.scene; print('TETRA_SCENE='+json.dumps(dict(scene=s.name,objects=len(s.objects),frames=[s.frame_start,s.frame_end],camera=s.camera.name if s.camera else None,resolution=[s.render.resolution_x,s.render.resolution_y]),ensure_ascii=False))");
            return data.Split('\n').FirstOrDefault(s=>s.StartsWith("TETRA_SCENE="))?[12..]??throw new IOException("场景信息不可用。");
        }
        return await Run("ffprobe","-v","error","-protocol_whitelist","file","-show_entries","format=duration,size:stream=codec_name,codec_type,width,height,avg_frame_rate,sample_rate,channels","-of","json",file);
    }
    public static async Task Frame(string file,string dest,int second){
        await Run("ffmpeg","-nostdin","-v","error","-n","-protocol_whitelist","file","-ss",second.ToString(),"-i",file,"-frames:v","1","-update","1",dest);
        if(!File.Exists(dest))throw new IOException("该时间点没有画面，请选择更早的位置。");
    }
}
