using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

// The Inbox tab: the files still waiting in the Inbox, what each one is, why the last sort left it there,
// and whether it is safe to delete or should stay for the next sort.
internal sealed partial class LibraryWindow
{
    private CheckBox selectAllInbox;
    private Action updateInboxSelection;
    private Panel waitingPanel;
    private Label waitingText;
    private void SetInboxCount(int count) {
        if (tabs.Count > 1) tabs[1].Text = count == 0 ? "Inbox" : "Inbox (" + count + ")";
    }
    private Panel BuildInboxPanel()
    {
        var panel = new Panel { Dock = DockStyle.Fill, BackColor = Surface, Visible = false };
        var bar = new FlowLayoutPanel {
            Dock = DockStyle.Top, Height = 50, FlowDirection = FlowDirection.LeftToRight, WrapContents = false,
            Padding = new Padding(0, 8, 0, 0)
        };
        var sortSelected = ActionButton("Sort Selected", false, 140);
        var deleteSelected = ActionButton("Delete Selected", false, 150);
        var refresh = ActionButton("Refresh", false, 100);
        foreach (var button in new[] { sortSelected, deleteSelected, refresh }) { button.Height = 34; button.Margin = new Padding(0, 0, 8, 0); }
        inboxSummary = LabelFor("", 10, Muted);
        inboxSummary.Dock = DockStyle.None;
        inboxSummary.Size = new Size(165, 34);
        inboxSummary.Margin = new Padding(8, 0, 0, 0);
        var selectAll = selectAllInbox = new CheckBox {
            Text = "Select all", ForeColor = Ink, AutoSize = true, Margin = new Padding(4, 8, 8, 0), Font = UiFont(10)
        };
        bar.Controls.AddRange(new Control[] { selectAll, sortSelected, deleteSelected, refresh, inboxSummary });

        inboxGrid = EpisodeGrid();
        inboxGrid.MultiSelect = true;
        inboxGrid.Columns.Clear();  // the shared grid style comes with the subtitle report's columns
        inboxGrid.AccessibleName = "Files waiting in the Inbox";
        // A tick box per file; only it can be changed (the grid is otherwise read-only).
        inboxGrid.ReadOnly = false;
        inboxGrid.Columns.Add(new DataGridViewCheckBoxColumn {
            Name = "Pick", HeaderText = "", Width = 40, AutoSizeMode = DataGridViewAutoSizeColumnMode.None, ReadOnly = false
        });
        inboxGrid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.DisplayedCellsExceptHeaders;
        inboxGrid.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        inboxGrid.DefaultCellStyle.Padding = new Padding(7, 7, 7, 7);
        inboxGrid.DefaultCellStyle.Font = UiFont(10);
        inboxGrid.RowTemplate.MinimumHeight = 42;
        inboxGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "File", HeaderText = "File", FillWeight = 54 });
        inboxGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Kind", HeaderText = "Type", Width = 100, AutoSizeMode = DataGridViewAutoSizeColumnMode.None });
        inboxGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Reason", HeaderText = "Status and next step", FillWeight = 46 });
        inboxGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Path", Visible = false });
        var delete = new DataGridViewLinkColumn {
            Name = "Delete", HeaderText = "Action", Text = "Delete", UseColumnTextForLinkValue = true,
            Width = 96, AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
            LinkColor = Color.FromArgb(255,155,159), ActiveLinkColor = Color.White,
            LinkBehavior = LinkBehavior.HoverUnderline, TrackVisitedState = false
        };
        inboxGrid.Columns.Add(delete);
        foreach (DataGridViewColumn column in inboxGrid.Columns) if (column.Name != "Pick") column.ReadOnly = true;
        deleteSelected.ForeColor = delete.LinkColor;
        inboxGrid.CellContentClick += (sender, args) => {
            if (args.RowIndex < 0 || args.ColumnIndex != delete.Index || running) return;
            string path = (string)inboxGrid.Rows[args.RowIndex].Cells["Path"].Value;
            BeginInvoke((Action)(() => DeleteInboxFiles(new List<string> { path })));
        };
        inboxGrid.KeyDown += (sender, args) => {
            if (args.KeyCode != Keys.Delete || running) return;
            args.SuppressKeyPress = true;
            var paths = SelectedInboxPaths();
            if (paths.Count == 0 && inboxGrid.CurrentRow != null)
                paths.Add((string)inboxGrid.CurrentRow.Cells["Path"].Value);
            DeleteInboxFiles(paths);
        };
        bool updating = false;
        Action updateSelection = () => {
            if (updating) return;
            int n = inboxGrid.Rows.Cast<DataGridViewRow>().Count(row => true.Equals(row.Cells["Pick"].Value));
            updating = true;
            selectAll.Checked = n > 0 && n == inboxGrid.Rows.Count;
            updating = false;
            sortSelected.Enabled = deleteSelected.Enabled = n > 0 && !running;
            inboxSummary.Visible = n > 0 || inboxGrid.Rows.Count == 0;
            inboxSummary.Text = n > 0 ? n + " selected" : "The Inbox is empty.";
        };
        inboxGrid.CellValueChanged += (sender,args) => { if(args.RowIndex >= 0 && args.ColumnIndex == 0) updateSelection(); };
        setupButton.EnabledChanged += (sender,args) => updateSelection();
        inboxGrid.CellClick += (sender, args) => {
            if (args.RowIndex < 0 || args.ColumnIndex == delete.Index) return;
            var cell = inboxGrid.Rows[args.RowIndex].Cells["Pick"];
            if (args.ColumnIndex != cell.ColumnIndex) cell.Value = !(cell.Value is bool && (bool)cell.Value);
        };
        inboxGrid.CurrentCellDirtyStateChanged += (sender, args) => {
            if (inboxGrid.IsCurrentCellDirty) inboxGrid.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        selectAll.CheckedChanged += (sender, args) => {
            if (updating) return;
            updating = true;
            foreach (DataGridViewRow row in inboxGrid.Rows) row.Cells["Pick"].Value = selectAll.Checked;
            updating = false;
            updateSelection();
        };

        updateInboxSelection = updateSelection;
        updateSelection();
        panel.Controls.Add(inboxGrid);
        panel.Controls.Add(bar);
        waitingPanel = new Panel { Dock = DockStyle.Top, Height=58, BackColor=Raised, Padding=new Padding(12,10,10,10), Visible=false };
        waitingText=LabelFor("",11,Ink);
        waitingText.Dock=DockStyle.Fill;
        var later=ActionButton("Later",false,95);
        var sortWaiting=ActionButton("Sort remaining",true,154);
        later.Dock=sortWaiting.Dock=DockStyle.Right;
        waitingPanel.Controls.Add(waitingText);
        waitingPanel.Controls.Add(later);
        waitingPanel.Controls.Add(sortWaiting);
        panel.Controls.Add(waitingPanel);
        later.Click+=(sender,args)=>{ SelectTab(0); SetStatus("Files left in Inbox for later.",Muted); };
        sortWaiting.Click+=async (sender,args)=>{
            if(running) return;
            var displayed=new HashSet<string>(inboxGrid.Rows.Cast<DataGridViewRow>().Select(row=>row.Tag as string),StringComparer.OrdinalIgnoreCase);
            var paths=InboxFiles().Where(f=>displayed.Contains(FileKey(f))).Select(f=>f.FullName).ToList();
            if(paths.Count!=displayed.Count){ RefreshInbox();SetStatus("The file list changed. Review it before sorting.",Warning);return; }
            if(paths.Count>0) await RunJob(false,onlyFiles:paths);
            RefreshInbox();
        };
        setupButton.EnabledChanged+=(sender,args)=>sortWaiting.Enabled=setupButton.Enabled;
        refresh.Click += (sender, args) => RefreshInbox();
        sortSelected.Click += async (sender, args) => {
            var paths = SelectedInboxPaths();
            if (running || paths.Count == 0) return;
            var live = new HashSet<string>(InboxFiles().Select(FileKey),StringComparer.OrdinalIgnoreCase);
            if(inboxGrid.Rows.Cast<DataGridViewRow>().Any(row=>paths.Contains((string)row.Cells["Path"].Value)&&!live.Contains((string)row.Tag))){
                RefreshInbox();SetStatus("Selection changed. Review the refreshed list.",Warning);return;
            }
            await RunJob(false, onlyFiles: paths);
            RefreshInbox();
        };
        deleteSelected.Click += (sender, args) => DeleteInboxFiles(SelectedInboxPaths());
        return panel;
    }

    private List<string> SelectedInboxPaths()
    {
        inboxGrid.EndEdit();
        return inboxGrid.Rows.Cast<DataGridViewRow>()
            .Where(row => row.Cells["Pick"].Value is bool && (bool)row.Cells["Pick"].Value)
            .Select(row => row.Cells["Path"].Value as string)
            .Where(path => !string.IsNullOrEmpty(path)).ToList();
    }

    private void RefreshInbox()
    {
        if (inboxGrid == null) return;
        waitingPanel.Visible=false;
        SetInboxCount(0);
        inboxGrid.Rows.Clear();
        selectAllInbox.Checked = false;
        if (!configured || string.IsNullOrEmpty(settings.Inbox)) { inboxSummary.Text = ""; return; }
        int review = 0;
        foreach (var file in InboxFiles().OrderBy(file => file.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            string reason;
            inboxReasons.TryGetValue(FileKey(file), out reason);
            string advice = InboxAdvice(reason, file);
            if (!string.IsNullOrEmpty(reason)) review++;
            bool replace = IsReplacement(file);
            string kind = (SubtitleTypes.Contains(file.Extension.ToLowerInvariant()) ? "Subtitle" : "Video") + (replace ? " (manual)" : "");
            string status = string.IsNullOrEmpty(reason)
                ? (replace ? "Manual replacement" : oldInboxFiles.Contains(FileKey(file)) ? "Ready to sort" : "New file")
                : reason + Environment.NewLine + advice;
            int index = inboxGrid.Rows.Add(false, file.Name, kind, status, file.FullName);
            inboxGrid.Rows[index].Tag = FileKey(file);
            inboxGrid.Rows[index].Cells["File"].ToolTipText = file.FullName;
            if (!string.IsNullOrEmpty(reason)) inboxGrid.Rows[index].Cells["Reason"].Style.ForeColor = Warning;
        }
        int count = inboxGrid.Rows.Count;
        SetInboxCount(count);
        waitingPanel.Visible = count>0;
        waitingText.Text=count + (count==1 ? " file waiting" : " files waiting") + (review > 0 ? "   |   " + review + " to review" : "");
        updateInboxSelection();
    }


    // Plain advice from the sorter's message: what the user can do with the file.
    private static string InboxAdvice(string reason, FileInfo file)
    {
        if (string.IsNullOrEmpty(reason)) return "Sort it, or leave it";
        string text = reason.ToLowerInvariant();
        if (text.Contains("already exists") || text.Contains("already on the server") || text.Contains("already in"))
            return "Compare both copies first";
        if (text.Contains("review needed")) return "Check episode and timing";
        if (text.Contains("upload") || text.Contains("debian") || text.Contains("server"))
            return "Keep · sort again later";
        if (text.Contains("being copied") || text.Contains("empty, open"))
            return "Keep · still copying";
        if (text.Contains("could not be identified") || text.Contains("recognizable") || text.Contains("name"))
            return "Rename it, then sort again";
        return "Check the reason";
    }

    // The reasons are kept on disk with each file's size and time, so they survive a restart and are dropped
    // for a file that has changed since.
    private string InboxReasonsPath { get { return Path.Combine(state, "inbox-reasons.txt"); } }

    private void SaveInboxReasons(List<FileInfo> files)
    {
        try
        {
            var lines = files.Where(file => inboxReasons.ContainsKey(FileKey(file)))
                .Select(file => FileKey(file) + "\t" + inboxReasons[FileKey(file)].Replace("\t", " "));
            File.WriteAllLines(InboxReasonsPath, lines, new System.Text.UTF8Encoding(false));
        }
        catch (Exception) { }
    }

    private void LoadInboxReasons()
    {
        try
        {
            if (!File.Exists(InboxReasonsPath)) return;
            var saved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in File.ReadAllLines(InboxReasonsPath))
            {
                int tab = line.IndexOf('\t');
                if (tab > 0) saved[line.Substring(0, tab)] = line.Substring(tab + 1);
            }
            foreach (var file in InboxFiles())
            {
                string reason;
                if (saved.TryGetValue(FileKey(file), out reason)) inboxReasons[FileKey(file)] = reason;
            }
        }
        catch (Exception) { }
    }

    // A file left only because the server was slow or busy (or it was still being copied) was already sorted:
    // it is checked again without asking, and is deleted then if the server has it.
    private bool NeedsOnlyRecheck(FileInfo file)
    {
        string reason;
        if (!inboxReasons.TryGetValue(FileKey(file), out reason)) return false;
        string text = reason.ToLowerInvariant();
        return text.Contains("upload") || text.Contains("debian") || text.Contains("being copied") || text.Contains("empty, open");
    }

    // After a sort: the message for each file it left in the Inbox ("<file name> - <message>").
    private void RecordInboxReasons(string sorterOutput)
    {
        var files = InboxFiles();
        var keys = new HashSet<string>(files.Select(FileKey), StringComparer.OrdinalIgnoreCase);
        var unique = files.GroupBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => FileKey(group.First()), StringComparer.OrdinalIgnoreCase);
        var names = unique.Keys.OrderByDescending(name => name.Length).ToList();
        // Reasons of files no longer in the Inbox go; those this sort skipped stay as they were.
        foreach (string gone in inboxReasons.Keys.Where(name => !keys.Contains(name)).ToList())
            inboxReasons.Remove(gone);
        foreach (string raw in (sorterOutput ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            string line = raw.Trim();
            foreach (string name in names)
                if (line.StartsWith(name + " - ", StringComparison.OrdinalIgnoreCase))
                {
                    string message = line.Substring(name.Length + 3);
                    // "<name> - <name> - message" appears for some results: keep only the message.
                    if (message.StartsWith(name + " - ", StringComparison.OrdinalIgnoreCase)) message = message.Substring(name.Length + 3);
                    inboxReasons[unique[name]] = message;
                    break;
                }
        }
        SaveInboxReasons(files);
        if (selectedTab == 1) RefreshInbox();
    }

    private void DeleteInboxFiles(List<string> paths)
    {
        if (running || paths.Count == 0) return;
        var displayed = new HashSet<string>(inboxGrid.Rows.Cast<DataGridViewRow>().Select(row => row.Tag as string), StringComparer.OrdinalIgnoreCase);
        var answer = MessageBox.Show(this,
            paths.Count == 1 ? "Move this file to the Recycle Bin?" + Environment.NewLine + paths[0] : "Move " + paths.Count + " files from the Inbox to the Recycle Bin?",
            "Jellyfin Library", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes) return;
        if (running) return;
        var current = new HashSet<string>(InboxFiles().Select(FileKey), StringComparer.OrdinalIgnoreCase);
        int failed = 0;
        var chosen = new List<string>();
        var keys = new List<string>();
        foreach (string path in paths)
        {
            try
            {
                string key = FileKey(new FileInfo(path));
                if (!displayed.Contains(key) || !current.Contains(key)) { failed++; continue; }
                chosen.Add(path);
                keys.Add(key);
            }
            catch (Exception) { failed++; }
        }
        // One request for all files. Windows asks first for any file it cannot recycle (a network Inbox, or a
        // file too large for the Recycle Bin) instead of deleting it for good without a word.
        if (chosen.Count > 0) RecycleBin.Send(Handle, chosen);
        for (int i = 0; i < chosen.Count; i++)
        {
            if (File.Exists(chosen[i])) failed++;
            else inboxReasons.Remove(keys[i]);
        }
        int removed = chosen.Count(path => !File.Exists(path));
        SetStatus(failed == 0 ? removed + " file(s) removed from the Inbox." :
            removed + " removed, " + failed + " kept (changed, in use, or deletion cancelled).", failed == 0 ? Muted : Warning);
        NoteSortFinished(new HashSet<string>());
        RefreshInbox();
    }
}

