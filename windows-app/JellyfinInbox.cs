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
    private Panel BuildInboxPanel()
    {
        var panel = new Panel { Dock = DockStyle.Fill, BackColor = Surface, Visible = false };
        var bar = new FlowLayoutPanel {
            Dock = DockStyle.Top, Height = 44, FlowDirection = FlowDirection.LeftToRight, WrapContents = false,
            Padding = new Padding(0, 2, 0, 0)
        };
        var sortSelected = ActionButton("Sort Selected", false, 140);
        var deleteSelected = ActionButton("Delete Selected", false, 150);
        var refresh = ActionButton("Refresh", false, 100);
        foreach (var button in new[] { sortSelected, deleteSelected, refresh }) { button.Height = 34; button.Margin = new Padding(0, 0, 8, 0); }
        inboxSummary = LabelFor("", 10, Muted);
        inboxSummary.Dock = DockStyle.None;
        inboxSummary.Size = new Size(360, 34);
        inboxSummary.Margin = new Padding(8, 0, 0, 0);
        var selectAll = new CheckBox {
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
        inboxGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "File", HeaderText = "File", FillWeight = 38 });
        inboxGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Kind", HeaderText = "Type", FillWeight = 11 });
        inboxGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Reason", HeaderText = "Why it is still here", FillWeight = 31 });
        inboxGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Advice", HeaderText = "What to do", FillWeight = 20 });
        inboxGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Path", Visible = false });
        foreach (DataGridViewColumn column in inboxGrid.Columns) if (column.Name != "Pick") column.ReadOnly = true;
        // A click anywhere on a row ticks or unticks it; the change is kept at once (not only on leaving the cell).
        inboxGrid.CellClick += (sender, args) => {
            if (args.RowIndex < 0) return;
            var cell = inboxGrid.Rows[args.RowIndex].Cells["Pick"];
            if (args.ColumnIndex != cell.ColumnIndex) cell.Value = !(cell.Value is bool && (bool)cell.Value);
        };
        inboxGrid.CurrentCellDirtyStateChanged += (sender, args) => {
            if (inboxGrid.IsCurrentCellDirty) inboxGrid.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        selectAll.CheckedChanged += (sender, args) => {
            foreach (DataGridViewRow row in inboxGrid.Rows) row.Cells["Pick"].Value = selectAll.Checked;
        };

        panel.Controls.Add(inboxGrid);
        panel.Controls.Add(bar);
        refresh.Click += (sender, args) => RefreshInbox();
        sortSelected.Click += async (sender, args) => {
            var paths = SelectedInboxPaths();
            if (running || paths.Count == 0) return;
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
        inboxGrid.Rows.Clear();
        if (!configured || string.IsNullOrEmpty(settings.Inbox)) { inboxSummary.Text = ""; return; }
        int safe = 0;
        foreach (var file in InboxFiles().OrderBy(file => file.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            string reason;
            inboxReasons.TryGetValue(file.Name, out reason);
            string advice = InboxAdvice(reason, file);
            if (advice.StartsWith("Safe to delete", StringComparison.Ordinal)) safe++;
            bool replace = file.DirectoryName != null && file.DirectoryName.EndsWith("\\REPLACE", StringComparison.OrdinalIgnoreCase);
            string kind = (SubtitleExtensionsList.Contains(file.Extension.ToLowerInvariant()) ? "Subtitle" : "Video") + (replace ? " (replace)" : "");
            inboxGrid.Rows.Add(false, file.Name, kind, reason ?? (oldInboxFiles.Contains(FileKey(file)) ? "Not sorted yet (left from before)" : "New, not sorted yet"),
                advice, file.FullName);
        }
        int count = inboxGrid.Rows.Count;
        inboxSummary.Text = count == 0 ? "The Inbox is empty." :
            count + (count == 1 ? " file waiting" : " files waiting") + (safe > 0 ? " · " + safe + " safe to delete" : "");
    }

    private static readonly string[] SubtitleExtensionsList = { ".srt", ".ass", ".ssa", ".vtt", ".sub" };

    // Plain advice from the sorter's message: what the user can do with the file.
    private static string InboxAdvice(string reason, FileInfo file)
    {
        if (string.IsNullOrEmpty(reason)) return "Sort it, or leave it";
        string text = reason.ToLowerInvariant();
        if (text.Contains("already exists") || text.Contains("already on the server") || text.Contains("already in"))
            return "Safe to delete (already on the server)";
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
            var lines = files.Where(file => inboxReasons.ContainsKey(file.Name))
                .Select(file => FileKey(file) + "\t" + inboxReasons[file.Name].Replace("\t", " "));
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
                if (saved.TryGetValue(FileKey(file), out reason)) inboxReasons[file.Name] = reason;
            }
        }
        catch (Exception) { }
    }

    // A file left only because the server was slow or busy (or it was still being copied) was already sorted:
    // it is checked again without asking, and is deleted then if the server has it.
    private bool NeedsOnlyRecheck(FileInfo file)
    {
        string reason;
        if (!inboxReasons.TryGetValue(file.Name, out reason)) return false;
        string text = reason.ToLowerInvariant();
        return text.Contains("upload") || text.Contains("debian") || text.Contains("being copied") || text.Contains("empty, open");
    }

    // After a sort: the message for each file it left in the Inbox ("<file name> - <message>").
    private void RecordInboxReasons(string sorterOutput)
    {
        var files = InboxFiles();
        var names = files.Select(file => file.Name).ToList();
        // Reasons of files no longer in the Inbox go; those this sort skipped stay as they were.
        foreach (string gone in inboxReasons.Keys.Where(name => !names.Contains(name, StringComparer.OrdinalIgnoreCase)).ToList())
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
                    inboxReasons[name] = message;
                }
        }
        SaveInboxReasons(files);
        if (selectedTab == 1) RefreshInbox();
    }

    private void DeleteInboxFiles(List<string> paths)
    {
        if (running || paths.Count == 0) return;
        var answer = MessageBox.Show(this,
            "Move " + paths.Count + (paths.Count == 1 ? " file" : " files") + " from the Inbox to the Recycle Bin?",
            "Jellyfin Library", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes) return;
        int failed = 0;
        foreach (string path in paths)
        {
            try
            {
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                inboxReasons.Remove(Path.GetFileName(path));
            }
            catch (Exception) { failed++; }
        }
        SetStatus(failed == 0 ? paths.Count + " file(s) moved to the Recycle Bin." : failed + " file(s) could not be deleted.", failed == 0 ? Muted : Warning);
        NoteSortFinished();
        RefreshInbox();
    }
}
