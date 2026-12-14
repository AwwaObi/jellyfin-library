using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

// No dependency on a speech service. All timestamps are measured against the video timeline.
public static class SubtitleTiming
{
    static readonly CultureInfo CI = CultureInfo.InvariantCulture;
    const int Hz = 20;
    const int Radius = Hz * 180;
    sealed class Cue { public double A,B; public Match M; }
    sealed class Document
    {
        public string Text;
        public bool Ass;
        public List<Cue> Lines = new List<Cue>();
        public Encoding Codec;
        static readonly Regex Srt = new Regex(@"(?m)^[ \t]*(?<a>\d{1,3}:[0-5]\d:[0-5]\d[.,]\d{1,3})[ \t]*-->[ \t]*(?<b>\d{1,3}:[0-5]\d:[0-5]\d[.,]\d{1,3})(?=\s|$)");
        static readonly Regex Dialogue = new Regex(@"(?im)^[ \t]*Dialogue:[ \t]*\d+,[ \t]*(?<a>\d{1,3}:[0-5]\d:[0-5]\d\.\d{1,3}),[ \t]*(?<b>\d{1,3}:[0-5]\d:[0-5]\d\.\d{1,3})(?=,)");
        static double Seconds(string s)
        {
            var t=s.Replace(',','.').Split(':');
            return int.Parse(t[0])*3600+int.Parse(t[1])*60+double.Parse(t[2],CI);
        }
        public Document(string text,bool ass)
        {
            Text=text; Ass=ass;
            foreach(Match m in (ass?Dialogue:Srt).Matches(text)) {
                double a=Seconds(m.Groups["a"].Value), b=Seconds(m.Groups["b"].Value);
                if(b<=a) throw new InvalidDataException("Empty or reversed cue.");
                Lines.Add(new Cue { A=a,B=b,M=m });
            }
            if(Lines.Count==0 || Lines.Count!=Regex.Matches(text,ass?@"(?im)^[ \t]*Dialogue:":@"(?m)^[^\r\n]*-->").Count)
                throw new InvalidDataException("Invalid or incomplete subtitle timestamps.");
        }
        public static Document Load(string path)
        {
            if(new FileInfo(path).Length>16000000) throw new InvalidDataException("Subtitle exceeds 16 MB.");
            byte[] b=File.ReadAllBytes(path);
            Encoding e=new UTF8Encoding(false,true); int offset=0;
            if(b.Length>=3 && b[0]==239 && b[1]==187 && b[2]==191) { e=new UTF8Encoding(true,true); offset=3; }
            else if(b.Length>=2 && b[0]==255 && b[1]==254) { e=new UnicodeEncoding(false,true,true); offset=2; }
            else if(b.Length>=2 && b[0]==254 && b[1]==255) { e=new UnicodeEncoding(true,true,true); offset=2; }
            string t;
            try { t=e.GetString(b,offset,b.Length-offset); }
            catch(DecoderFallbackException) {
                if(offset!=0) throw;
                e=Encoding.GetEncoding(1256); t=e.GetString(b);
                if(!e.GetBytes(t).SequenceEqual(b)) throw new InvalidDataException("Unknown encoding.");
            }
            return new Document(t,path.EndsWith(".ass",StringComparison.OrdinalIgnoreCase)) { Codec=e };
        }
        string Stamp(double s,Group original)
        {
            int unit=Ass?100:1000, ticks=(int)Math.Round(s*unit);
            int whole=ticks/unit;
            return (whole/3600).ToString(Ass?"0":"00",CI)+":"+((whole/60)%60).ToString("00",CI)+":"+
                (whole%60).ToString("00",CI)+(original.Value.Contains(",")?",":".")+(ticks%unit).ToString(Ass?"00":"000",CI);
        }
        public void Render(Model fit,double duration,string output)
        {
            var result=new StringBuilder(); int index=0;
            double previous=double.NegativeInfinity;
            foreach(var c in Lines.OrderBy(x=>x.A)) {
                double a=fit.Map(c.A);
                if(a<previous-.001) throw new InvalidDataException("Cut would reverse cue order.");
                previous=a;
            }
            foreach(var c in Lines) {
                double a=fit.Map(c.A), b=a+(c.B-c.A)*fit.Scale;
                if(a<-.001 || b>duration+.10 || b<=a || fit.Crosses(c.A,c.B))
                    throw new InvalidDataException("A cue crosses the cut or video bounds.");
                var ga=c.M.Groups["a"]; var gb=c.M.Groups["b"];
                result.Append(Text,index,ga.Index-index).Append(Stamp(a,ga));
                index=ga.Index+ga.Length;
                result.Append(Text,index,gb.Index-index).Append(Stamp(b,gb));
                index=gb.Index+gb.Length;
            }
            result.Append(Text,index,Text.Length-index);
            var check=new Document(result.ToString(),Ass);
            if(check.Lines.Count!=Lines.Count) throw new InvalidDataException("Cue count changed.");
            if(!String.IsNullOrEmpty(output)) File.WriteAllText(output,check.Text,Codec);
        }
    }
    static string Quote(string p) { if(p.Contains("\"")) throw new ArgumentException("Invalid path."); return "\""+p+"\""; }
    static string Run(string exe,string arguments,int timeout,Action<string> consume=null)
    {
        if(!File.Exists(exe)) throw new FileNotFoundException("Install FFmpeg and ffprobe or add them to PATH.");
        var start=new ProcessStartInfo(exe,arguments) { UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8 };
        using(var p=Process.Start(start)) {
            var stdout=consume==null?p.StandardOutput.ReadToEndAsync():Task.Run<string>(()=>{
                string line;
                while((line=p.StandardOutput.ReadLine())!=null)consume(line);
                return "";
            });
            var stderr=p.StandardError.ReadToEndAsync();
            if(!p.WaitForExit(timeout*1000)) { try { p.Kill(); } catch {} throw new TimeoutException("Media analysis timed out."); }
            Task.WaitAll(stdout,stderr);
            if(p.ExitCode!=0) throw new InvalidDataException("Could not decode media. "+stderr.Result.Split('\n')[0].Trim());
            return stdout.Result;
        }
    }
    public class StreamInfo { public int index; public string codec_name,codec_type; public Dictionary<string,int> disposition; public Dictionary<string,string> tags; }
    public class Metadata { public StreamInfo[] streams; public Dictionary<string,string> format; }
    static bool Flag(StreamInfo s,string key) { return s.disposition!=null && s.disposition.ContainsKey(key) && s.disposition[key]!=0; }
    static string Tag(StreamInfo s,string key) { return s.tags!=null && s.tags.ContainsKey(key)?s.tags[key]:""; }
    sealed class Reference
    {
        public double Duration;
        public string Path,Exe,Key;
        public List<StreamInfo> Tracks;
        public StreamInfo Audio;
        public List<Signal> Signals=new List<Signal>();
        public Reference(string path,string exe,string probe,string key)
        {
            Key=key; Exe=exe; Path=path;
            var meta=new JavaScriptSerializer().Deserialize<Metadata>(Run(probe,"-v error -show_entries format=duration:stream=index,codec_name,codec_type:stream_tags=language,title:stream_disposition=default,forced,comment -of json "+Quote(path),60));
            if(meta.format==null || !meta.format.ContainsKey("duration") || !double.TryParse(meta.format["duration"],NumberStyles.Float,CI,out Duration) || !(Duration>0 && Duration<28800))
                throw new InvalidDataException("Video duration is unknown or unsupported.");
            Tracks=meta.streams.Where(s=>s.codec_type=="subtitle" && !Flag(s,"forced") &&
                Regex.IsMatch(s.codec_name,"^(subrip|ass|ssa|webvtt|mov_text|text)$") &&
                !Regex.IsMatch(Tag(s,"title"),@"(?i)\b(signs?|songs?|forced|commentary|karaoke)\b"))
                .OrderByDescending(s=>Tag(s,"language")=="ara"?4:Tag(s,"language")=="eng"?3:Flag(s,"default")?2:1).Take(2).ToList();
            Audio=meta.streams.Where(s=>s.codec_type=="audio" && !Flag(s,"comment") && !Regex.IsMatch(Tag(s,"title"),"(?i)commentary"))
                .OrderByDescending(s=>Flag(s,"default")).FirstOrDefault();
        }
        // Cache timing features only, keyed by video path, length, last write time and stream.
        // Bounded reads also make a truncated entry equivalent to a cache miss.
        string CachePath(int stream)
        {
            if(String.IsNullOrEmpty(CacheDirectory)) return null;
            using(var sha=System.Security.Cryptography.SHA256.Create())
                return System.IO.Path.Combine(CacheDirectory, BitConverter.ToString(sha.ComputeHash(
                    Encoding.UTF8.GetBytes("v1|"+Key+"|"+stream))).Replace("-","")+".timing");
        }
        Signal ReadSignal(int stream,string name,bool audio)
        {
            string path=CachePath(stream);
            if(path==null || !File.Exists(path)) return null;
            try {
                if(File.GetLastWriteTimeUtc(path)<DateTime.UtcNow.AddDays(-7)) return null;
                using(var input=File.OpenRead(path))
                using(var zip=new System.IO.Compression.GZipStream(input,System.IO.Compression.CompressionMode.Decompress))
                using(var r=new BinaryReader(zip)) {
                    var sig=new Signal(Duration,name,audio);
                    if(r.ReadInt32()!=sig.Start.Length) return null;
                    for(int i=0;i<sig.Start.Length;i++) {
                        sig.Start[i]=r.ReadByte()/255.0;
                        sig.End[i]=r.ReadByte()/255.0;
                        byte v=r.ReadByte();
                        if(v>1) return null;
                        sig.Sum[i+1]=sig.Sum[i]+v;
                    }
                    if(r.ReadInt32()!=1234567 || zip.ReadByte()!=-1) return null;
                    return sig;
                }
            } catch(IOException) {} catch(InvalidDataException) {} catch(UnauthorizedAccessException) {}
            return null;
        }
        void SaveSignal(int stream,Signal sig)
        {
            string path=CachePath(stream);
            if(path==null) return;
            string tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try {
                var dir=Directory.CreateDirectory(CacheDirectory);
                using(var output=File.Open(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                using(var zip=new System.IO.Compression.GZipStream(output,System.IO.Compression.CompressionMode.Compress))
                using(var w=new BinaryWriter(zip)) {
                    w.Write(sig.Start.Length);
                    for(int i=0;i<sig.Start.Length;i++) {
                        w.Write((byte)Math.Round(sig.Start[i]*255));
                        w.Write((byte)Math.Round(sig.End[i]*255));
                        w.Write((byte)(sig.Sum[i+1]-sig.Sum[i]));
                    }
                    w.Write(1234567);
                }
                if(File.Exists(path)) File.Delete(path);
                File.Move(tmp,path);
                long total=0;
                foreach(var f in dir.GetFiles("*.timing").OrderByDescending(x=>x.LastWriteTimeUtc)) {
                    if(!Regex.IsMatch(f.Name,@"^[0-9A-F]{64}\.timing$")) continue;
                    total+=f.Length;
                    if(total>64*1024*1024 || f.LastWriteTimeUtc<DateTime.UtcNow.AddDays(-7)) f.Delete();
                }
            } catch(IOException) {} catch(UnauthorizedAccessException) {}
            finally { try { File.Delete(tmp); } catch(IOException) {} catch(UnauthorizedAccessException) {} }
        }

        public IEnumerable<Signal> Sources()
        {
            foreach(var cached in Signals) yield return cached;
            while(Tracks.Count>0) {
                var t=Tracks[0]; Tracks.RemoveAt(0);
                string name="embedded "+Tag(t,"language")+" #"+t.index;
                Signal sig=ReadSignal(t.index,name,false);
                if(sig!=null) { Signals.Add(sig); yield return sig; continue; }
                try {
                    string text=Run(Exe,"-nostdin -v error -i "+Quote(Path)+" -map 0:"+t.index+" -f srt pipe:1",240);
                    var doc=new Document(text,false);
                    if(doc.Lines.Count<12) continue;
                    sig=new Signal(Duration,name,doc.Lines);
                    SaveSignal(t.index,sig);
                } catch(InvalidDataException) { continue; }
                Signals.Add(sig); yield return sig;
            }
            if(Audio!=null) {
                // Band-limited energy in 50 ms frames. Exclude weak or ambiguous matches during fitting.
                string name="audio #"+Audio.index;
                Signal sig=ReadSignal(Audio.index,name,true);
                if(sig==null) {
                var energy=new Energy(Duration);
                Run(Exe,"-nostdin -v error -i "+Quote(Path)+" -map 0:"+Audio.index+
                    " -af \"aresample=8000,aformat=channel_layouts=mono,highpass=f=250,lowpass=f=3400,asetnsamples=n=400,astats=metadata=1:reset=1:measure_perchannel=none:measure_overall=RMS_level,ametadata=print:key=lavfi.astats.Overall.RMS_level:file=-\" -f null -",480,energy.Read);
                sig=new Signal(Duration,name,energy.Db);
                SaveSignal(Audio.index,sig);
                }
                Signals.Add(sig); Audio=null; yield return sig;
            }
        }
    }
    sealed class Energy {
        public readonly double[] Db;
        int at=-1;
        public Energy(double duration){Db=Enumerable.Repeat(-100.0,(int)Math.Ceiling(duration*Hz)+2).ToArray();}
        public void Read(string line){
            int n=line.IndexOf("pts_time:",StringComparison.Ordinal);double v;
            if(n>=0)at=double.TryParse(line.Substring(n+9).Trim(),NumberStyles.Float,CI,out v)?Tick(v):-1;
            else if(at>=0 && at<Db.Length && line.Contains("RMS_level=") && double.TryParse(line.Substring(line.IndexOf('=')+1).Trim(),NumberStyles.Float,CI,out v))Db[at]=Math.Max(-100,v);
        }
    }
    sealed class Signal
    {
        public string Name;
        public bool Audio;
        public double[] Start,End,Sum;
        void Init(double duration,string name) { Name=name; Start=new double[(int)Math.Ceiling(duration*Hz)+2]; End=new double[Start.Length]; Sum=new double[Start.Length+1]; }
        void Edge(double[] arr,int at)
        {
            for(int i=-10;i<=10;i++) if(at+i>=0 && at+i<arr.Length)
                arr[at+i]=Math.Max(arr[at+i],Math.Exp(-i*i/(Audio?32.0:16.0)));
        }
        public Signal(double duration,string name,bool audio) { Audio=audio; Init(duration,name); }
        public Signal(double duration,string name,List<Cue> cues)
        {
            Init(duration,name);
            foreach(var c in cues) {
                int a=Tick(c.A),b=Tick(c.B);
                if(b-a<4 || b-a>300) continue;
                Edge(Start,a); Edge(End,b);
                for(int i=a;i<b && i<Start.Length;i++) Sum[i+1]=1;
            }
            for(int i=1;i<Sum.Length;i++) Sum[i]+=Sum[i-1];
        }
        public Signal(double duration,string name,double[] db)
        {
            Audio=true; Init(duration,name);
            bool active=false;
            for(int k=0;k<db.Length;k+=200) {
                int first=Math.Max(0,k-200);
                var local=new double[Math.Min(600,db.Length-first)];
                Array.Copy(db,first,local,0,local.Length); Array.Sort(local);
                double floor=local[local.Length/5], loud=local[local.Length*9/10];
                double threshold=Math.Max(-60,Math.Max(loud-16,floor+(loud-floor)*.38));
                for(int i=k;i<Math.Min(db.Length,k+200);i++) {
                    bool on=db[i]>threshold;
                    if(on!=active) Edge(on?Start:End,i);
                    active=on;
                    Sum[i+1]=Sum[i]+(on?1:0);
                }
            }
            if(Sum.Last()<Hz*5) throw new InvalidDataException("No usable audio activity.");
        }
        public double Score(int a,int b)
        {
            if(a<0 || b>=Start.Length || a>=b) return -1;
            double inside=(Sum[b]-Sum[a])/(b-a);
            int l=Math.Max(0,a-8),r=Math.Min(Start.Length,b+8);
            double outside=(Sum[a]-Sum[l]+Sum[r]-Sum[b])/Math.Max(1,a-l+r-b);
            return Audio ? .25*(Start[a]+End[b])+.5*(inside-outside)
                         : .42*Start[a]+.32*End[b]+.26*(inside-outside);
        }
    }
    static int Tick(double seconds) { return (int)Math.Round(seconds*Hz); }
    sealed class Model
    {
        public double Scale=1, Left,Right,Cut=double.PositiveInfinity,Quality,Rank=-1;
        public double[] Breaks,Offsets;
        public bool Crosses(double a,double b){
            if(Breaks==null)return a<Cut && b>Cut+.01;
            return Breaks.Any(t=>a<t && b>t+.01);
        }
        public double Map(double t) {
            if(Breaks==null)return t*Scale+(t<Cut?Left:Right);
            int k=0;while(k<Breaks.Length&&t>=Breaks[k])k++;
            return t*Scale+Offsets[k];
        }
        public string Summary() {
            if(Breaks!=null)return string.Join(" then ",Offsets.Select((off,i)=>off.ToString("+0.000;-0.000;0.000",CI)+" s"+(i==0?"":" at "+Stamp(Breaks[i-1]))));
            return Left.ToString("+0.000;-0.000;0.000",CI)+" s"+
                (double.IsInfinity(Cut)?"":" then "+Right.ToString("+0.000;-0.000;0.000",CI)+" s at "+TimeSpan.FromSeconds(Cut).ToString(@"hh\:mm\:ss"))+
                (Scale==1?"":" | rate "+Scale.ToString("0.000000",CI));
        }
    }
    // Compare a single delay with a change at a dialogue gap, at each common playback rate.
    // Running prefix/suffix maxima avoid trying every pair of offsets.
    static Model Fit(Signal s,List<Cue> lines)
    {
        int n=lines.Count;
        if(n<12 || lines.Last().A-lines.First().A<25) return null;
        Model best=new Model();
        double[] rates={1,1.001,1/1.001,24.0/25,25.0/24,24000.0/25025,25025.0/24000};
        foreach(double scale in rates) {
            if(scale!=1 && Math.Abs(scale-1)*(lines.Last().A-lines.First().A)<.45) continue;
            var a=lines.Select(x=>Tick(x.A*scale)).ToArray();
            var b=lines.Select(x=>Tick(x.B*scale)).ToArray();
            var left=new double[n+1]; var right=new double[n+1];
            var di=new int[n+1]; var dj=new int[n+1]; var prefix=new double[n+1];
            for(int d=-Radius;d<=Radius;d++) {
                for(int i=0;i<n;i++) {
                    double score=prefix[i+1]=prefix[i]+s.Score(a[i]+d,b[i]+d);
                    if(score>left[i+1]) { left[i+1]=score;di[i+1]=d; }
                }
                for(int i=0;i<n;i++) {
                    double score=prefix[n]-prefix[i];
                    if(score>right[i]) { right[i]=score;dj[i]=d; }
                }
            }
            double penalty=scale==1?0:.035;
            if(left[n]/n-penalty>best.Rank)
                best=new Model { Scale=scale,Left=di[n]/(double)Hz,Quality=left[n]/n,Rank=left[n]/n-penalty };
            for(int i=10;i<=n-10;i++) {
                if(Math.Abs(di[i]-dj[i])<Hz || lines[i].A-lines[i-1].B<.1) continue;
                if((lines[i].A-lines[i-1].B)*scale+(dj[i]-di[i])/(double)Hz<0) continue;
                double quality=(left[i]+right[i])/n, rank=quality-penalty-Math.Max(.018,3.0/n);
                if(rank<=best.Rank || Math.Min(left[i]/i,right[i]/(n-i))<(s.Audio?.30:.40)) continue;
                best=new Model {Scale=scale,Left=di[i]/(double)Hz,Right=dj[i]/(double)Hz,
                    Cut=(lines[i-1].B+lines[i].A)/2,Quality=quality,Rank=rank};
            }
        }
        if(best.Quality<(s.Audio?.31:.43)) return null;
        foreach(var seg in lines.GroupBy(x=>x.A<best.Cut)) {
            var group=seg.ToArray();
            int offset=Tick(seg.Key?best.Left:best.Right);
            if(Math.Abs(offset)==Radius) return null;
            var a=group.Select(c=>Tick(c.A*best.Scale)).ToArray();
            var b=group.Select(c=>Tick(c.B*best.Scale)).ToArray();
            double winner=0,other=-1;
            int good=0;
            for(int k=0;k<a.Length;k++) {
                double sc=s.Score(a[k]+offset,b[k]+offset);
                winner+=sc; if(sc>(s.Audio?.27:.36)) good++;
            }
            if(good<group.Length*.53) return null;
            for(int d=-Radius;d<=Radius;d++) {
                if(Math.Abs(d-offset)<Hz) continue;
                double val=0;
                for(int k=0;k<a.Length;k++) val+=s.Score(a[k]+d,b[k]+d);
                other=Math.Max(other,val);
            }
            if((winner-other)/group.Length<(s.Audio?.075:.09)) return null;
            // Reject an unsupported initial/final region instead of dragging it with the majority.
            int window=Math.Max(8,Math.Min(24,a.Length/3));
            for(int start=0;start+window<=a.Length;start+=Math.Max(1,window/2)) {
                double avg=0;
                for(int k=start;k<start+window;k++) avg+=s.Score(a[k]+offset,b[k]+offset);
                if(avg/window<(s.Audio?.10:.15)) return null;
            }
        }
        return best;
    }
    // Multiple cuts require independent evidence on every segment of an embedded track.
    static Model Multiple(Signal src,List<Cue> cues) {
        int n=cues.Count;
        if(src.Audio||n<45)return null;
        var candidates=new HashSet<int>();
        for(int first=0;first+14<=n;first+=7){
            double high=0;int winner=0;
            for(int d=1-Radius;d<Radius;d+=2){
                double score=0;
                for(int k=first;k<first+14;k++)score+=src.Score(Tick(cues[k].A)+d,Tick(cues[k].B)+d);
                if(score>high){high=score;winner=d;}
            }
            if(high>7)for(int j=-1;j<=1;j++)candidates.Add(winner+j);
            if(candidates.Count>36)return null;
        }
        var shifts=candidates.OrderBy(v=>v).ToArray();
        if(shifts.Length<3)return null;
        var prefix=new double[shifts.Length,n+1];
        for(int j=0;j<shifts.Length;j++)for(int i=0;i<n;i++)
            prefix[j,i+1]=prefix[j,i]+src.Score(Tick(cues[i].A)+shifts[j],Tick(cues[i].B)+shifts[j]);
        var total=Enumerable.Repeat(double.NegativeInfinity,n+1).ToArray();
        total[0]=0;var prev=new int[n+1];var delta=new int[n+1];
        for(int end=14;end<=n;end++){
            for(int start=0;start<=end-14;start++){
                if(double.IsNegativeInfinity(total[start]))continue;
                if(start>0 && cues[start].A-cues[start-1].B<.15)continue;
                for(int j=0;j<shifts.Length;j++){
                    if(start>0 && (Math.Abs(delta[start]-shifts[j])<Hz || cues[start].A-cues[start-1].B+(shifts[j]-delta[start])/(double)Hz<0))continue;
                    double score=prefix[j,end]-prefix[j,start];
                    if(score<.55*(end-start))continue;
                    double rank=total[start]+score-5;
                    if(rank>total[end]){total[end]=rank;prev[end]=start;delta[end]=shifts[j];}
                }
            }
        }
        if(double.IsNegativeInfinity(total[n]))return null;
        var cuts=new List<double>();var offsets=new List<double>();
        for(int end=n;end>0;end=prev[end]){
            int start=prev[end];
            if(offsets.Count>=6)return null;
            var local=Fit(src,cues.GetRange(start,end-start));
            if(local==null||local.Scale!=1||!double.IsInfinity(local.Cut)||Tick(local.Left)!=delta[end]||local.Quality<.55)return null;
            offsets.Insert(0,local.Left);
            if(start>0)cuts.Insert(0,(cues[start-1].B+cues[start].A)/2);
        }
        return cuts.Count<2?null:new Model{Breaks=cuts.ToArray(),Offsets=offsets.ToArray()};
    }
    static string Stamp(double t){return TimeSpan.FromSeconds(Math.Max(0,t)).ToString(@"hh\:mm\:ss\.fff");}
    static string Samples(Model model,List<Cue> lines,Signal source){
        var result=new List<string>();
        string[] zones={"Start","Middle","End"};
        for(int z=0;z<3;z++){
            var cue=lines[z*(lines.Count-1)/2];
            double mapped=model.Map(cue.A);
            result.Add(zones[z]+" "+Stamp(cue.A)+" -> "+Stamp(mapped));
        }
        if(source!=null){
            var weak=new List<string>();
            for(int i=0;i<lines.Count;i+=10){
                var window=lines.Skip(i).Take(10).ToArray();
                double score=window.Average(c=>source.Score(Tick(model.Map(c.A)),Tick(model.Map(c.A)+(c.B-c.A)*model.Scale)));
                if(score<(source.Audio?.26:.36))weak.Add(Stamp(window[0].A));
            }
            if(weak.Count>0)result.Add("Review near "+String.Join(", ",weak.Take(5)));
        }
        return " | "+String.Join(" | ",result);
    }
    static Reference cache;
    public static string CacheDirectory { get; set; }
    public static string Analyze(string video,string subtitle,string output,string ffmpeg,string ffprobe,int delayMs)
    {
        var doc=Document.Load(subtitle);
        var f=new FileInfo(video);
        string key=video+"|"+f.Length+"|"+f.LastWriteTimeUtc.Ticks;
        if(cache==null || cache.Key!=key) cache=new Reference(video,ffmpeg,ffprobe,key);
        if(delayMs!=0) {
            var manual=new Model { Left=delayMs/1000.0 };
            doc.Render(manual,cache.Duration,output);
            return "Manual "+manual.Summary()+Samples(manual,doc.Lines.OrderBy(x=>x.A).ToList(),null);
        }
        var clean=doc.Lines.Where(c=>c.B-c.A>=.35 && c.B-c.A<=12).OrderBy(c=>c.A)
            .GroupBy(c=>Tick(c.A)).Select(g=>g.First()).ToList();
        if(clean.Count<12) throw new InvalidDataException("Too few dialogue cues. Use manual timing.");
        if(clean.Count>2400) clean=clean.Where((c,i)=>i%(int)Math.Ceiling(clean.Count/2400.0)==0).ToList();
        var reasons=new List<string>();
        foreach(var src in cache.Sources()) {
            var fit=Fit(src,clean)??Multiple(src,clean);
            if(fit==null){
                // A rejected fit never writes output. Report time ranges where local evidence is weak.
                var regions=new List<string>();
                for(int z=0;z<3 && clean.Count>=36;z++){
                    var subset=clean.Skip(z*clean.Count/3).Take((z+1)*clean.Count/3-z*clean.Count/3).ToList();
                    if(Fit(src,subset)==null)regions.Add(Stamp(subset[0].A));
                }
                reasons.Add(src.Name+(regions.Count==0?" (no consistent whole-episode fit)":" weak near "+String.Join(", ",regions)));
                continue;
            }
            bool same=fit.Breaks==null && fit.Scale==1 && double.IsInfinity(fit.Cut) && Math.Abs(fit.Left)<(src.Audio?.20:.10);
            if(same) fit.Left=0;
            doc.Render(fit,cache.Duration,same?null:output);
            return (same?"Unchanged":fit.Summary())+" | "+src.Name+" | "+doc.Lines.Count+" cues"+Samples(fit,clean,src);
        }
        throw new InvalidDataException("No reliable alignment. Check the episode or use manual timing. "+String.Join(" | ",reasons));
    }
}