// Moves files to the Recycle Bin with the shell's own delete. FOF_WANTNUKEWARNING makes Windows ask before it
// deletes for good a file it cannot recycle; the plain silent delete would remove it without a question.
internal static class RecycleBin
{
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential,
        CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private struct Operation64
    {
        public IntPtr Window; public uint Function; public string From, To; public ushort Flags;
        public bool Aborted; public IntPtr Mappings; public string Title;
    }

    // 32-bit Windows packs this structure to single bytes.
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential,
        CharSet = System.Runtime.InteropServices.CharSet.Unicode, Pack = 1)]
    private struct Operation32
    {
        public IntPtr Window; public uint Function; public string From, To; public ushort Flags;
        public bool Aborted; public IntPtr Mappings; public string Title;
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, EntryPoint = "SHFileOperationW")]
    private static extern int Run64(ref Operation64 operation);
    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, EntryPoint = "SHFileOperationW")]
    private static extern int Run32(ref Operation32 operation);

    private const uint Delete = 3;
    private const ushort Silent = 0x4, NoConfirmation = 0x10, AllowUndo = 0x40, NoErrorUi = 0x400, WantNukeWarning = 0x4000;

    public static void Send(IntPtr owner, IEnumerable<string> paths)
    {
        // A list of full paths, each ended by a null, and the list by one more.
        string from = string.Concat(paths.Select(path => Path.GetFullPath(path) + "\0")) + "\0";
        ushort flags = (ushort)(Silent | NoConfirmation | AllowUndo | NoErrorUi | WantNukeWarning);
        if (IntPtr.Size == 8)
        {
            var operation = new Operation64 { Window = owner, Function = Delete, From = from, Flags = flags };
            Run64(ref operation);
        }
        else
        {
            var operation = new Operation32 { Window = owner, Function = Delete, From = from, Flags = flags };
            Run32(ref operation);
        }
    }
}
