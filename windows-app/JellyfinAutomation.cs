using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

// Plain-text logs in a folder on the Desktop, easy to find and to send: each sort with a problem (or any
// other error) gets its own file, named by date and time. Only the newest KeepFiles are kept.
internal static class AppLog
{
    private static readonly object Gate = new object();
    private const int KeepFiles = 20;
    private const string TimeFormat = "yyyy-MM-dd HH-mm-ss";

    public static string Folder { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Jellyfin Library Logs"); } }

    // Each entry as it is written, for the app's Log tab.
    public static event Action<string> Written;

    public static void Write(string title, string details = null)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Folder);
                MoveOldSingleLog();
                string kind = new string(title.Split(new[] { " on ", " (" }, StringSplitOptions.None)[0]
                    .Where(c => char.IsLetterOrDigit(c) || c == ' ' || c == '-').ToArray()).Trim();
                if (kind.Length > 40) kind = kind.Substring(0, 40).Trim();
                string stem = DateTime.Now.ToString(TimeFormat) + " - " + (kind.Length > 0 ? kind : "Log");
                string path = Path.Combine(Folder, stem + ".txt");
                for (int number = 2; File.Exists(path); number++) path = Path.Combine(Folder, stem + " (" + number + ").txt");
                var text = new StringBuilder();
                text.AppendLine("[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + title);
                if (!string.IsNullOrWhiteSpace(details))
                    foreach (string line in details.Replace("\r\n", "\n").Split('\n'))
                        if (line.Trim().Length > 0) text.AppendLine("    " + line.TrimEnd());
                File.WriteAllText(path, text.ToString(), Encoding.UTF8);
                Prune();
                var written = Written;
                if (written != null) written(text.ToString());
            }
        }
        catch (Exception) { }
    }

    // Only files this class named (they start with a date and time) are ever deleted.
    private static void Prune()
    {
        DateTime stamp;
        var logs = new DirectoryInfo(Folder).GetFiles("*.txt")
            .Where(file => file.Name.Length > TimeFormat.Length &&
                DateTime.TryParseExact(file.Name.Substring(0, TimeFormat.Length), TimeFormat, null, System.Globalization.DateTimeStyles.None, out stamp))
            // Write time, not creation time: Windows gives a file that reuses a just-deleted name the old creation time.
            .OrderByDescending(file => file.LastWriteTimeUtc).Skip(KeepFiles).ToList();
        foreach (var file in logs) { try { file.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    // The single log of earlier versions goes into the folder once, under its own name (never deleted).
    private static void MoveOldSingleLog()
    {
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        foreach (string name in new[] { "Jellyfin Library - Log.txt", "Jellyfin Library - Log (older).txt" })
        {
            string old = Path.Combine(desktop, name);
            string target = Path.Combine(Folder, "Earlier log - " + name);
            if (File.Exists(old) && !File.Exists(target)) { try { File.Move(old, target); } catch (IOException) { } }
        }
    }
}

// A second name for a file on the same NTFS drive: instant, and no extra disk space.
internal static class FileLinks
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string newName, string existingName, IntPtr securityAttributes);

    public static bool TryHardLink(string existing, string link)
    {
        try
        {
            string from = Path.GetPathRoot(Path.GetFullPath(existing)), to = Path.GetPathRoot(Path.GetFullPath(link));
            if (from.StartsWith(@"\\", StringComparison.Ordinal) || !string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) return false;
            return CreateHardLink(link, existing, IntPtr.Zero);
        }
        catch (Exception) { return false; }
    }
}

