using System;
using System.IO;
using System.Linq;
using System.Drawing;
using System.Diagnostics;
using System.Reflection;
using System.Windows.Forms;
using System.Collections.Generic;
using System.Text;

class Wizard: Form {
    static string Local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    static string State=Path.Combine(Local,"JellyfinEpisodeInbox");
    static bool Saved=File.Exists(Path.Combine(State,"library-servers.json")) || File.Exists(Path.Combine(State,"library-settings.json"));
    TextBox app, inbox;
    CheckBox desktop,menu,launch;
    Label title,info;
    Panel options;
    Button next,back;
    int page;
    bool updating, current;
    static readonly Version Release=Assembly.GetExecutingAssembly().GetName().Version;
    CheckBox repair;
    static Version Installed(string root){return AssemblyName.GetAssemblyName(Path.Combine(root,FileName)).Version;}
    static string[] Broken(string dir) {
        var broken=new List<string>();
        if(!Directory.Exists(dir))return broken.ToArray();
        dynamic shell=Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        foreach(string path in Directory.GetFiles(dir,"*Jellyfin*.lnk")) {
            try{
                string dest=shell.CreateShortcut(path).TargetPath;
                if(string.Equals(Path.GetFileName(dest),FileName,StringComparison.OrdinalIgnoreCase)&&!File.Exists(dest))broken.Add(path);
            }catch{}
        }
        return broken.ToArray();
    }
    public static void RepairLinks(string dir,string location){
        dynamic shell=Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        foreach(string path in Broken(dir)){
            dynamic link=shell.CreateShortcut(path);
            string old=link.TargetPath;
            if(File.Exists(old)||!String.Equals(Path.GetFileName(old),FileName,StringComparison.OrdinalIgnoreCase))continue;
            link.TargetPath=Path.Combine(location,FileName);
            link.WorkingDirectory=location;link.Arguments="";link.IconLocation=Path.Combine(location,FileName)+",0";link.Save();
        }
    }
    static string Desk {get{return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);}}
    static string Versions(string dir){
        var v=Installed(dir);
        return "الإصدار الحالي "+(v.Major==0?"قديم بدون رقم":v.ToString(3))+"     |     الإصدار المرفق "+Release.ToString(3);
    }
    static bool Newer(string dir){return Installed(dir)>Release;}

    static string LocationFile=Path.Combine(State,"installed-path.txt");
    const string FileName="Jellyfin-Library.exe";
    public static bool Known(string root){
        try{
            string path=Path.Combine(root,FileName);
            if(!File.Exists(path) || (File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)return false;
            return AssemblyName.GetAssemblyName(path).Name=="Jellyfin-Library";
        }catch{return false;}
    }
    public static string[] Detect(){
        var found=new List<string>();
        Action<string> add=dir=>{
            try{
                if(String.IsNullOrWhiteSpace(dir)||!System.Text.RegularExpressions.Regex.IsMatch(dir,@"^[a-zA-Z]:\\"))return;
                dir=Path.GetFullPath(dir).TrimEnd('\\');
                if(!found.Contains(dir,StringComparer.OrdinalIgnoreCase)&&Known(dir))found.Add(dir);
            }catch{}
        };
        try{add(File.ReadAllText(LocationFile).Trim());}catch{}
        foreach(var proc in Process.GetProcessesByName("Jellyfin-Library")){
            try{add(Path.GetDirectoryName(proc.MainModule.FileName));}catch{}finally{proc.Dispose();}
        }
        foreach(var special in new[]{Environment.SpecialFolder.DesktopDirectory,Environment.SpecialFolder.Programs}){
            try{
                string baseDir=Environment.GetFolderPath(special);
                dynamic shell=Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
                foreach(string file in Directory.GetFiles(baseDir,"*Jellyfin*.lnk")){
                    try{
                        string dest=shell.CreateShortcut(file).TargetPath;
                        if(String.Equals(Path.GetFileName(dest),FileName,StringComparison.OrdinalIgnoreCase))add(Path.GetDirectoryName(dest));
                    }catch{}
                }
            }catch{}
        }
        add(Application.StartupPath);
        add(Path.Combine(Local,"Programs","Jellyfin Library"));
        foreach(var drive in DriveInfo.GetDrives()){
            try{if(drive.DriveType==DriveType.Fixed){add(Path.Combine(drive.Name,"jelly"));add(Path.Combine(drive.Name,"Jellyfin Library"));}}catch{}
        }
        return found.ToArray();
    }
    static byte[] Payload(){
        using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("App"))
        using(var buf=new MemoryStream()){stream.CopyTo(buf);return buf.ToArray();}
    }
    public static bool Same(string dir){return File.ReadAllBytes(Path.Combine(dir,FileName)).SequenceEqual(Payload());}
    ComboBox choices;
    void CheckInstall(){
        next.Enabled=true;
        updating=Known(app.Text.Trim());
        current=updating&&Same(app.Text.Trim());
        if(updating){
            if(Newer(app.Text)){title.Text="النسخة المثبتة أحدث من هذا الملف";next.Enabled=false;return;}
            title.Text=current?"النسخة الحالية مثبتة بالفعل":"تم العثور على نسخة مثبتة";
            next.Text=current?"متابعة":"مراجعة التحديث";
        }
    }
    string target,folder,exe;
    static Color blue=Color.FromArgb(125,213,255),dark=Color.FromArgb(14,17,26),surface=Color.FromArgb(38,46,65);
    [STAThread] static void Main(){Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);Application.Run(new Wizard());}
    T Put<T>(Control parent,T item,int x,int y,int w,int h) where T:Control {
        item.SetBounds(x,y,w,h); parent.Controls.Add(item);return item;
    }
    Label Caption(Control p,string s,int y,int h,int size) {
        return Put(p,new Label{Text=s,TextAlign=ContentAlignment.MiddleLeft,RightToLeft=RightToLeft.Yes,Font=new Font("Segoe UI",size)},22,y,566,h);
    }
    Button Btn(Control p,string s,int x,int y,int w,bool primary){
        var b=Put(p,new Button{Text=s,BackColor=primary?blue:surface,ForeColor=primary?dark:Color.White,FlatStyle=FlatStyle.Flat,Cursor=Cursors.Hand},x,y,w,38);
        b.FlatAppearance.BorderSize=0;return b;
    }
    TextBox Browse(string label,string path,int y){
        Caption(options,label,y,28,11);
        var box=Put(options,new TextBox{Text=path,BackColor=surface,ForeColor=Color.White,BorderStyle=BorderStyle.FixedSingle,Font=new Font("Segoe UI",11)},22,y+37,452,32);
        Btn(options,"استعراض",484,y+31,104,false).Click+=(o,e)=>{
            using(var dialog=new FolderBrowserDialog{Description=label,SelectedPath=box.Text,ShowNewFolderButton=true})
                if(dialog.ShowDialog(this)==DialogResult.OK) box.Text=dialog.SelectedPath;
        };return box;
    }
    CheckBox Check(string text,int y){
        return Put(options,new CheckBox{Text=text,Checked=true,RightToLeft=RightToLeft.Yes},20,y,568,30);
    }
    public static string ExportSource(string parent){
        string dir=Path.Combine(parent,"Jellyfin-Source-"+Release.ToString(3));
        for(int i=2;Directory.Exists(dir)||File.Exists(dir);i++)dir=Path.Combine(parent,"Jellyfin-Source-"+Release.ToString(3)+"-"+i);
        var asm=Assembly.GetExecutingAssembly();
        var entries=asm.GetManifestResourceNames().Where(x=>x.StartsWith("SourceFile/",StringComparison.Ordinal)).ToArray();
        if(entries.Length==0)throw new IOException("Source resources are missing.");
        foreach(string key in entries){
            string relative=key.Substring("SourceFile/".Length);
            if(relative.Split('/').Any(x=>String.IsNullOrWhiteSpace(x)||x==".."||x=="."||x.IndexOfAny(Path.GetInvalidFileNameChars())>=0))
                throw new IOException("Invalid source entry.");
            string file=Path.Combine(dir,relative.Replace('/','\\'));
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            using(var data=asm.GetManifestResourceStream(key))
            using(var stream=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None))data.CopyTo(stream);
        }
        return dir;
    }
    void ChooseSource(){
        using(var picker=new FolderBrowserDialog{Description="اختر مكان حفظ كود البرنامج وملفات البناء والاختبارات",ShowNewFolderButton=true}){
            if(picker.ShowDialog(this)!=DialogResult.OK)return;
            try{
                string dir=ExportSource(picker.SelectedPath);
                MessageBox.Show(this,"تم استخراج السورس في مجلد مستقل\n"+dir,"Jellyfin Library",MessageBoxButtons.OK,MessageBoxIcon.Information);
            }catch(Exception e){MessageBox.Show(this,e.GetBaseException().Message,"Source",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
        }
    }
    public Wizard(){
        Text="Jellyfin Library  |  Setup  "+Release.ToString(3);Font=new Font("Segoe UI",11);BackColor=dark;ForeColor=Color.White;
        ClientSize=new Size(610,490);StartPosition=FormStartPosition.CenterScreen;FormBorderStyle=FormBorderStyle.FixedDialog;MaximizeBox=false;
        Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Put(this,new Label{Text="Jellyfin Library",Font=new Font("Segoe UI",16,FontStyle.Bold),ForeColor=blue},22,17,550,36);
        title=Caption(this,"",54,42,16);
        info=Caption(this,"",99,306,11);
        options=Put(this,new Panel{BackColor=dark},0,98,610,313);
        string[] roots=Detect();
        app=Browse("مجلد البرنامج",roots.FirstOrDefault()??Path.Combine(Local,"Programs","Jellyfin Library"),0);
        if(roots.Length>0){
            foreach(Control c in options.Controls)c.Visible=false;
            Caption(options,"اختر النسخة المثبتة التي تريد تحديثها",0,30,11);
            choices=Put(options,new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList,BackColor=surface,ForeColor=Color.White},22,40,566,32);
            choices.Items.AddRange(roots);choices.SelectedIndex=0;
            choices.SelectedIndexChanged+=(o,e)=>{app.Text=(string)choices.SelectedItem;CheckInstall();};
            Caption(options,"سيبقى البرنامج في مجلده الحالي مع الإعدادات والملفات والاختصارات نفسها.",85,72,11);
        }else if(!Saved) inbox=Browse("مجلد استقبال الحلقات والترجمات",Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),"Jellyfin Inbox"),76);
        else Caption(options,"وجدنا إعدادات سابقة. سنحتفظ بمجلدات الاستقبال واتصالات السيرفر.",82,65,11);
        desktop=Check("إنشاء اختصار على سطح المكتب",168);
        menu=Check("إضافة البرنامج إلى قائمة ابدأ",204);
        desktop.Visible=menu.Visible=roots.Length==0;
        repair=Check("إصلاح اختصارات سطح المكتب المعطّلة لهذا البرنامج",197);
        repair.Checked=false;repair.Visible=roots.Length>0 && Broken(Desk).Length>0;
        launch=Check("فتح البرنامج عند الانتهاء",240);
        next=Btn(this,"متابعة",420,427,168,true);
        back=Btn(this,"إلغاء",22,427,108,false);
        var export=Btn(this,"استخراج السورس",192,427,176,false);
        export.AccessibleName="استخراج السورس";
        export.Click+=(o,e)=>ChooseSource();
        next.Click+=(o,e)=>Advance();back.Click+=(o,e)=>{if(page==1)Page(0);else Close();};
        AcceptButton=next;CancelButton=back;Page(0);
    }
    void Page(int n){
        page=n;options.Visible=n==0;info.Visible=n!=0;
        title.Text=new[]{"إعداد البرنامج",updating?"تحديث البرنامج":"مراجعة خيارات التثبيت",current?"النسخة مثبتة بالفعل":updating?"اكتمل التحديث":"اكتمل التثبيت"}[n];
        next.Text=new[]{"متابعة",updating?"تحديث":"تثبيت","إنهاء"}[n];back.Visible=n!=2;back.Text=n==0?"إلغاء":"رجوع";
        if(n==0)CheckInstall();
    }
    static string PathFor(string input){
        string s=Environment.ExpandEnvironmentVariables(input.Trim().Trim('"'));
        if(!System.Text.RegularExpressions.Regex.IsMatch(s,@"^[a-zA-Z]:\\"))throw new Exception("اختر مسارًا محليًا كاملًا.");
        s=Path.GetFullPath(s).TrimEnd('\\');
        if(s.Length<4 || s.Length>205 || File.Exists(s)) throw new Exception("اختر مجلدًا فرعيًا صالحًا بمسار أقصر.");
        return s;
    }
    static bool Within(string a,string b){return (a+"\\").StartsWith(b+"\\",StringComparison.OrdinalIgnoreCase);}
    void Advance(){
        try{
            if(page==2){if(launch.Checked)Process.Start(new ProcessStartInfo(exe,""){WorkingDirectory=target});Close();return;}
            if(page==0){
                target=PathFor(app.Text);exe=Path.Combine(target,"Jellyfin-Library.exe");
                app.Text=target; CheckInstall();
                if(choices!=null&&!updating)throw new Exception("تغيّر مسار البرنامج. أعد فتح معالج التثبيت.");
                if(!updating&&File.Exists(exe))throw new Exception("ملف التشغيل الموجود غير معروف. اختر مجلدًا آخر.");
                if(updating){
                    folder=null;
                    info.Text="\u200E"+target+"\n\n"+(current?"هذه النسخة مطابقة للنسخة الموجودة في ملف التثبيت. لن تتغير ملفات البرنامج.":"سيُستبدل ملف التشغيل فقط مع الاحتفاظ بنسخة احتياطية بجانبه. لن تتغير إعدادات السيرفر أو الاختصارات أو مجلدات الوسائط.");
                    info.Text=Versions(target)+"\n\n"+info.Text;
                    if(repair.Checked)info.Text+="\n\nإصلاح الاختصارات التالية لتفتح المسار أعلاه\n"+String.Join(", ",Broken(Desk).Select(f=>Path.GetFileName(f)));
                    Page(1);next.Text=current?(repair.Checked?"إصلاح الاختصار":"متابعة"):"تحديث";return;
                }
                folder=Saved?null:PathFor(inbox.Text);
                if(!Saved && (Within(folder,target)||Within(target,folder)))throw new Exception("اختر مجلدين منفصلين للتثبيت والاستقبال.");
                if(!Saved && Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
                    throw new Exception("اختر مجلد استقبال فارغًا حتى لا تُفرز ملفاتك القديمة تلقائيًا.");
                info.Text="مكان البرنامج\n\u200E"+target+"\n\n"+(Saved?"سيحتفظ البرنامج بإعداداتك الحالية.":"مجلد الاستقبال\n\u200E"+folder)+
                    "\n\n"+(desktop.Checked?"✓ اختصار سطح المكتب\n":"")+(menu.Checked?"✓ قائمة ابدأ\n":"")+(launch.Checked?"✓ فتح البرنامج بعد التثبيت\n":"")+(File.Exists(exe)?"سيُحفظ ملف التشغيل السابق في نسخة احتياطية.":"");
                Page(1);return;
            }
            if(Process.GetProcessesByName("Jellyfin-Library").Length>0)throw new Exception("أغلق البرنامج بعد انتهاء عمليات النقل ثم أعد المحاولة.");
            next.Enabled=false;
            if(updating!=Known(target)||(!updating&&File.Exists(exe)))throw new Exception("تغيّر مجلد البرنامج. أعد تشغيل معالج التثبيت.");
            if(updating){
                if(Newer(target))throw new Exception("لا يمكن تثبيت إصدار أقدم.");
                if(!current)Install(target,null);
                if(repair.Checked)RepairLinks(Desk,target);
            }
            else Install(target,folder,desktop.Checked?Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory):null,menu.Checked?Environment.GetFolderPath(Environment.SpecialFolder.Programs):null);
            try{Directory.CreateDirectory(State);File.WriteAllText(LocationFile,target);}catch(IOException){}catch(UnauthorizedAccessException){}
            info.Text=(updating?"تم تحديث البرنامج في مكانه. احتفظنا بالنسخة السابقة والإعدادات والاختصارات.":"تم تثبيت البرنامج بنجاح.")+"\n\n\u200E"+target;
            if(current)info.Text=repair.Checked?"تم إصلاح الاختصارات.":"النسخة المثبتة مطابقة. لم تتغير الملفات.";
            Page(2);
        }catch(Exception e){MessageBox.Show(this,e.GetBaseException().Message,"Jellyfin Library",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
        finally{next.Enabled=!(page==0 && updating && Newer(app.Text));}
    }
    public static void Install(string root,string files,params string[] links){
        if(Known(root)&&Newer(root))throw new InvalidOperationException("رفض تثبيت نسخة أقدم.");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root,"Logs"));
        if(files!=null)foreach(string name in new[]{"REPLACE","UNFOUND","ALREADY THERE"})Directory.CreateDirectory(Path.Combine(files,name));
        var undo=new Stack<Action>();
        string exe=Path.Combine(root,"Jellyfin-Library.exe");
        try{
            Save(exe,Payload(),undo);
            if(files!=null)Save(Path.Combine(root,"FirstInbox.txt"),Encoding.UTF8.GetBytes(files),undo);
            foreach(string dir in links.Where(d=>d!=null).Distinct()){
                if(String.IsNullOrWhiteSpace(dir))throw new IOException("تعذر تحديد مجلد الاختصار.");
                Directory.CreateDirectory(dir);
                string path=Path.Combine(dir,"Jellyfin Library.lnk");
                for(int i=2;File.Exists(path);i++){
                    dynamic existing=Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
                    if(String.Equals((string)existing.CreateShortcut(path).TargetPath,exe,StringComparison.OrdinalIgnoreCase)){path=null;break;}
                    path=Path.Combine(dir,"Jellyfin Library ("+i+").lnk");
                }
                if(path==null)continue;
                dynamic shell=Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
                dynamic link=shell.CreateShortcut(path);
                link.TargetPath=exe;link.WorkingDirectory=root;link.IconLocation=exe+",0";link.Arguments="";link.Save();
                if(!File.Exists(path))throw new IOException("تعذر حفظ الاختصار.");
                string created=path;undo.Push(()=>File.Delete(created));
            }
        }catch{foreach(var reverse in undo){try{reverse();}catch{}}throw;}
    }
    static void Save(string path,byte[] bytes,Stack<Action> undo){
        string tmp=path+Guid.NewGuid().ToString("N")+".tmp";
        try{
            File.WriteAllBytes(tmp,bytes);
            if(File.Exists(path)){
                if(File.ReadAllBytes(path).SequenceEqual(bytes))return;
                string backup=path+"."+Guid.NewGuid().ToString("N")+".bak";
                File.Replace(tmp,path,backup);undo.Push(()=>File.Replace(backup,path,null));
            }else{File.Move(tmp,path);undo.Push(()=>File.Delete(path));}
        }finally{File.Delete(tmp);}
    }
}
