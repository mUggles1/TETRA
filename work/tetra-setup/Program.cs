using System.IO.Compression;
using System.Reflection;
class Installer {
    [STAThread]
    static int Main(string[] args) {
        bool silent = args is ["--test-install", _];
        string stage = null;
        try {
            string target;
            if (silent) target = Path.GetFullPath(args[1]);
            else {
                ApplicationConfiguration.Initialize();
                using var picker = new FolderBrowserDialog {
                    Description = "选择安装位置，将新建 TETRA 文件夹。需要 .NET 9 桌面运行时和 WebView2。",
                    UseDescriptionForTitle = true,
                    InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
                };
                if (picker.ShowDialog() != DialogResult.OK) return 1;
                target = Path.Combine(picker.SelectedPath, "TETRA");
            }
            if (Directory.Exists(target) || File.Exists(target))
                throw new IOException("安装目标已存在，请另选目录，已有数据将保留。");
            stage = target + ".stage-" + Guid.NewGuid().ToString("N");
            using var data = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.zip");
            ZipFile.ExtractToDirectory(data, stage);
            if (!File.Exists(Path.Combine(stage,"TETRA.exe")) || !File.Exists(Path.Combine(stage,"ui","index.html")))
                throw new InvalidDataException("安装包不完整。");
            Directory.Move(stage,target);
            stage = null;
            if (!silent) MessageBox.Show("已安装，请运行 " + Path.Combine(target,"TETRA.exe"),"TETRA");
            return 0;
        } catch(Exception ex) {
            if (!silent) MessageBox.Show(ex.Message,"TETRA");
            return 2;
        } finally {
            if (stage != null && Directory.Exists(stage)) Directory.Delete(stage,true);
        }
    }
}