// Signs Windows in to the Samba shares and remembers the sign-in in Windows Credential Manager.
internal static class ShareAccess
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NetResource
    {
        public int Scope, Type, DisplayType, Usage;
        public string LocalName, RemoteName, Comment, Provider;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public int Flags, Type;
        public string TargetName, Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist, AttributeCount;
        public IntPtr Attributes;
        public string TargetAlias, UserName;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetAddConnection2(ref NetResource resource, string password, string user, int flags);
    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetCancelConnection2(string name, int flags, bool force);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref Credential credential, int flags);

    public static void SaveCredential(string host, string user, string password)
    {
        byte[] secret = Encoding.Unicode.GetBytes(password);
        IntPtr blob = Marshal.AllocCoTaskMem(Math.Max(1, secret.Length));
        try
        {
            Marshal.Copy(secret, 0, blob, secret.Length);
            // Type 2 = a Windows (SMB) sign-in for this server; Persist 2 = kept for this user on this PC.
            var credential = new Credential {
                Type = 2, TargetName = host, CredentialBlobSize = secret.Length, CredentialBlob = blob, Persist = 2, UserName = user
            };
            if (!CredWrite(ref credential, 0))
                throw new InvalidOperationException("Windows could not save the sign-in (error " + Marshal.GetLastWin32Error() + ").");
        }
        finally
        {
            Marshal.Copy(new byte[secret.Length], 0, blob, secret.Length);
            Marshal.FreeCoTaskMem(blob);
            Array.Clear(secret, 0, secret.Length);
        }
    }

    // Returns true when Windows' earlier connection to this server (under another sign-in) had to be closed.
    public static bool Connect(string share, string user, string password)
    {
        var resource = new NetResource { Type = 1, RemoteName = share };
        int code = WNetAddConnection2(ref resource, password, user, 0);
        bool closedOther = false;
        if (code == 1219)
        {
            // Windows already holds a connection to this server under another sign-in: drop it and retry once.
            string server = share.Substring(0, share.IndexOf('\\', 2));
            WNetCancelConnection2(share, 0, true);
            WNetCancelConnection2(server + "\\IPC$", 0, true);
            closedOther = true;
            code = WNetAddConnection2(ref resource, password, user, 0);
        }
        if (code == 0 || code == 85) return closedOther;
        throw new InvalidOperationException(Describe(code));
    }

    private static string Describe(int code)
    {
        switch (code)
        {
            case 86: case 1326: return "The Samba account name or password is wrong.";
            case 53: case 67: case 1231:
                return "The server or its upload share was not found. Check the address, and that setup finished on the server.";
            case 1219: return "Windows is already signed in to this server with another account. Restart Windows and try again.";
            case 5: return "The Samba account does not have access to the upload share. Run the setup on the server again.";
            default: return "Windows could not open the server's share (error " + code + ").";
        }
    }
}

internal sealed partial class LibraryWindow
{
    private const string StartupValue = "JellyfinLibrary";
    // Set once the window starts closing; AppClosing is read by the error handler in Program.
    private bool closing;
    internal static volatile bool AppClosing;
    private FileSystemWatcher inboxWatcher;
    private readonly Timer autoSortTimer = new Timer { Interval = 3000 };
    // After a sort found the lock held by another one, the Inbox is tried again this much later.
    private readonly Timer lockRetry = new Timer { Interval = 20000 };
    private bool sortLocked, askingOldFiles;
    private int lockRetries;
    // Files in the Inbox (and REPLACE) from before the last sort or app start, as "path|size|time": automatic
    // sorts skip them; the user is asked whether to sort them.
    private HashSet<string> oldInboxFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly Timer serverQueueTimer = new Timer { Interval = 5000 };

