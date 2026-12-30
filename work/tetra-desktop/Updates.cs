using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

internal sealed record UpdateInfo(string Tag, string Asset, string Digest, bool Newer);
internal static class Updates
{
    const string Repo="mUggles1/TETRA";
    static readonly HttpClient Client=new(){Timeout=TimeSpan.FromSeconds(45),MaxResponseContentBufferSize=128*1024*1024};
    static Updates(){Client.DefaultRequestHeaders.UserAgent.ParseAdd("TETRA-Desktop/1.0");}
    internal static UpdateInfo Parse(JsonElement release, string current)
    {
        var tag=release.GetProperty("tag_name").GetString()??"";
        if(!Regex.IsMatch(tag,@"^v\d+\.\d+\.\d+$")||release.GetProperty("draft").GetBoolean()||release.GetProperty("prerelease").GetBoolean())
            throw new InvalidDataException("需要稳定版。");
        var version=Version.Parse(tag[1..]);
        var installed=Version.Parse(current.Split('+')[0].Split('-')[0]);
        bool newer=version>installed||version==installed&&current.Split('+')[0].Contains('-');
        var name=$"TETRA-Windows-x64-{tag}.zip";
        var item=release.GetProperty("assets").EnumerateArray().Single(x=>x.GetProperty("name").GetString()==name);
        var digest=item.GetProperty("digest").GetString()??"";
        if(!Regex.IsMatch(digest,"^sha256:[a-f0-9]{64}$"))throw new InvalidDataException("缺少文件校验信息。");
        return new(tag,name,digest[7..],newer);
    }
    internal static async Task<UpdateInfo> Latest(string? current=null)
    {
        using var json=JsonDocument.Parse(await Client.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest"));
        return Parse(json.RootElement,current??typeof(Updates).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion);
    }
    internal static async Task Download(UpdateInfo info,string destination)
    {
        var data=await Client.GetByteArrayAsync($"https://github.com/{Repo}/releases/download/{info.Tag}/{info.Asset}");
        if(!Convert.ToHexString(SHA256.HashData(data)).Equals(info.Digest,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("下载校验失败。");
        using var fd=new FileStream(destination,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        await fd.WriteAsync(data);
    }
}
