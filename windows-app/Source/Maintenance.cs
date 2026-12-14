using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Text.RegularExpressions;
using System.Security.Cryptography;

internal sealed partial class LibraryWindow {
    async Task RetryServices(){
        if(!configured || running)return;
        SetBusy(true);
        try {
            SetStatus("Retrying service updates...",Muted);
            var svc=new ServiceSync(ProfileState(settings),settings.Shows,settings.Server,settings.ServerShows,SessionPath(),
                settings.OtherShows.Select(lib=>new[]{lib.Shows,lib.ServerShows}));
            using(var client=ServiceConnections.MakeClient()){
                var message=await svc.Notify(client);
                if(string.IsNullOrWhiteSpace(message))message="No queued updates reported. Check connected services if needed.";
                AppendLog("Services | "+message);
                SelectTab(2);SetStatus("Service check finished. See Activity log.",Accent);
            }
        }catch(Exception e){SetStatus(e.Message,Warning);}
        finally{SetBusy(false);}
    }
    class Bucket {
        public string Label,Root,Pattern;
        public bool Subfolders,Cache;
        public List<FileInfo> Files=new List<FileInfo>(),Old=new List<FileInfo>();
        public void Scan(){
            Files.Clear();Old.Clear();
            var baseDir=new DirectoryInfo(Root);
            if(!baseDir.Exists || (baseDir.Attributes&FileAttributes.ReparsePoint)!=0)return;
            var dirs=Subfolders ? baseDir.GetDirectories().Where(d=>Regex.IsMatch(d.Name,"^[0-9A-F]{40}$")) : new[]{baseDir}.AsEnumerable();
            foreach(var dir in dirs){
                if((dir.Attributes&FileAttributes.ReparsePoint)!=0)continue;
                var files=dir.GetFiles().Where(f=>(f.Attributes&FileAttributes.ReparsePoint)==0 && Regex.IsMatch(f.Name,Pattern,RegexOptions.IgnoreCase))
                    .OrderByDescending(f=>f.LastWriteTimeUtc).ToList();
                Files.AddRange(files);
                if(Cache){Old.AddRange(files);continue;}
                if(files.Count<2)continue;
                string active="";
                if(Subfolders){
                    try {
                        string dest=File.ReadAllText(Path.Combine(dir.FullName,"target.txt")).TrimEnd('\r','\n');
                        if(!File.Exists(dest))continue;
                        using(var sha=SHA256.Create())
                        using(var input=File.OpenRead(dest))active=BitConverter.ToString(sha.ComputeHash(input)).Replace("-","");
                    }catch(IOException){continue;}catch(UnauthorizedAccessException){continue;}catch(ArgumentException){continue;}
                }
                Old.AddRange(files.Skip(1).Where(f=>!String.Equals(Path.GetFileNameWithoutExtension(f.Name),active,StringComparison.OrdinalIgnoreCase)
                    && f.LastWriteTimeUtc<DateTime.UtcNow.AddDays(-30)));
            }
        }
        public string Summary(){
            return Label+"    |    "+Files.Count+" files    |    "+FormatSize(Files.Sum(f=>f.Length))+
                (Files.Count>0?"    |    Oldest "+Files.Min(f=>f.LastWriteTime).ToString("yyyy-MM-dd"):"")+
                Environment.NewLine+"Eligible for cleanup: "+Old.Count+" files   ("+FormatSize(Old.Sum(f=>f.Length))+")";
        }
    }
    void ShowStorage(){
        if(running)return;
        string root=ProfileState(settings);
        var groups=new[]{
            new Bucket{Label="Subtitle backups",Root=Path.Combine(root,"SubtitleBackups"),Subfolders=true,Pattern=@"^[a-f0-9]{64}\.(srt|ass)$"},
            new Bucket{Label="Previous app versions",Root=Application.StartupPath,Pattern=@"^Jellyfin-Library\.exe\.[a-f0-9]{32}\.bak$"},
            new Bucket{Label="Timing cache",Root=Path.Combine(root,"TimingCache"),Cache=true,Pattern=@"^[a-f0-9]{64}\.timing$"}
        };
        using(var dialog=new Form{Text="Storage and backups",ClientSize=new Size(650,362),BackColor=Canvas,ForeColor=Ink,Font=UiFont(10),
            StartPosition=FormStartPosition.CenterParent,FormBorderStyle=FormBorderStyle.FixedDialog,MaximizeBox=false,MinimizeBox=false}){
            var notes=LabelFor("Only backups older than 30 days are eligible. The newest backup per target and the current undo copy are protected. The timing cache can be rebuilt.",10,Muted);
            notes.Dock=DockStyle.None;notes.SetBounds(18,8,615,58);dialog.Controls.Add(notes);
            var choices=new List<CheckBox>();
            for(int i=0;i<3;i++){
                var cb=new CheckBox{Text="Checking storage...",Enabled=false,BackColor=Surface};
                cb.SetBounds(18,74+i*68,614,60);choices.Add(cb);dialog.Controls.Add(cb);
            }
            var clean=ActionButton("Clean selected",false,163);
            clean.SetBounds(467,296,165,43);dialog.Controls.Add(clean);
            var statusLine=LabelFor("",10,Accent);statusLine.Dock=DockStyle.None;statusLine.SetBounds(18,292,430,54);dialog.Controls.Add(statusLine);
            Func<Task> refresh=async ()=>{
                clean.Enabled=false;
                try{
                    await Task.Run(()=>{foreach(var g in groups)g.Scan();});
                    if(dialog.IsDisposed)return;
                    for(int i=0;i<3;i++){choices[i].Text=groups[i].Summary();choices[i].Checked=false;choices[i].Enabled=groups[i].Old.Count>0;}
                    clean.Enabled=groups.Any(g=>g.Old.Count>0);
                }catch(Exception e){if(!dialog.IsDisposed)statusLine.Text=e.Message;}
            };
            dialog.Shown+=async (s,e)=>await refresh();
            clean.Click+=async (s,e)=>{
                if(running){statusLine.Text="Wait for transfers to finish.";return;}
                var selected=groups.Where((g,i)=>choices[i].Checked).ToList();
                int count=selected.Sum(g=>g.Old.Count);
                if(count==0){statusLine.Text="Choose a category first.";return;}
                if(MessageBox.Show(dialog,"Permanently remove "+count+" eligible files? This cannot be undone.","Storage",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes || running)return;
                int removed=0;
                try{
                    foreach(var g in selected){
                        var allowed=new HashSet<string>(g.Old.Select(FileKey));
                        g.Scan();
                        foreach(var f in g.Old.Where(f=>allowed.Contains(FileKey(f)))){f.Delete();removed++;}
                    }
                    statusLine.Text=removed+" files removed.";
                }catch(Exception err){statusLine.Text=err.Message;}
                await refresh();
            };
            dialog.ShowDialog(this);
        }
    }
}