    // The "Server saving" row: files waiting on the server, a bar for this batch, and the time left from
    // how fast the queue has been going down.
    private void ShowServerQueue(int waiting)
    {
        var now = DateTime.UtcNow;
        if (waiting == 0) { serverPeak = 0; serverRate = 0; serverSampleCount = 0; serverSampleAt = now; }
        else
        {
            serverPeak = Math.Max(serverPeak, waiting);
            if (serverSampleCount > waiting && serverSampleAt != DateTime.MinValue)
            {
                double rate = (serverSampleCount - waiting) / Math.Max(1, (now - serverSampleAt).TotalSeconds);
                serverRate = serverRate > 0 ? serverRate * 0.6 + rate * 0.4 : rate;
                serverSampleCount = waiting; serverSampleAt = now;
            }
            else if (serverSampleCount < waiting || serverSampleCount < 0) { serverSampleCount = waiting; serverSampleAt = now; }
        }
        serverDetail.Text = waiting == 0 ? "Nothing waiting" :
            waiting + " waiting" + (serverRate > 0 ? " · " + TimeLeft(waiting / serverRate) : "");
        serverBar.Value = serverPeak > 0 ? (serverPeak - waiting) * 100 / serverPeak : 0;
    }
    private HashSet<string> filesAfterLastSort = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private ToolStripMenuItem autoSortItem, startupItem;

    private string AutoSortOffPath { get { return Path.Combine(state, "auto-sort.off"); } }
    private bool AutoSort { get { return !File.Exists(AutoSortOffPath); } }
    private string SubtitleSyncOffPath { get { return Path.Combine(state, "subtitle-sync.off"); } }
    internal bool SyncNewSubtitles { get { return !File.Exists(SubtitleSyncOffPath); } }

    // Settings menu entries and timers for the automatic behaviour; called once from the constructor.
    private void SetUpAutomation(ContextMenuStrip menu)
    {
        menu.Items.Insert(0, new ToolStripMenuItem("Connect to Server…", null, (sender, args) => QuickConnect()));
        menu.Items.Add(new ToolStripSeparator());
        autoSortItem = new ToolStripMenuItem("Sort Automatically", null, (sender, args) => ToggleAutoSort()) { Checked = AutoSort };
        startupItem = new ToolStripMenuItem("Start with Windows", null, (sender, args) => ToggleStartup()) { Checked = StartsWithWindows() };
        menu.Items.Add(autoSortItem);
        // On: each new subtitle is timed to its episode's audio before it goes up. Off: it goes up as it is.
        var syncItem = new ToolStripMenuItem("Sync Subtitles to Audio") { Checked = SyncNewSubtitles };
        syncItem.Click += (sender, args) => {
            try
            {
                if (SyncNewSubtitles) { Directory.CreateDirectory(state); File.WriteAllText(SubtitleSyncOffPath, ""); }
                else File.Delete(SubtitleSyncOffPath);
            }
            catch (Exception error) { SetStatus(error.Message, Warning); }
            syncItem.Checked = SyncNewSubtitles;
            SetStatus(SyncNewSubtitles ? "New subtitles are synced to the audio." : "New subtitles go up as they are (no sync).", Muted);
        };
        menu.Items.Add(syncItem);
        menu.Items.Add(startupItem);
        menu.Items.Add("Open Logs Folder", null, (sender, args) => OpenDesktopLog());
        // The server publishes uploads one at a time: the title shows how many are still waiting there.
        serverQueueTimer.Tick += async (sender, args) => {
            string share = configured ? settings.UploadShare : null;
            int waiting = 0;
            if (!string.IsNullOrEmpty(share))
            {
                var count = Task.Run(() => {
                    try { return Directory.EnumerateFiles(share, "*.ready").Count(); } catch (Exception) { return 0; }
                });
                if (await Task.WhenAny(count, Task.Delay(5000)) == count) waiting = count.Result;
            }
            if (closing || IsDisposed) return;
            ShowServerQueue(waiting);
        };
        serverQueueTimer.Start();
        autoSortTimer.Tick += async (sender, args) => {
            autoSortTimer.Stop();
            if (closing || !configured || !AutoSort) return;
            // Changes made while a sort runs are checked again once it is over.
            // While the "old files" question is open nothing starts on its own; checked again after it.
            if (running || askingOldFiles) { autoSortTimer.Start(); return; }
            if (!HasNewInboxFiles()) return;
            await RunJob(false);
        };
        lockRetry.Tick += (sender, args) => {
            lockRetry.Stop();
            if (!closing && configured && AutoSort) autoSortTimer.Start();
        };
        jellyfinFollowUp.Tick += async (sender, args) => {
            jellyfinFollowUp.Stop();
            if (closing || !configured) return;
            if (running || askingOldFiles) { jellyfinFollowUp.Start(); return; }
            // New files in the Inbox: a normal sort, so their results are shown (it also does the Jellyfin update).
            // Otherwise quiet: the results of the last sort stay on screen; the log gets an entry only if something was updated.
            if (HasNewInboxFiles()) await RunJob(false);
            else await RunJob(false, "", null, false, true);
        };
        Disposed += (sender, args) => {
            autoSortTimer.Dispose();
            lockRetry.Dispose();
            serverQueueTimer.Dispose();
            jellyfinFollowUp.Dispose();
            if (inboxWatcher != null) inboxWatcher.Dispose();
            HideFinishingIcon();
        };
    }

    // After the saved servers are loaded: set up on first run, otherwise check the shares and start watching.
    private void StartAutomation()
    {
        if (!configured) { BeginInvoke((Action)QuickConnect); return; }
        WatchInbox();
        var current = settings;
        Task.Run(() => {
            string probe = string.IsNullOrEmpty(current.UploadShare) ? current.Shows : current.UploadShare;
            bool reachable = !string.IsNullOrEmpty(probe) && Directory.Exists(probe);
            if (reachable && !string.IsNullOrEmpty(current.UploadShare)) CopyServerSetupLog(current.UploadShare);
            return reachable;
        }).ContinueWith(task => {
            if (closing || IsDisposed || current != settings) return;
            if (!task.Result) { SetStatus("The server's shares can't be reached. Settings > Connect to Server signs in again.", Warning); return; }
            // Files already in the Inbox when the app starts are old: they are sorted only if the user agrees.
            NoteSortFinished();
            AskAboutOldFiles();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    // Supported files directly in the Inbox and in REPLACE (UNFOUND and ALREADY THERE have their own rules).
    private List<FileInfo> InboxFiles()
    {
        var files = new List<FileInfo>();
        foreach (string folder in new[] { settings.Inbox, Path.Combine(settings.Inbox, "REPLACE") })
        {
            try
            {
                if (!Directory.Exists(folder)) continue;
                files.AddRange(new DirectoryInfo(folder).EnumerateFiles()
                    .Where(file => SupportedExtensions.Contains(file.Extension, StringComparer.OrdinalIgnoreCase)));
            }
            catch (Exception) { }
        }
        return files;
    }

    private static string FileKey(FileInfo file) { return file.FullName + "|" + file.Length + "|" + file.LastWriteTimeUtc.Ticks; }

    // The old files still in the Inbox, unchanged: the list automatic sorts pass to the sorter to skip.
    private List<string> OldInboxFilesNow()
    {
        return InboxFiles().Where(file => oldInboxFiles.Contains(FileKey(file))).Select(file => file.FullName).ToList();
    }

    private async void AskAboutOldFiles()
    {
        if (closing || running || !configured) return;
        LoadInboxReasons();
        var old = InboxFiles().Where(file => oldInboxFiles.Contains(FileKey(file))).ToList();
        // Already sorted once but left by a slow server: checked again without a question (deleted if the
        // server has them, sent again if not). Only files never sorted are asked about.
        var recheck = old.Where(NeedsOnlyRecheck).Select(file => file.FullName).ToList();
        if (recheck.Count > 0)
        {
            await RunJob(false, onlyFiles: recheck);
            if (closing) return;
        }
        var unsorted = InboxFiles().Where(file => oldInboxFiles.Contains(FileKey(file)) && !NeedsOnlyRecheck(file))
            .Select(file => file.FullName).ToList();
        int count = unsorted.Count;
        if (count == 0) return;
        DialogResult answer;
        askingOldFiles = true;
        try
        {
            answer = MessageBox.Show(this,
                count + (count == 1 ? " file in the Inbox was" : " files in the Inbox were") + " not sorted before.\n\nSort " +
                (count == 1 ? "it" : "them") + " now?", "Jellyfin Library", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        }
        finally { askingOldFiles = false; }
        if (answer == DialogResult.Yes) await RunJob(false, onlyFiles: unsorted);
        else SetStatus(count + " old file(s) in the Inbox are left as they are. Sort Inbox sorts them.", Muted);
    }

    private void WatchInbox()
    {
        if (inboxWatcher != null) { inboxWatcher.Dispose(); inboxWatcher = null; }
        if (!configured || !AutoSort || string.IsNullOrEmpty(settings.Inbox) || !Directory.Exists(settings.Inbox)) return;
        inboxWatcher = new FileSystemWatcher(settings.Inbox) {
            IncludeSubdirectories = false, NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite
        };
        // Every change restarts the timer, so the sort starts once copying has been quiet for a few seconds.
        FileSystemEventHandler changed = (sender, args) => {
            if (closing || IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke((Action)(() => { if (!closing) { autoSortTimer.Stop(); autoSortTimer.Start(); } })); }
            catch (InvalidOperationException) { }
        };
        inboxWatcher.Created += changed;
        inboxWatcher.Changed += changed;
        inboxWatcher.Renamed += (sender, args) => changed(sender, args);
        inboxWatcher.EnableRaisingEvents = true;
    }

    // Files left after a sort (for example ones that failed) do not start another sort until they change.
    private HashSet<string> InboxSnapshot()
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var file in new DirectoryInfo(settings.Inbox).EnumerateFiles())
                if (SupportedExtensions.Contains(file.Extension, StringComparer.OrdinalIgnoreCase))
                    files.Add(file.Name + "|" + file.Length + "|" + file.LastWriteTimeUtc.Ticks);
        }
        catch (Exception) { }
        return files;
    }

    private bool HasNewInboxFiles() { return InboxSnapshot().Any(file => !filesAfterLastSort.Contains(file)); }

    private void NoteSortFinished()
    {
        filesAfterLastSort = InboxSnapshot();
        oldInboxFiles = new HashSet<string>(InboxFiles().Select(FileKey), StringComparer.OrdinalIgnoreCase);
    }

    private void ToggleAutoSort()
    {
        try
        {
            if (AutoSort) { Directory.CreateDirectory(state); File.WriteAllText(AutoSortOffPath, ""); }
            else File.Delete(AutoSortOffPath);
        }
        catch (Exception error) { SetStatus(error.Message, Warning); }
        autoSortItem.Checked = AutoSort;
        WatchInbox();
        SetStatus(AutoSort ? "Files placed in the Inbox are sorted automatically." : "Automatic sorting is off. Use Sort Inbox.", Muted);
    }

    private static bool StartsWithWindows()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
            return key != null && key.GetValue(StartupValue) != null;
    }

    private void ToggleStartup()
    {
        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
            {
                if (StartsWithWindows()) key.DeleteValue(StartupValue, false);
                else key.SetValue(StartupValue, "\"" + Application.ExecutablePath + "\" --minimized");
            }
        }
        catch (Exception error) { SetStatus(error.Message, Warning); }
        startupItem.Checked = StartsWithWindows();
    }

    // Seconds spent copying dropped files into the Inbox, for the next "Time per stage" log entry.
    private double stagingSeconds;
    private readonly Timer jellyfinFollowUp = new Timer { Interval = 45000 };
    private int jellyfinFollowUps;

    // "Time per stage" for the Desktop log, from the app's own clocks and the sorter's "##T|stage|seconds" lines.
    private string StageTimes(string output, double jobSeconds, double syncSeconds)
    {
        var parts = new List<string>();
        if (stagingSeconds > 0) parts.Add("Copy to Inbox " + stagingSeconds.ToString("0.0") + " s");
        foreach (string line in output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            string[] fields = line.Split('|');
            if (fields.Length == 3 && fields[0] == "##T") parts.Add(fields[1] + " " + fields[2] + " s");
        }
        if (syncSeconds >= 0) parts.Add("Connected services " + syncSeconds.ToString("0.0") + " s");
        parts.Add("Whole sort " + jobSeconds.ToString("0.0") + " s");
        return string.Join(" · ", parts);
    }

    // New shows Jellyfin had not indexed yet: a short follow-up run refreshes them a little later (at most 3 tries).
    private void ScheduleJellyfinFollowUp(bool stillWaiting)
    {
        if (!stillWaiting) { jellyfinFollowUps = 0; return; }
        if (jellyfinFollowUps >= 3 || closing) return;
        jellyfinFollowUps++;
        jellyfinFollowUp.Stop();
        jellyfinFollowUp.Start();
    }

    private NotifyIcon finishingIcon;
    // The PowerShell run of the current sort or upload, so Quit Now can stop it.
    internal static volatile System.Diagnostics.Process CurrentJobProcess;

    private void ShowFinishingIcon()
    {
        if (finishingIcon != null) return;
        var menu = new ContextMenuStrip { Font = UiFont(10), ShowImageMargin = false };
        menu.Items.Add("Show Jellyfin Library", null, (sender, args) => ResumeFromTray());
        menu.Items.Add("Quit Now", null, (sender, args) => QuitNow());
        finishingIcon = new NotifyIcon { Icon = Icon, Text = "Jellyfin Library - finishing an upload", ContextMenuStrip = menu, Visible = true };
        finishingIcon.DoubleClick += (sender, args) => ResumeFromTray();
        finishingIcon.ShowBalloonTip(6000, "Jellyfin Library",
            "Finishing the current sort or upload, then it closes. Right-click this icon to quit now.", ToolTipIcon.Info);
    }

    private void HideFinishingIcon()
    {
        if (finishingIcon == null) return;
        finishingIcon.Visible = false;
        if (finishingIcon.ContextMenuStrip != null) finishingIcon.ContextMenuStrip.Dispose();
        finishingIcon.Dispose();
        finishingIcon = null;
    }

    // Changed their mind: the window comes back and the app keeps running.
    // Another copy of the app was opened: show this one (and stay open if it was closing after an upload).
    internal void ShowFromOtherCopy() { ResumeFromTray(); }

    private void ResumeFromTray()
    {
        closing = false;
        AppClosing = false;
        HideFinishingIcon();
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        WatchInbox();
    }

    // Stops the running job; files it had not finished stay in the Inbox and are sorted next time.
    private void QuitNow()
    {
        AppLog.Write("Quit Now: the current sort or upload was stopped. Unfinished files stay in the Inbox for the next run.");
        HideFinishingIcon();
        var job = CurrentJobProcess;
        try { if (job != null && !job.HasExited) job.Kill(); } catch (Exception) { }
        // Normally the job's end closes the app; if anything still holds it, leave anyway after a moment.
        Task.Delay(5000).ContinueWith(task => Environment.Exit(0));
    }

    private void OpenDesktopLog()
    {
        try { Directory.CreateDirectory(AppLog.Folder); System.Diagnostics.Process.Start("explorer.exe", Quote(AppLog.Folder)); }
        catch (Exception error) { SetStatus(error.Message, Warning); }
    }

    // The server's setup log, left on the upload share by setup, is copied next to the app's log.
    private static void CopyServerSetupLog(string uploadShare)
    {
        try
        {
            string source = Path.Combine(uploadShare, "setup-log.txt");
            if (!File.Exists(source)) return;
            string target = Path.Combine(AppLog.Folder, "Jellyfin Library - Server Setup Log.txt");
            if (!File.Exists(target) || File.GetLastWriteTimeUtc(source) > File.GetLastWriteTimeUtc(target))
                File.Copy(source, target, true);
        }
        catch (Exception) { }
    }

    private void QuickConnect()
    {
        if (running) return;
        using (var dialog = new QuickConnectDialog(this))
        {
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
        }
        if (!File.Exists(SessionPath())) Connect();
        WatchInbox();
        if (AutoSort) autoSortTimer.Start();
    }

    // Signs in to the server's shares, reads the settings setup left there and saves the destination.
    internal async Task<string> ConnectToServer(string address, string user, string password)
    {
        string host = (address ?? "").Trim();
        Uri uri;
        if (Uri.TryCreate(host, UriKind.Absolute, out uri) && (uri.Scheme == "http" || uri.Scheme == "https" || uri.IsUnc)) host = uri.Host;
        host = host.Trim('\\', '/', ' ');
        if (host.Length == 0 || host.IndexOfAny(new[] { '\\', '/', ' ', ':' }) >= 0) return "Enter the server's address, such as 192.168.1.50.";
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrEmpty(password)) return "Enter the Samba account and its password.";
        user = user.Trim();
        SetupSettings imported;
        bool closedOther = false;
        try
        {
            imported = await Task.Run(() => {
                string upload = @"\\" + host + @"\JellyfinUpload";
                // The sign-in is remembered only once it has worked.
                closedOther = ShareAccess.Connect(upload, user, password);
                ShareAccess.SaveCredential(host, user, password);
                string file = Path.Combine(upload, "jellyfin-settings.txt");
                if (!File.Exists(file))
                    throw new InvalidOperationException("The server has no settings for this app yet. Run the setup on the server (bash setup-jellyfin-share.sh), then try again.");
                var found = SetupDialog.ReadLinuxSettings(file);
                // Setup writes the address it detected, which may be another network's. The address typed here is
                // known to work, so every share (and the Jellyfin URL, when Jellyfin is on the same server) uses it.
                string detected = new Uri(found.UploadShare).Host;
                if (!string.Equals(detected, host, StringComparison.OrdinalIgnoreCase))
                {
                    found.UploadShare = WithHost(found.UploadShare, host);
                    found.Shows = WithHost(found.Shows, host);
                    found.Movies = WithHost(found.Movies, host);
                    foreach (var library in found.OtherShows) library.Shows = WithHost(library.Shows, host);
                    var jellyfin = new UriBuilder(found.Server);
                    if (string.Equals(jellyfin.Host, detected, StringComparison.OrdinalIgnoreCase))
                    {
                        jellyfin.Host = host;
                        found.Server = jellyfin.Uri.AbsoluteUri.TrimEnd('/');
                    }
                }
                CopyServerSetupLog(found.UploadShare);
                return found;
            });
        }
        catch (Exception error)
        {
            AppLog.Write("Connect to Server failed (" + host + ")", error.Message);
            return error.Message;
        }
        // The same server reached by another name (its IP, or a host name) updates the existing destination.
        var candidates = profiles.Servers.Where(server => server.Configured && !string.IsNullOrEmpty(server.UploadShare) &&
            string.Equals(ShareTail(server.UploadShare), ShareTail(imported.UploadShare), StringComparison.OrdinalIgnoreCase)).ToList();
        string newHost = new Uri(imported.UploadShare).Host;
        var sameServer = await Task.Run(() => candidates.FirstOrDefault(server => SameHost(new Uri(server.UploadShare).Host, newHost)));
        var edit = sameServer ?? NewServer();
        imported.Id = edit.Id;
        imported.Name = edit.Name;
        imported.Inbox = edit.Inbox;
        try
        {
            imported.Validate();
            SaveServer(edit, imported);
        }
        catch (Exception error)
        {
            AppLog.Write("Saving the server settings failed (" + host + ")", error.Message);
            return error.Message;
        }
        settings = imported;
        UpdateDestination();
        if (closedOther)
        {
            AppLog.Write("Windows' earlier connection to " + host + " used another account and was closed. Drives mapped to that server may need reconnecting.");
            SetStatus("Connected to " + imported.Name + ". An earlier connection to this server (another account) was closed.", Warning);
        }
        else SetStatus("Connected to " + imported.Name + ".", Accent);
        return null;
    }

    // "\\host\JellyfinUpload" -> "\JellyfinUpload": the share without the server's name.
    private static string ShareTail(string share)
    {
        int end = share.IndexOf('\\', 2);
        return end < 0 ? "" : share.Substring(end);
    }

    // True for the same name, or two names (such as an IP and a host name) that resolve to a shared address.
    private static bool SameHost(string first, string second)
    {
        if (string.Equals(first, second, StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            var addresses = new HashSet<string>(System.Net.Dns.GetHostAddresses(first).Select(address => address.ToString()));
            return System.Net.Dns.GetHostAddresses(second).Any(address => addresses.Contains(address.ToString()));
        }
        catch (Exception) { return false; }
    }

    private static string WithHost(string share, string host)
    {
        if (string.IsNullOrEmpty(share) || !share.StartsWith(@"\\", StringComparison.Ordinal)) return share;
        int end = share.IndexOf('\\', 2);
        return end < 0 ? @"\\" + host : @"\\" + host + share.Substring(end);
    }

    private sealed class QuickConnectDialog : Form
    {
        public QuickConnectDialog(LibraryWindow owner)
        {
            Text = "Connect to Server";
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            AutoScaleMode = AutoScaleMode.Dpi;
            BackColor = Canvas;
            ForeColor = Ink;
            Font = UiFont(11);
            var fields = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(22, 14, 22, 14), ColumnCount = 1, RowCount = 9 };
            foreach (int height in new[] { 46, 25, 32, 25, 32, 25, 32, 50, 44 }) fields.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            var intro = LabelFor("Enter the server's address and the Samba password chosen during setup. Everything else is set up for you.", 10, Muted);
            intro.TextAlign = ContentAlignment.TopLeft;
            fields.Controls.Add(intro, 0, 0);
            fields.Controls.Add(LabelFor("Server address", 10, Ink), 0, 1);
            var address = Input("");
            fields.Controls.Add(address, 0, 2);
            fields.Controls.Add(LabelFor("Samba account", 10, Ink), 0, 3);
            var account = Input("jellyfin-windows");
            fields.Controls.Add(account, 0, 4);
            fields.Controls.Add(LabelFor("Samba password", 10, Ink), 0, 5);
            var password = Input("");
            password.UseSystemPasswordChar = true;
            fields.Controls.Add(password, 0, 6);
            var note = LabelFor("", 10, Warning);
            note.TextAlign = ContentAlignment.TopLeft;
            fields.Controls.Add(note, 0, 7);
            var actions = ButtonRow();
            var connect = ActionButton("Connect", true, 130);
            connect.Height = 36;
            var cancel = ActionButton("Cancel", false, 100);
            cancel.Height = 36;
            cancel.DialogResult = DialogResult.Cancel;
            actions.Controls.Add(connect);
            actions.Controls.Add(cancel);
            fields.Controls.Add(actions, 0, 8);
            Controls.Add(fields);
            ClientSize = new Size(460, fields.RowStyles.Cast<RowStyle>().Sum(row => (int)row.Height) + fields.Padding.Vertical);
            AcceptButton = connect;
            CancelButton = cancel;
            connect.Click += async (sender, args) => {
                connect.Enabled = cancel.Enabled = false;
                note.ForeColor = Muted;
                note.Text = "Connecting…";
                string problem = await owner.ConnectToServer(address.Text, account.Text, password.Text);
                if (IsDisposed) return;
                if (problem == null) { password.Clear(); DialogResult = DialogResult.OK; Close(); return; }
                note.ForeColor = Warning;
                note.Text = problem;
                connect.Enabled = cancel.Enabled = true;
            };
        }

        private static TextBox Input(string value)
        {
            return new TextBox { Text = value, Dock = DockStyle.Fill, BackColor = Surface, ForeColor = Ink, BorderStyle = BorderStyle.FixedSingle };
        }
    }
}
