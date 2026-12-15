using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        // One copy at a time: a second one would only find the sort "already running".
        const string ShowSignal = @"Local\JellyfinLibraryApp.Show";
        bool first;
        var single = new System.Threading.Mutex(true, @"Local\JellyfinLibraryApp", out first);
        if (!first)
        {
            // Opening the app again brings the running copy's window to the front (also while it finishes an
            // upload after being closed), instead of a message.
            if (args.Contains("--minimized", StringComparer.OrdinalIgnoreCase)) return;
            try
            {
                using (var show = System.Threading.EventWaitHandle.OpenExisting(ShowSignal)) show.Set();
                return;
            }
            catch (Exception) { }
            MessageBox.Show("Jellyfin Library is already open: its icon is next to the clock.",
                "Jellyfin Library", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var showSignal = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset, ShowSignal);
        // Files a copy closed half way left behind (this is the only copy of the app, so none is in use now).
        string[] leftovers = Leftovers.Take();
        if (leftovers.Length > 0) Task.Run(() => Leftovers.Remove(leftovers));
        // Anything unexpected is written to the application log before the app reports it.
        Application.ThreadException += (sender, error) => {
            AppLog.Write("Unexpected error", error.Exception.ToString());
            // While the app is closing, errors are only logged: closing never shows an error box.
            if (LibraryWindow.AppClosing) return;
            MessageBox.Show(error.Exception.Message + Environment.NewLine + Environment.NewLine + "Details: " + AppLog.Folder,
                "Jellyfin Library", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        };
        AppDomain.CurrentDomain.UnhandledException += (sender, error) => AppLog.Write("Unexpected error", error.ExceptionObject.ToString());
        var window = new LibraryWindow();
        // Started with Windows: open in the taskbar, not over other windows.
        if (args.Contains("--minimized", StringComparer.OrdinalIgnoreCase)) window.WindowState = FormWindowState.Minimized;
        var listener = new System.Threading.Thread(() => {
            while (showSignal.WaitOne())
            {
                try { if (window.IsHandleCreated && !window.IsDisposed) window.BeginInvoke((Action)window.ShowFromOtherCopy); }
                catch (Exception) { }
            }
        }) { IsBackground = true };
        listener.Start();
        Application.Run(window);
        GC.KeepAlive(single); // the mutex marks this copy as running until the very end
        GC.KeepAlive(showSignal);
    }
}

internal sealed partial class LibraryWindow : Form
{
    private static readonly Color Canvas = Color.FromArgb(14, 17, 26);
    private static readonly Color Surface = Color.FromArgb(24, 29, 43);
    private static readonly Color Raised = Color.FromArgb(38, 46, 65);
    private static readonly Color Ink = Color.FromArgb(232, 242, 251);
    private static readonly Color Muted = Color.FromArgb(161, 185, 205);
    private static readonly Color Accent = Color.FromArgb(125, 213, 255);
    private static readonly Color Warning = Color.FromArgb(255, 203, 132);
    private static readonly Color DropSurface = Color.FromArgb(17, 37, 49);
    private static readonly Color DropHover = Color.FromArgb(22, 58, 67);
    private static readonly Color DropBorder = Color.FromArgb(70, 122, 131);
    private static readonly string[] SubtitleTypes = {".srt",".ass"};
    private static readonly string[] SupportedExtensions = new string[] {
        ".mkv", ".mp4", ".m4v", ".avi", ".mov", ".webm", ".wmv", ".ts", ".m2ts", ".mpg", ".mpeg"
    }.Concat(SubtitleTypes).ToArray();

    private readonly string state;
    private readonly string settingsPath;
    private readonly string legacySettingsPath;
    private readonly string videos;
    private ServerProfiles profiles;
    private string profilesSnapshot;
    private SetupSettings settings;
    private bool configured;
    private bool selectingServer;
    private readonly ComboBox serverPicker;
    private readonly Button chooseFilesButton;
    private readonly RichTextBox output;
    private readonly Panel reportPanel;
    private readonly DataGridView episodeGrid;
    private readonly ComboBox seriesPicker, fileFilter;
    private readonly ComboBox seasonPicker;
    private readonly Label episodeCount;
    private List<EpisodeRow> episodeRows = new List<EpisodeRow>();
    private readonly Label status;
    private readonly Button sortButton;
    private readonly Button setupButton;
    private readonly ThinProgress progress, uploadBar, serverBar;
    private readonly Label sortName, sortDetail, uploadName, uploadDetail, serverName, serverDetail;
    private readonly FlowLayoutPanel tabStrip;
    private Action<int> changePage;
    private readonly ContextMenuStrip[] pageMenus = new ContextMenuStrip[4];
    private readonly List<Label> tabs = new List<Label>();
    private int selectedTab;
    private bool reportLoaded, reportPending;
    private readonly RichTextBox logView;
    private readonly Panel inboxPanel;
    private DataGridView inboxGrid;
    private Label inboxSummary;
    // Why each file was left in the Inbox by the last sort (file name -> the sorter's message).
    private readonly Dictionary<string, string> inboxReasons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    // Time-left estimates: when the current sort's files started, and upload/server rates.
    private DateTime sortStarted, uploadSampleAt, serverSampleAt;
    private long uploadSampleSent;
    private double uploadRate, serverRate;
    private int serverSampleCount = -1, serverPeak;
    private string lastLiveFile;
    private bool running;
    // Servers (by Id) where a movie was added with Import options: their next full sort also retries UNFOUND
    // (movie subtitles may wait there). Cleared only by a sort that really looked at UNFOUND (see RunJob).
    private readonly HashSet<string> retryUnfoundServers = new HashSet<string>(StringComparer.Ordinal);
    // The sort this window runs (see StopSort): its process once started, its state folder, whether it is
    // waiting for another sort's lock, and whether the user pressed Stop sort.
    private volatile Process sortProcess;
    private volatile string sortState;
    private volatile bool sortWaiting, stopRequested;

    public LibraryWindow()
    {
        videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        state = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JellyfinEpisodeInbox");
        settingsPath = Path.Combine(state, "library-servers.json");
        legacySettingsPath = Path.Combine(state, "library-settings.json");
        settings = new SetupSettings {
            Id = SetupSettings.LegacyId, Name = "Local Jellyfin",
            Inbox = Path.Combine(videos, "Inbox"), Shows = Path.Combine(videos, "Shows"),
            Server = SetupSettings.LocalServer, ServerShows = ""
        };
        Text = "Jellyfin Library  "+Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Canvas;
        ForeColor = Ink;
        Font = UiFont(11);
        AutoScaleMode = AutoScaleMode.Dpi;
        MinimumSize = new Size(860, 660);
        var workArea = Screen.PrimaryScreen.WorkingArea;
        Size = new Size(Math.Max(860, Math.Min(1080, workArea.Width - 48)),
            Math.Max(660, Math.Min(820, workArea.Height - 48)));

        // Layout: header (title, server, settings) · drop zone with the two main actions · what is running now
        // (one line and bar per background job, with the time left) · tabs (Results, Inbox, Log, Subtitles) · status.
        var layout = new TableLayoutPanel {
            Dock = DockStyle.Fill, Padding = new Padding(24, 16, 24, 10), ColumnCount = 1, RowCount = 7
        };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 126));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 78));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 132));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        Controls.Add(layout);

        var header = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, Margin = new Padding(0) };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 40));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 200));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 118));
        var logo = new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, Margin = new Padding(0, 4, 4, 10) };
        using (Stream asset = Assembly.GetExecutingAssembly().GetManifestResourceStream("JellyfinLogo"))
        using (Image image = Image.FromStream(asset))
            logo.Image = new Bitmap(image);
        logo.Disposed += (sender, args) => logo.Image.Dispose();
        header.Controls.Add(logo, 0, 0);
        var heading = LabelFor("Jellyfin Library", 19, Ink);
        heading.Font = new Font(heading.Font, FontStyle.Bold);
        heading.Padding = new Padding(6, 0, 0, 6);
        header.Controls.Add(heading, 1, 0);
        serverPicker = FilterBox(190);
        serverPicker.AccessibleName = "Destination server";
        serverPicker.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        serverPicker.Margin = new Padding(0, 0, 10, 10);
        serverPicker.Font = UiFont(11);
        header.Controls.Add(serverPicker, 2, 0);
        setupButton = ActionButton("Settings", false, 118);
        // Same height as the server box beside it, both centred in the header row.
        setupButton.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        setupButton.Height = 34;
        setupButton.Margin = new Padding(0, 0, 0, 10);
        header.Controls.Add(setupButton, 3, 0);
        var top = new TableLayoutPanel { Dock=DockStyle.Fill, RowCount=2, ColumnCount=1, Margin=Padding.Empty };
        top.RowStyles.Add(new RowStyle(SizeType.Absolute,56));
        top.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        top.Controls.Add(header,0,0);
        layout.Controls.Add(top,0,0);


        var dropZone = new TableLayoutPanel {
            Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Padding = new Padding(18, 14, 14, 14),
            BackColor = DropSurface, Margin = new Padding(0, 0, 0, 10)
        };
        dropZone.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        dropZone.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 158));
        dropZone.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 136));
        var dropLabel = LabelFor("Drop media here, even from inside ZIP", 13, Ink);
        dropLabel.Font = new Font(dropLabel.Font, FontStyle.Bold);
        dropZone.Controls.Add(dropLabel, 0, 0);
        chooseFilesButton = ActionButton("Choose Files", true, 150);
        chooseFilesButton.Dock = DockStyle.Fill;
        chooseFilesButton.Margin = new Padding(0, 0, 8, 0);
        dropZone.Controls.Add(chooseFilesButton, 1, 0);
        sortButton = ActionButton("Sort Inbox", false, 136);
        sortButton.Dock = DockStyle.Fill;
        sortButton.Margin = new Padding(0);
        dropZone.Controls.Add(sortButton, 2, 0);
        dropZone.Paint += (sender, args) => {
            using (var border = new Pen(dropZone.BackColor == DropHover ? Accent : DropBorder) { DashStyle = DashStyle.Dash })
                args.Graphics.DrawRectangle(border, 0, 0, dropZone.Width - 1, dropZone.Height - 1);
        };
        layout.Controls.Add(dropZone, 0, 2);

        var workTitle = LabelFor("Transfer progress", 10, Accent);
        layout.Controls.Add(workTitle, 0, 3);
        var work = new TableLayoutPanel {
            Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 6, BackColor = Surface,
            Padding = new Padding(14, 8, 14, 8), Margin = new Padding(0, 0, 0, 8)
        };
        work.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
        work.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        for (int row = 0; row < 3; row++)
        {
            work.RowStyles.Add(new RowStyle(SizeType.Absolute, 25));
            work.RowStyles.Add(new RowStyle(SizeType.Absolute, 13));
        }
        progress = new ThinProgress(Raised, Accent) { Dock = DockStyle.Fill, Margin = new Padding(0, 2, 0, 7) };
        uploadBar = new ThinProgress(Raised, Accent) { Dock = DockStyle.Fill, Margin = new Padding(0, 2, 0, 7) };
        serverBar = new ThinProgress(Raised, Accent) { Dock = DockStyle.Fill, Margin = new Padding(0, 2, 0, 7) };
        sortName = LabelFor("Sorting", 10, Ink);
        uploadName = LabelFor("Uploading to the server", 10, Ink);
        serverName = LabelFor("Server saving", 10, Ink);
        sortDetail = LabelFor("Idle", 10, Muted);
        uploadDetail = LabelFor("Idle", 10, Muted);
        serverDetail = LabelFor("Nothing waiting", 10, Muted);
        foreach (var detail in new[] { sortDetail, uploadDetail, serverDetail }) detail.TextAlign = ContentAlignment.MiddleRight;
        var rows = new[] {
            new Control[] { sortName, sortDetail, progress }, new Control[] { uploadName, uploadDetail, uploadBar },
            new Control[] { serverName, serverDetail, serverBar } };
        for (int row = 0; row < rows.Length; row++)
        {
            work.Controls.Add(rows[row][0], 0, row * 2);
            work.Controls.Add(rows[row][1], 1, row * 2);
            work.Controls.Add(rows[row][2], 0, row * 2 + 1);
            work.SetColumnSpan(rows[row][2], 2);
            ((ThinProgress)rows[row][2]).Style = ProgressBarStyle.Continuous;
        }
        layout.Controls.Add(work, 0, 4);

        tabStrip = new FlowLayoutPanel {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Margin = new Padding(0)
        };
        foreach (string name in new[] { "Transfers", "Inbox", "Activity log", "Subtitles" })
        {
            var tab = new Label {
                Text = name, AutoSize = false, Width = 122, Height = 39, Font = UiFont(11), ForeColor = Muted,
                TextAlign = ContentAlignment.MiddleCenter, Cursor = Cursors.Hand, Margin = new Padding(0, 0, 4, 0)
            };
            int index = tabs.Count;
            tab.MouseEnter += (sender,args) => { if (selectedTab != index) tab.BackColor = Surface; };
            tab.MouseLeave += (sender,args) => tab.BackColor = selectedTab == index ? Raised : Canvas;
            tab.Click += async (sender, args) => await OpenTab(index);
            tab.Paint += (sender, args) => {
                if (index != selectedTab) return;
                using (var line = new SolidBrush(Accent)) args.Graphics.FillRectangle(line, 0, tab.Height - 3, tab.Width, 3);
            };
            tabs.Add(tab);
            tabStrip.Controls.Add(tab);
        }
        var nav = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0) };
        var toolsButton = ActionButton("More",false,166);
        toolsButton.Dock = DockStyle.Right;
        toolsButton.Margin = new Padding(0);
        var toolsHost = new Panel { Dock = DockStyle.Right, Width = 166, Padding = new Padding(0,0,0,19) };
        toolsHost.Controls.Add(toolsButton);
        nav.Controls.Add(tabStrip);
        nav.Controls.Add(toolsHost);
        layout.Controls.Add(nav, 0, 1);
        for(int k=0;k<4;k++) pageMenus[k] = new ContextMenuStrip { Font = UiFont(10), ShowImageMargin = false };
        toolsButton.Click += (sender,args) => {
            if(!running) pageMenus[selectedTab].Show(toolsButton,new Point(toolsButton.Width,toolsButton.Height),ToolStripDropDownDirection.BelowLeft);
        };
        Disposed += (sender,args) => { foreach(var m in pageMenus) m.Dispose(); };
        changePage = index => {
            layout.SuspendLayout();
            bool home = index == 0;
            float scale = nav.Height > 0 ? nav.Height / 58f : 1f;
            dropZone.Visible = work.Visible = workTitle.Visible = home;
            layout.RowStyles[2].Height = home ? 78*scale : 0;
            layout.RowStyles[3].Height = home ? 28*scale : 0;
            layout.RowStyles[4].Height = home ? 132*scale : 0;
            toolsButton.Text = new[] { "Import options", "Inbox options", "Log files", "Sync options" }[index] + "  ▾";
            toolsButton.Enabled = !running;
            layout.ResumeLayout(true);
        };
        setupButton.EnabledChanged += (sender,args) => toolsButton.Enabled = setupButton.Enabled;
        tabs[0].BackColor = Raised;
        toolsButton.Text = "Import options  ▾";

        var content = new Panel { Dock = DockStyle.Fill, BackColor = Surface, Padding = new Padding(12), Margin = new Padding(0) };
        output = new RichTextBox {
            Dock = DockStyle.Fill, BackColor = Surface, ForeColor = Ink,
            Font = UiFont(11), BorderStyle = BorderStyle.None, ReadOnly = true,
            DetectUrls = false, ScrollBars = RichTextBoxScrollBars.Vertical, AccessibleName = "Results"
        };
        content.Controls.Add(output);
        logView = new RichTextBox {
            Dock = DockStyle.Fill, BackColor = Surface, ForeColor = Ink, Font = UiFont(10), BorderStyle = BorderStyle.None,
            ReadOnly = true, DetectUrls = false, ScrollBars = RichTextBoxScrollBars.Vertical, AccessibleName = "Log", Visible = false
        };
        content.Controls.Add(logView);
        inboxPanel = BuildInboxPanel();
        content.Controls.Add(inboxPanel);

        reportPanel = new Panel { Dock = DockStyle.Fill, BackColor = Surface, Visible = false };
        var filters = new FlowLayoutPanel {
            Dock = DockStyle.Top, Height = 42, FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false, Padding = new Padding(0, 3, 0, 0)
        };
        seriesPicker = FilterBox(360);
        seriesPicker.DropDownWidth=480;
        seriesPicker.AccessibleName = "Filter by series";
        seasonPicker = FilterBox(133);
        seasonPicker.AccessibleName = "Filter by season";
        episodeCount = LabelFor("", 9, Muted);
        episodeCount.Dock = DockStyle.None;
        episodeCount.Size = new Size(100, 28);
        episodeCount.Margin = new Padding(14, 0, 0, 0);
        fileFilter = FilterBox(142);
        fileFilter.Items.AddRange(new object[] { "All episodes", "SRT / ASS", "Missing files", "Not indexed" });
        fileFilter.SelectedIndex = 0;
        fileFilter.AccessibleName = "Filter by subtitle file";
        fileFilter.SelectedIndexChanged += (sender,args) => ShowEpisodes();
        var refreshReport = ActionButton("Refresh", false, 95);
        refreshReport.Height = 30;
        refreshReport.Margin = new Padding(8, 0, 0, 0);
        refreshReport.Click += async (sender, args) => await CheckSubtitles();
        filters.Controls.Add(seriesPicker);
        filters.Controls.Add(seasonPicker);
        filters.Controls.Add(fileFilter);
        filters.Controls.Add(refreshReport);
        var syncSelected = ActionButton("Sync Selected", true, 132);
        syncSelected.Height = 30;
        syncSelected.Margin = new Padding(8, 0, 0, 0);
        filters.Controls.Add(syncSelected);
        filters.Controls.Add(episodeCount);
        filters.Resize += (sender,args) => episodeCount.Visible = seriesPicker.SelectedIndex>0 && filters.ClientSize.Width >= syncSelected.Right + 115;
        episodeGrid = EpisodeGrid();
        episodeGrid.AccessibleName = "Subtitle report";
        episodeGrid.MultiSelect = true;
        syncSelected.Enabled = false;
        episodeGrid.SelectionChanged += (sender,args) => {
            int count = episodeGrid.SelectedRows.Cast<DataGridViewRow>().Count(row => row.Tag != null);
            syncSelected.Enabled = count > 0;
            episodeCount.Text = count > 0 ? count + " selected" : episodeGrid.Rows.Count + " episodes";
        };
        syncSelected.Click += async (sender, args) => {
            var picked = episodeGrid.SelectedRows.Cast<DataGridViewRow>().Select(row => row.Tag as string)
                .Where(path => !string.IsNullOrEmpty(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (picked.Count == 0) { SetStatus("Select episodes with external SRT or ASS files. Ctrl or Shift selects several.", Muted); return; }
            if (picked.Count != episodeGrid.SelectedRows.Count &&
                MessageBox.Show(this, "Only " + picked.Count + " selected episodes have SRT or ASS files. Continue with those episodes?", "Subtitle timing", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
            if (running) { SetStatus("Sync waits until the current job ends; try again then.", Muted); return; }
            if (ChooseTiming(picked.Count)) await RunJob(false, syncVideos: picked);
        };
        var prompt = LabelFor("Choose a series to view its seasons and subtitles.",12,Muted);
        prompt.TextAlign = ContentAlignment.MiddleCenter;
        reportPanel.Controls.Add(prompt);
        Action updateSeriesView = () => {
            bool active = seriesPicker.SelectedIndex > 0;
            prompt.Text = seriesPicker.Items.Count<=1 ? "No series found. Refresh to check again." : "Choose a series to view its seasons and subtitles.";
            prompt.Visible = !active;
            seriesPicker.Width = active ? 170 : 360;
            seasonPicker.Visible = fileFilter.Visible = syncSelected.Visible = episodeGrid.Visible = active;
            episodeCount.Visible = active && filters.ClientSize.Width >= syncSelected.Right + 115;
            fileFilter.SelectedIndex = 0;
        };
        seriesPicker.SelectedIndexChanged += (sender,args) => updateSeriesView();
        updateSeriesView();
        reportPanel.Controls.Add(episodeGrid);
        reportPanel.Controls.Add(filters);
        content.Controls.Add(reportPanel);
        layout.Controls.Add(content, 0, 5);

        status = LabelFor("", 9, Muted);
        status.Margin = new Padding(0, 4, 0, 0);
        layout.Controls.Add(status, 0, 6);
        LoadLogView();
        AppLog.Written += text => {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke((Action)(() => AppendLog(text))); } catch (InvalidOperationException) { }
        };

        var menu = new ContextMenuStrip { Font = UiFont(10), ShowImageMargin = false };
        menu.Items.Add("Add Server", null, (sender, args) => Configure(NewServer()));
        menu.Items.Add("Edit Destination", null, (sender, args) => Configure());
        menu.Items.Add("Connected Services", null, (sender, args) => OpenServices());
        pageMenus[1].Items.Add("Open Inbox Folder", null, (sender, args) => OpenInbox());
        pageMenus[2].Items.Add("Open Diagnostic Log", null, (sender, args) => OpenDiagnosticLog());
        pageMenus[1].Items.Add("Retry UNFOUND Now", null, async (sender, args) => await RunJob(false, "", null, false, false, true));
        pageMenus[0].Items.Add("Check All Episode Titles", null, async (sender, args) => await RunJob(false, "", null, true));
        pageMenus[0].Items.Add("Add Movies", null, async (sender, args) => { if (!running) await ChooseMovies(); });
        menu.Items.Add("Reconnect Jellyfin", null, (sender, args) => { if (!running) Connect(); });
        menu.Items.Add("Storage and backups",null,(sender,args)=>ShowStorage());
        pageMenus[2].Items.Add("Retry service updates",null,async (sender,args)=>await RetryServices());
        pageMenus[3].Items.Add("Scan entire library",null,async(sender,args)=>await RunJob(true,fullReport:true));
        SetUpAutomation(menu);
        var switches = new TableLayoutPanel { Dock=DockStyle.Fill, Margin=new Padding(0,0,0,16), ColumnCount=3, RowCount=1 };
        var hints = new ToolTip();
        Disposed += (s,e) => hints.Dispose();
        Action<int,string,Func<bool>,Action,string> addSwitch = (column,caption,read,change,hint) => {
            switches.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.333f));
            var toggle = new QuickSwitch(caption) { Dock=DockStyle.Fill, Checked=read(),
                Margin=new Padding(column==0?0:5,0,column==2?0:5,0) };
            hints.SetToolTip(toggle,hint);
            toggle.Click += (s,e) => { if(!running) change(); toggle.Checked=read(); };

            switches.Controls.Add(toggle,column,0);
        };
        addSwitch(0,"Auto-sync subtitles",()=>SyncNewSubtitles,ToggleSubtitleSync,"Align new subtitle files during import. Manual sync is always available.");
        addSwitch(1,"Auto-sort inbox",()=>AutoSort,ToggleAutoSort,"Sort new files when they arrive in the Inbox.");
        addSwitch(2,"Start with Windows",StartsWithWindows,ToggleStartup,"Launch Jellyfin Library minimized when you sign in.");
        setupButton.EnabledChanged += (s,e) => switches.Enabled=setupButton.Enabled;
        top.Controls.Add(switches,0,1);
        pageMenus[3].Items.Add("How to sync", null, (sender,args) => MessageBox.Show(this,
            "Select episodes with SRT or ASS files. Use Ctrl or Shift to select several.\n\nChoose Sync Selected, then Preview to check timing without saving. Return to Subtitles and choose Apply to save.\n\nFor manual offsets, +1000 ms shows lines one second later. Undo last change restores a matching backup.",
            "Subtitle timing", MessageBoxButtons.OK, MessageBoxIcon.Information));
        Disposed += (sender, args) => menu.Dispose();
        setupButton.Click += (sender, args) => menu.Show(setupButton, new Point(setupButton.Width, setupButton.Height), ToolStripDropDownDirection.BelowLeft);
        chooseFilesButton.Click += async (sender, args) => await ChooseFiles();
        // While a sort runs the button reads «Stop sort» (see RunJob).
        sortButton.Click += async (sender, args) => {
            if (running) { StopSort(); return; }
            await RunJob(false, includeOld: true);
        };
        serverPicker.SelectedIndexChanged += (sender, args) => SelectServer();
        seriesPicker.SelectedIndexChanged += async (sender, args) => {
            if(loadingSeries)return;
            var choice=seriesPicker.SelectedItem as SeriesChoice;
            if(choice!=null){
                episodeRows.Clear();UpdateSeasonFilter();
                if(!running) await RunJob(true,series:choice);
            }else UpdateSeasonFilter();
        };
        seasonPicker.SelectedIndexChanged += (sender, args) => ShowEpisodes();
        Shown += (sender, args) => {
            LoadSettings();
            StartAutomation();
        };

        foreach (Control target in new Control[] { this, header, dropZone, dropLabel, chooseFilesButton, sortButton, content, output, logView, reportPanel, episodeGrid, inboxGrid })
        {
            target.AllowDrop = true;
            bool inDropZone = target == dropZone || target == dropLabel || target == chooseFilesButton;
            DragEventHandler setDropEffect = (sender, args) => {
                args.Effect = !running && CanImportDrop(args.Data) &&
                    (args.AllowedEffect & DragDropEffects.Copy) != 0 ? DragDropEffects.Copy : DragDropEffects.None;
                if (inDropZone) dropZone.BackColor = args.Effect == DragDropEffects.Copy ? DropHover : DropSurface;
            };
            target.DragEnter += setDropEffect;
            target.DragOver += setDropEffect;
            target.DragLeave += (sender, args) => dropZone.BackColor = DropSurface;
            target.DragDrop += async (sender, args) => {
                dropZone.BackColor = DropSurface;
                args.Effect = DragDropEffects.None;
                if (running || (args.AllowedEffect & DragDropEffects.Copy) == 0 || (!configured && !Configure())) return;
                using (var batch = new ArchiveDrop()) {
                    try {
                        SetBusy(true);
                        SetStatus("Reading dropped files...", Muted);
                        // Files inside a ZIP are read before the drop ends, so the window is busy meanwhile: show why.
                        Update();
                        string[] files;
                        try {
                            files = batch.Read(args.Data, string.IsNullOrEmpty(settings.Shows));
                        } finally { SetBusy(false); }
                        if (files.Length == 0) throw new IOException("Select supported videos or SRT / ASS subtitles inside the ZIP.");
                        args.Effect = DragDropEffects.Copy;
                        await ImportDroppedFiles(files);
                    } catch (Exception error) {
                        SetStatus("Import failed: " + error.Message, Warning);
                    }
                }
            };
        }
        FormClosing += (sender, args) => {
            // No new automatic sorts once closing starts.
            closing = true;
            AppClosing = true;
            StopWorkers();
            autoSortTimer.Stop();
            serverQueueTimer.Stop();
            lockRetry.Stop();
            jellyfinFollowUp.Stop();
            if (inboxWatcher != null) inboxWatcher.EnableRaisingEvents = false;
        };
    }

    private sealed class QuickSwitch : CheckBox
    {
        public QuickSwitch(string caption)
        {
            Text=AccessibleName=caption; AutoCheck=false; AutoSize=false; Cursor=Cursors.Hand;
            Font=UiFont(10); DoubleBuffered=true; TabStop=true;
            SetStyle(ControlStyles.ResizeRedraw,true);
            CheckedChanged += (s,e) => Invalidate();
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g=e.Graphics;
            g.SmoothingMode=SmoothingMode.AntiAlias;
            g.Clear(Enabled && ClientRectangle.Contains(PointToClient(Cursor.Position)) ? Raised : Surface);
            int h=Math.Max(16,(int)(Height*.41)), w=h*2, x=Width-w-12, y=(Height-h)/2;
            Color tint=Checked?Accent:Color.FromArgb(95,108,132);
            using(var b=new SolidBrush(Enabled?tint:Muted)){
                g.FillEllipse(b,x,y,h,h);g.FillRectangle(b,x+h/2,y,w-h,h);g.FillEllipse(b,x+w-h,y,h,h);
            }
            using(var dot=new SolidBrush(Checked?Canvas:Ink)) g.FillEllipse(dot, x+(Checked?w-h:0)+3,y+3,h-6,h-6);
            var flags=TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.EndEllipsis;
            int label=TextRenderer.MeasureText("OFF",Font).Width+3;
            TextRenderer.DrawText(g,Text,Font,new Rectangle(9,0,x-label-12,Height),Enabled?Ink:Muted,flags);
            TextRenderer.DrawText(g,Checked?"ON":"OFF",Font,new Rectangle(x-label-4,0,label,Height),Checked&&Enabled?Accent:Muted,flags|TextFormatFlags.HorizontalCenter);
            if(Focused) ControlPaint.DrawFocusRectangle(g,new Rectangle(2,2,Width-4,Height-4),Ink,Surface);
        }
        protected override void OnMouseEnter(EventArgs e){base.OnMouseEnter(e);Invalidate();}
        protected override void OnMouseLeave(EventArgs e){base.OnMouseLeave(e);Invalidate();}
    }

    internal static Font UiFont(float size)
    {
        return new Font("Segoe UI", size, FontStyle.Regular, GraphicsUnit.Point);
    }

    internal static Label LabelFor(string text, float size, Color color)
    {
        return new Label {
            Dock = DockStyle.Fill, Text = text, ForeColor = color, Font = UiFont(size),
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true, Margin = new Padding(0)
        };
    }

    internal static FlowLayoutPanel ButtonRow()
    {
        return new FlowLayoutPanel {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false, Margin = new Padding(0, 3, 0, 0)
        };
    }

    internal static Button ActionButton(string text, bool primary, int width)
    {
        var button = new Button {
            Text = text, Width = width, Height = 42, FlatStyle = FlatStyle.Flat,
            BackColor = primary ? Accent : Raised, ForeColor = primary ? Canvas : Ink,
            UseVisualStyleBackColor = false, Cursor = Cursors.Hand, Margin = new Padding(0, 2, 9, 0)
        };
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(126, 239, 217) : Color.FromArgb(42, 65, 84);
        button.FlatAppearance.MouseDownBackColor = primary ? Color.FromArgb(67, 200, 176) : Color.FromArgb(23, 42, 58);
        // Windows draws a disabled flat button in light grey; here it keeps the dark style, only dimmed.
        button.Paint += (sender, args) => {
            if (button.Enabled) return;
            using (var fill = new SolidBrush(primary ? Color.FromArgb(52, 120, 108) : Color.FromArgb(24, 40, 55)))
                args.Graphics.FillRectangle(fill, button.ClientRectangle);
            TextRenderer.DrawText(args.Graphics, button.Text, button.Font, button.ClientRectangle,
                primary ? Canvas : Color.FromArgb(112, 134, 153),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        };
        return button;
    }

    private async Task ChooseFiles()
    {
        if (running || (!configured && !Configure())) return;
        if (string.IsNullOrEmpty(settings.Shows)) { await ChooseMovies(); return; }
        using (var dialog = new OpenFileDialog {
            Title = "Choose files for " + settings.Name,
            Multiselect = true,
            Filter = "Episodes and subtitles|" + string.Join(";", SupportedExtensions.Select(extension => "*" + extension)) + "|All files|*.*"
        })
        {
            if (dialog.ShowDialog(this) == DialogResult.OK) await ImportDroppedFiles(dialog.FileNames);
        }
    }

    private async Task ChooseMovies()
    {
        if (running || ((!configured || string.IsNullOrEmpty(settings.Movies)) && !Configure())) return;
        if (string.IsNullOrEmpty(settings.Movies)) { SetStatus("Enter a Movies folder in Settings first.", Warning); return; }
        using (var dialog = new OpenFileDialog {
            Title = "Choose movies for " + settings.Name,
            Multiselect = true,
            Filter = "Movie files|" + string.Join(";", ServiceConnections.MovieExtensions.Select(extension => "*" + extension))
        })
        {
            if (dialog.ShowDialog(this) == DialogResult.OK) await ImportMovies(dialog.FileNames);
        }
    }

    private async Task ImportMovies(string[] paths)
    {
        string root = settings.Movies;
        if (running || !Directory.Exists(root)) { SetStatus("The Movies folder is unavailable. Open its share in File Explorer.", Warning); return; }
        SetBusy(true);
        SetStatus("Copying movies to " + settings.Name + "…", Muted);
        try
        {
            int copied = 0;
            var messages = new List<string>();
            await Task.Run(() => {
                int number = 0;
                var uploads = new List<Dictionary<string, string>>();
                foreach (string path in paths)
                {
                    string name = Path.GetFileNameWithoutExtension(path);
                    JobLine("##P|Adding movies|" + (++number) + "|" + paths.Length + "|-1|" + Path.GetFileName(path));
                    try
                    {
                        if (SetupSettings.IsWithin(Path.GetFullPath(path), root)) throw new IOException("The file is already in Movies.");
                        if (string.IsNullOrEmpty(settings.UploadShare))
                        {
                            ServiceConnections.CopyMovieFile(root, name, name, path);
                            copied++;
                            messages.Add("Added " + Path.GetFileName(path));
                        }
                        else
                        {
                            var destination = Path.Combine(root, name, Path.GetFileName(path));
                            if (Directory.Exists(Path.GetDirectoryName(destination)) && Directory.EnumerateFiles(Path.GetDirectoryName(destination))
                                .Any(existing => ServiceConnections.MovieExtensions.Contains(Path.GetExtension(existing), StringComparer.OrdinalIgnoreCase)))
                                throw new IOException("The movie folder already contains a video.");
                            uploads.Add(new Dictionary<string, string> {
                                { "Library", settings.MoviesLabel }, { "Root", root }, { "Source", path }, { "Destination", destination }
                            });
                        }
                    }
                    catch (Exception error) { messages.Add(Path.GetFileName(path) + " — " + error.Message); }
                }
                if (uploads.Count == 0) return;
                // All movies are sent in one run: each is queued on the server while the next is copied, then all are awaited.
                string batch = Path.Combine(ProfileState(settings), "movie-uploads.json");
                Directory.CreateDirectory(Path.GetDirectoryName(batch));
                File.WriteAllText(batch, new JavaScriptSerializer().Serialize(uploads), new UTF8Encoding(false));
                string command = "& " + Literal(BundledTransfer()) + " -Upload " + Literal(settings.UploadShare) +
                    " -Batch " + Literal(batch) + " -Journal " + Literal(Path.Combine(ProfileState(settings), "movie-partial-files.txt")) +
                    " -ProgressLines";
                var job = RunPowerShell(command, line => { if (line.StartsWith("##P|", StringComparison.Ordinal)) JobLine(line); });
                var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string line in job.Output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string[] parts = line.Split(new[] { '|' }, 3);
                    if (parts.Length >= 2 && parts[0] == "OK") { copied++; reported.Add(parts[1]); messages.Add("Added " + Path.GetFileName(parts[1])); }
                    else if (parts.Length == 3 && parts[0] == "ERROR") { reported.Add(parts[1]); messages.Add(Path.GetFileName(parts[1]) + " — " + parts[2]); }
                }
                foreach (var upload in uploads.Where(upload => !reported.Contains(upload["Source"])))
                    messages.Add(Path.GetFileName(upload["Source"]) + " — " + (job.Code != 0 ? FormatSortOutput("", job.Errors) : "No result from the upload."));
            });
            if (copied > 0)
            {
                try
                {
                    string tokenPath = SessionPath();
                    if (File.Exists(tokenPath))
                    {
                        byte[] token = ProtectedData.Unprotect(Convert.FromBase64String(File.ReadAllText(tokenPath)), null, DataProtectionScope.CurrentUser);
                        try
                        {
                            using (var client = ServiceConnections.MakeClient())
                                await ServiceConnections.Request(client, new ServiceConnection { Address = settings.Server, Key = Encoding.UTF8.GetString(token) },
                                    HttpMethod.Post, "/Library/Refresh", header: "X-Emby-Token");
                            messages.Add("Jellyfin library scan requested.");
                        }
                        finally { Array.Clear(token, 0, token.Length); }
                    }
                    else messages.Add("Select Connect to enable Jellyfin library updates.");
                }
                catch (Exception error) { messages.Add("Jellyfin scan was unavailable: " + error.Message); }
            }
            if (copied != paths.Length || messages.Any(line => line.StartsWith("Jellyfin scan was unavailable", StringComparison.Ordinal)))
                AppLog.Write("Movies on " + settings.Name + ": " + (paths.Length - copied) + " not added", string.Join(Environment.NewLine, messages));
            ShowText(string.Join(Environment.NewLine, messages));
            if (copied > 0) retryUnfoundServers.Add(settings.Id ?? "");
            SetStatus(copied + (copied == 1 ? " movie copied." : " movies copied."), copied == paths.Length ? Accent : Warning);
        }
        finally { SetBusy(false); }
    }

    private void OpenServices()
    {
        if (!configured && !Configure()) return;
        using (var dialog = new ServiceConnectionsDialog(ProfileState(settings)))
            dialog.ShowDialog(this);
    }

    private void OpenInbox()
    {
        if (!configured && !Configure()) return;
        try { Process.Start("explorer.exe", Quote(settings.Inbox)); }
        catch (Exception error) { SetStatus(error.Message, Warning); }
    }

    // Written by the sorter: for each file, the name it read, the libraries and folders it searched, and the result.
    private void OpenDiagnosticLog()
    {
        if (!configured && !Configure()) return;
        string log = Path.Combine(ProfileState(settings), "sort-diagnostic.log");
        if (!File.Exists(log)) { SetStatus("No diagnostic log yet. Sort some files first.", Warning); return; }
        try { Process.Start("notepad.exe", Quote(log)); }
        catch (Exception error) { SetStatus(error.Message, Warning); }
    }

    private bool Connect()
    {
        if (!configured && !Configure()) return false;
        using (var dialog = new JellyfinLogin(settings.Server, SessionPath()))
        {
            if (dialog.ShowDialog(this) != DialogResult.OK) return false;
            
            SetStatus("Connected to " + settings.Name + ".", Accent);
            return true;
        }
    }


    private void LoadSettings()
    {
        string warning = null;
        profiles = new ServerProfiles { ActiveId = settings.Id, Servers = new List<SetupSettings> { settings } };
        try
        {
            string preset = Path.Combine(Application.StartupPath,"FirstInbox.txt");
            if (!File.Exists(settingsPath) && !File.Exists(legacySettingsPath) && File.Exists(preset)) {
                string path = File.ReadAllText(preset).Trim();
                if (Directory.Exists(path) && Path.IsPathRooted(path)) settings.Inbox = path;
            }
            if (File.Exists(settingsPath))
            {
                profilesSnapshot = File.ReadAllText(settingsPath);
                var saved = new JavaScriptSerializer().Deserialize<ServerProfiles>(profilesSnapshot);
                saved.Validate();
                profiles = saved;
                settings = profiles.Servers.FirstOrDefault(server => server.Id == profiles.ActiveId) ?? profiles.Servers[0];
            }
            else if (File.Exists(legacySettingsPath))
            {
                var old = new JavaScriptSerializer().Deserialize<SetupSettings>(File.ReadAllText(legacySettingsPath));
                old.Id = SetupSettings.LegacyId;
                old.Name = old.Server == SetupSettings.LocalServer ? "Local Jellyfin" : "Current Jellyfin Server";
                old.Configured = true;
                old.Validate();
                profiles.Servers[0] = settings = old;
            }
            else if (Directory.Exists(settings.Inbox) && Directory.Exists(settings.Shows) &&
                File.Exists(Path.Combine(state, "jellyfin-episode-inbox.ps1")))
            {
                settings.Validate();
                settings.Configured = true;
            }
        }
        catch (Exception error) { warning = error.Message; }
        UpdateDestination();
        if (warning != null) SetStatus(warning, Warning);
    }

    private SetupSettings NewServer()
    {
        int number = profiles.Servers.Count + 1;
        string inbox;
        do { inbox = Path.Combine(videos, "Jellyfin Inboxes", "Server " + number++); }
        while (Directory.Exists(inbox) || profiles.Servers.Any(server => PathsOverlap(server.Inbox, inbox)));
        return new SetupSettings {
            Id = Guid.NewGuid().ToString("N"), Name = "", Inbox = inbox, Shows = "", Server = "", ServerShows = ""
        };
    }

    private void UpdateDestination()
    {
        SetInboxCount(0);
        reportLoaded = false;
        episodeRows = new List<EpisodeRow>();
        episodeGrid.Rows.Clear();
        seriesPicker.Items.Clear();
        seasonPicker.Items.Clear();
        configured = settings.Configured;
        selectingServer = true;
        try
        {
            serverPicker.Items.Clear();
            serverPicker.Items.AddRange(profiles.Servers.Cast<object>().ToArray());
            serverPicker.SelectedItem = settings;
        }
        finally { selectingServer = false; }
        ShowText(configured ? "Choose files or drop them here to start. You can follow each transfer on this page." : "Select Settings > Connect to Server to set up your server.");
        // A job that is still running keeps the window busy until it ends.
        if (!running) SetBusy(false);
        SetStatus(configured ? "Ready for " + settings.Name : "Set up a destination to get started.", Muted);
        if(configured)NoteSortFinished();
        WatchInbox();
    }

    private void SelectServer()
    {
        var selected = serverPicker.SelectedItem as SetupSettings;
        if (selectingServer || selected == null || selected.Id == settings.Id) return;
        // The picker stays enabled during a job (a disabled one loses the dark style); a choice made then is undone.
        if (running) {
            selectingServer = true;
            try { serverPicker.SelectedItem = settings; }
            finally { selectingServer = false; }
            return;
        }
        if (!selected.Configured)
        {
            if (!Configure(selected)) UpdateDestination();
            return;
        }
        try
        {
            SaveProfiles(new ServerProfiles { ActiveId = selected.Id, Servers = profiles.Servers });
            settings = selected;
            UpdateDestination();
        }
        catch (Exception error)
        {
            UpdateDestination();
            SetStatus(error.Message, Warning);
        }
    }

    private bool Configure(SetupSettings edit = null)
    {
        edit = edit ?? settings;
        using (var dialog = new SetupDialog(edit, SessionPath(edit), saved => SaveServer(edit, saved)))
        {
            if (dialog.ShowDialog(this) != DialogResult.OK) return false;
            settings = dialog.Settings;
            UpdateDestination();
            if (dialog.Session != null)
            {
                try { SaveSession(SessionPath(), dialog.Session);  }
                catch (IOException) { SetStatus("Destination saved. Select Connect to save your Jellyfin sign-in.", Warning); }
                catch (UnauthorizedAccessException) { SetStatus("Destination saved. Select Connect to save your Jellyfin sign-in.", Warning); }
            }
            return true;
        }
    }

    private void SaveServer(SetupSettings edit, SetupSettings saved)
    {
        var others = profiles.Servers.Where(server => server.Id != edit.Id).ToList();
        if (others.Any(server => string.Equals(server.Name, saved.Name, StringComparison.CurrentCultureIgnoreCase)))
            throw new InvalidOperationException("Choose a different server name.");
        if (others.Any(server => PathsOverlap(server.Inbox, saved.Inbox) ||
            PathsOverlap(server.Shows, saved.Inbox) || PathsOverlap(server.Movies, saved.Inbox) ||
            PathsOverlap(server.Inbox, saved.Shows) || PathsOverlap(server.Inbox, saved.Movies)))
            throw new InvalidOperationException("Choose a separate Inbox outside all library folders.");
        if (edit.Configured && (!string.Equals(edit.Server, saved.Server, StringComparison.Ordinal) ||
            !string.Equals(edit.Shows, saved.Shows, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(edit.ServerShows, saved.ServerShows, StringComparison.Ordinal)))
            saved.Id = Guid.NewGuid().ToString("N");
        saved.Configured = true;
        if (saved.UploadShare.Length > 0)
        {
            foreach (string folder in saved.AllShowFolders().Concat(new[] { saved.Movies, saved.UploadShare }).Where(path => path.Length > 0))
                if (!Directory.Exists(folder)) throw new InvalidOperationException("Open " + folder + " in File Explorer and check your Samba sign-in.");
            CheckLibraryAccess(saved.UploadShare);
        }
        else
        {
            if (saved.Shows.Length > 0) CheckLibraryAccess(saved.Shows);
            if (saved.Movies.Length > 0)
            {
                if (!Directory.Exists(saved.Movies)) throw new InvalidOperationException("Open the Movies share in File Explorer and check write access.");
                CheckLibraryAccess(saved.Movies);
            }
        }
        Directory.CreateDirectory(saved.Inbox);
        if ((File.GetAttributes(saved.Inbox) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Choose an Inbox folder that is not a link.");
        var servers = profiles.Servers.Select(server => server.Id == edit.Id ? saved : server).ToList();
        if (!profiles.Servers.Any(server => server.Id == edit.Id)) servers.Add(saved);
        SaveProfiles(new ServerProfiles { ActiveId = saved.Id, Servers = servers });
    }

    private static bool PathsOverlap(string first, string second)
    {
        return !string.IsNullOrEmpty(first) && !string.IsNullOrEmpty(second) &&
            (first.Equals(second, StringComparison.OrdinalIgnoreCase) ||
            SetupSettings.IsWithin(first, second) || SetupSettings.IsWithin(second, first));
    }

    private void SaveProfiles(ServerProfiles updated)
    {
        Directory.CreateDirectory(state);
        using (File.Open(Path.Combine(state, "library-servers.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            string current = File.Exists(settingsPath) ? File.ReadAllText(settingsPath) : null;
            if (profilesSnapshot != current)
                throw new InvalidOperationException("The server list changed in another window. Reopen the app.");
            string json = new JavaScriptSerializer().Serialize(updated);
            WriteAtomically(settingsPath, Encoding.UTF8.GetBytes(json));
            profilesSnapshot = json;
            profiles = updated;
        }
    }

    private string ProfileState(SetupSettings server)
    {
        return server.Id == SetupSettings.LegacyId ? state : Path.Combine(state, "servers", server.Id);
    }

    private static void CheckLibraryAccess(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Choose a library folder that is not a link.");
            string probe = Path.Combine(folder, ".jellyfin-" + Guid.NewGuid().ToString("N") + ".tmp");
            using (var test = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.DeleteOnClose))
            {
                test.WriteByte(0);
                test.Flush(true);
            }
        }
        catch (IOException)
        {
            throw new InvalidOperationException("Unable to write to " + folder + ". Check the share in File Explorer.");
        }
        catch (UnauthorizedAccessException)
        {
            throw new InvalidOperationException("Your Windows account needs write access to " + folder + ".");
        }
    }

    private string SessionPath() { return SessionPath(settings); }

    private string SessionPath(SetupSettings selected)
    {
        string name = selected.Server == SetupSettings.LocalServer ? "jellyfin-session.dpapi" :
            "jellyfin-session-" + Fingerprint(Encoding.UTF8.GetBytes(selected.Server ?? "")) + ".dpapi";
        return Path.Combine(ProfileState(selected), name);
    }

    private static void SaveSession(string path, string encrypted)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        WriteAtomically(path, Encoding.ASCII.GetBytes(encrypted));
    }

    private static async Task<LibraryFolder[]> GetLibraryFolders(string server, string encrypted)
    {
        byte[] token = ProtectedData.Unprotect(Convert.FromBase64String(encrypted), null, DataProtectionScope.CurrentUser);
        try
        {
            var connection = new ServiceConnection { Address = server, Key = Encoding.UTF8.GetString(token) };
            using (var client = ServiceConnections.MakeClient())
                return ReadLibraryFolders(await ServiceConnections.Request(client, connection, HttpMethod.Get,
                    "/Library/VirtualFolders", header: "X-Emby-Token"));
        }
        finally { Array.Clear(token, 0, token.Length); }
    }

    private static LibraryFolder[] ReadLibraryFolders(string json)
    {
        var libraries = new JavaScriptSerializer().Deserialize<ServerLibrary[]>(json);
        if (libraries == null) throw new InvalidOperationException("Jellyfin did not return a library list.");
        return libraries
            .Where(library => library != null && library.Locations != null &&
                (string.IsNullOrWhiteSpace(library.CollectionType) ||
                 string.Equals(library.CollectionType, "tvshows", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(library.CollectionType, "mixed", StringComparison.OrdinalIgnoreCase)))
            .SelectMany(library => library.Locations.Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => new LibraryFolder { Name = library.Name ?? "Library", Path = path }))
            .OrderBy(folder => folder.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(folder => folder.Path).ToArray();
    }

    private sealed class ServerLibrary
    {
        public string Name { get; set; }
        public string CollectionType { get; set; }
        public string[] Locations { get; set; }
    }

    private sealed class LibraryFolder
    {
        public string Name { get; set; }
        public string Path { get; set; }
        public override string ToString() { return Name + " — " + Path; }
    }

    private static LibraryFolder PickLibrary(IWin32Window owner, LibraryFolder[] folders, string previous)
    {
        if (folders.Length == 0)
            throw new InvalidOperationException("Jellyfin did not return any existing TV Shows or Mixed library folders.");
        using (var picker = new Form {
            Text = "Choose an existing Jellyfin library", ClientSize = new Size(660, 290),
            StartPosition = FormStartPosition.CenterParent, MinimumSize = new Size(430, 240),
            AutoScaleMode = AutoScaleMode.Dpi, BackColor = Canvas, ShowInTaskbar = false
        })
        {
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1, Padding = new Padding(16) };
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
            var list = new ListBox {
                Dock = DockStyle.Fill, Font = UiFont(11), BackColor = Surface, ForeColor = Ink,
                BorderStyle = BorderStyle.FixedSingle, HorizontalScrollbar = true, AccessibleName = "Existing Jellyfin libraries"
            };
            list.Items.AddRange(folders);
            list.SelectedIndex = Math.Max(0, Array.FindIndex(folders, folder => folder.Path == previous));
            var actions = ButtonRow();
            var use = ActionButton("Use Folder", true, 112);
            use.DialogResult = DialogResult.OK;
            actions.Controls.Add(use);
            var cancel = ActionButton("Cancel", false, 92);
            cancel.DialogResult = DialogResult.Cancel;
            actions.Controls.Add(cancel);
            picker.AcceptButton = use;
            picker.CancelButton = cancel;
            layout.Controls.Add(list, 0, 0);
            layout.Controls.Add(actions, 0, 1);
            picker.Controls.Add(layout);
            return picker.ShowDialog(owner) == DialogResult.OK ? list.SelectedItem as LibraryFolder : null;
        }
    }

    private static string Fingerprint(byte[] bytes)
    {
        using (var hash = SHA256.Create()) return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "");
    }

    internal static void WriteAtomically(string path, byte[] content)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, content);
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        finally { File.Delete(temporary); }
    }

    private string BundledSorter()
    {
        return BundledScript("EpisodeSorter", "sorter");
    }

    private string BundledTransfer()
    {
        return BundledScript("ProtectedTransfer", "protected-transfer");
    }

    private string timingMode = "Automatic", timingTrack = "Arabic";
    private int timingDelay;
    private bool timingPreview;
    private bool ChooseTiming(int count)
    {
        if (timingMode == "Undo last change") timingMode = "Automatic";
        using (var window = new Form {
            Text = "Subtitle timing", BackColor = Canvas, ForeColor = Ink, Font = UiFont(10),
            StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false,
            AutoScaleMode = AutoScaleMode.Dpi, FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false, MinimizeBox = false, ClientSize = new Size(496, 342)
        })
        {
            var summary = LabelFor(count + (count == 1 ? " episode selected" : " episodes selected"), 14, Accent);
            var explanation = LabelFor("", 10, Muted);
            var languages = FilterBox(280);
            languages.Items.AddRange(new object[] { "Arabic", "English", "All" });
            languages.SelectedItem = timingTrack;
            var method = FilterBox(280);
            method.Items.AddRange(new object[] { "Automatic", "Manual offset", "Undo last change" });
            method.SelectedItem = timingMode;
            var shift = new NumericUpDown { Minimum = -180000, Maximum = 180000, Increment = 50,
                Value = timingDelay, BackColor = Raised, ForeColor = Ink, Font = UiFont(12), BorderStyle = BorderStyle.FixedSingle };
            var back = ActionButton("Cancel", false, 102);
            var preview = ActionButton("Preview", false, 120);
            var apply = ActionButton("Apply", true, 130);
            var offsetLabel = LabelFor("Offset (ms)", 10, Ink);
            Action<Control,int,int,int,int> place = (control,x,y,w,h) => {
                control.Dock = DockStyle.None;
                control.SetBounds(x,y,w,h);
                window.Controls.Add(control);
            };
            place(summary,24,15,440,34);
            place(LabelFor("Language",10,Ink),24,66,140,30);
            place(languages,175,66,295,30);
            place(LabelFor("Timing",10,Ink),24,111,140,30);
            place(method,175,111,295,30);
            place(offsetLabel,24,156,140,30);
            place(shift,175,156,295,30);
            place(explanation,24,192,448,70);
            place(back,24,277,102,40);
            place(preview,208,277,120,40);
            place(apply,340,277,130,40);
            Action update = () => {
                bool manual = method.SelectedIndex == 1, undo = method.SelectedIndex == 2;
                shift.Visible = offsetLabel.Visible = manual;
                explanation.Top = manual ? 192 : 151;
                window.ClientSize = new Size(496, manual ? 342 : 294);
                back.Top = preview.Top = apply.Top = manual ? 277 : 229;
                preview.Enabled = !undo && (!manual || shift.Value != 0);
                apply.Enabled = !manual || shift.Value != 0;
                apply.Text = undo ? "Restore" : "Apply";
                explanation.Text = manual ? "Positive values show lines later. Negative values show them earlier. Preview checks the video bounds without saving."
                    : undo ? "Restore the matching backup for each selected file. Files changed outside this app are skipped."
                    : "Uses an embedded text track first, then audio. Uncertain matches are skipped. Preview shows the proposed timing without saving.";
            };
            method.SelectedIndexChanged += (s,e) => update();
            shift.ValueChanged += (s,e) => update();
            update();
            preview.DialogResult = DialogResult.Yes;
            apply.DialogResult = DialogResult.OK;
            back.DialogResult = DialogResult.Cancel;
            window.CancelButton = back;
            var choice = window.ShowDialog(this);
            if (choice != DialogResult.Yes && choice != DialogResult.OK) return false;
            timingMode = (string)method.SelectedItem;
            timingTrack = (string)languages.SelectedItem;
            timingDelay = (int)shift.Value;
            timingPreview = choice == DialogResult.Yes;
            return true;
        }
    }


    private string BundledScript(string resourceName, string fileName, string extension = ".ps1")
    {
        using (var script = new MemoryStream())
        {
            using (Stream resource = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName))
                resource.CopyTo(script);
            byte[] bytes = script.ToArray();
            string revision = Fingerprint(bytes);
            string path = Path.Combine(state, fileName + "-" + revision + extension);
            if (!File.Exists(path) || Fingerprint(File.ReadAllBytes(path)) != revision)
                WriteAtomically(path, bytes);
            return path;
        }
    }

    private async Task ImportDroppedFiles(string[] paths)
    {
        if (running || (!configured && !Configure())) return;
        if (string.IsNullOrEmpty(settings.Shows)) { await ImportMovies(paths); return; }
        SetBusy(true);
        SetStatus("Preparing files for " + settings.Name + "…", Muted);
        ShowText("Preparing " + paths.Length + (paths.Length == 1 ? " file…" : " files…"));
        var messages = new List<string>();
        var staged = new List<string>();
        var stagingClock = Stopwatch.StartNew();
        try
        {
            await Task.Run(() => {
                for (int index = 0; index < paths.Length; index++)
                {
                    string path = paths[index], name = Path.GetFileName(path), step = "##P|Copying to Inbox|" + (index + 1) + "|" + paths.Length + "|";
                    JobLine(step + "-1|" + name);
                    try
                    {
                        string stagedPath;
                        string problem = StageDroppedFile(path, settings, percent => JobLine(step + percent + "|" + name), out stagedPath);
                        if (problem == null) staged.Add(stagedPath);
                        else messages.Add(name + " — " + problem);
                    }
                    catch (Exception error) { messages.Add(name + " — " + error.Message); }
                }
            });
        }
        finally { SetBusy(false); }
        stagingSeconds = stagingClock.Elapsed.TotalSeconds;
        string notes = string.Join(Environment.NewLine, messages);
        if (staged.Count > 0) await RunJob(false, notes, staged);
        else
        {
            ShowText(notes);
            SetStatus("No files are ready to sort.", Warning);
        }
    }

    private static string StageDroppedFile(string path, SetupSettings setup, Action<int> onPercent, out string staged)
    {
        staged = null;
        path = Path.GetFullPath(path);
        if (!File.Exists(path) || !SupportedExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            return "Choose an episode or an SRT or ASS subtitle file.";
        if (setup.AllShowFolders().Any(folder => SetupSettings.IsWithin(path, folder))) return "The file is already in a TV library folder.";
        if (!Directory.Exists(setup.Inbox)) return "The Inbox folder is unavailable.";
        if ((File.GetAttributes(setup.Inbox) & FileAttributes.ReparsePoint) != 0) return "Choose an Inbox folder that is not a link.";
        string destination = Path.Combine(setup.Inbox, Path.GetFileName(path));
        if (destination.Equals(path, StringComparison.OrdinalIgnoreCase)) { staged = path; return null; }
        if (File.Exists(destination)) return "A file with this name is already in the Inbox. Select Sort Inbox to retry.";
        // A file another program still has open for writing (a download in progress) is not taken yet:
        // opening it while allowing only readers fails exactly then. A player that is only reading it is fine.
        try { using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read)) { } }
        catch (IOException) { return "The file is still being written (a download that has not finished). Drop it again when it is complete."; }
        // A video on the same drive as the Inbox is linked, not copied: no second copy of a large file, and the
        // original stays where it was. Subtitles are copied, because the sorter may repair them in place.
        if (!Path.GetExtension(path).Equals(".srt", StringComparison.OrdinalIgnoreCase) &&
            !Path.GetExtension(path).Equals(".ass", StringComparison.OrdinalIgnoreCase) &&
            FileLinks.TryHardLink(path, destination))
        {
            onPercent(100);
            staged = destination;
            return null;
        }
        string temporary = Path.Combine(setup.Inbox, Guid.NewGuid().ToString("N") + ".incoming");
        Leftovers.Add(temporary);
        try
        {
            using (var source = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var target = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[4 << 20];
                long length = Math.Max(1, source.Length), done = 0;
                int read, shown = -1;
                while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    target.Write(buffer, 0, read);
                    done += read;
                    int percent = (int)(done * 100 / length);
                    if (percent != shown) { onPercent(percent); shown = percent; }
                }
            }
            File.Move(temporary, destination);
            staged = destination;
            return null;
        }
        finally { File.Delete(temporary); Leftovers.Done(temporary); }
    }

    private void ShowText(string text)
    {
        SelectTab(0);
        output.Text = text;
        output.SelectionStart = 0;
        output.ScrollToCaret();
    }

    private static ComboBox FilterBox(int width)
    {
        return new DarkComboBox(Raised, Ink, Muted, Color.FromArgb(42, 65, 84)) {
            Width = width, Margin = new Padding(0, 0, 7, 5)
        };
    }

    private static DataGridView EpisodeGrid()
    {
        var grid = new DataGridView {
            Dock = DockStyle.Fill, BackgroundColor = Surface, BorderStyle = BorderStyle.None,
            ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
            AllowUserToResizeRows = false, RowHeadersVisible = false, MultiSelect = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            EnableHeadersVisualStyles = false, GridColor = Raised, CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
            ColumnHeadersHeight = 37, ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
            // Windows draws header borders in white; the header row's own colour sets it apart instead.
            ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None
        };
        grid.RowTemplate.Height = 38;
        grid.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle {
            BackColor = Raised, ForeColor = Accent, Font = UiFont(11),
            Alignment = DataGridViewContentAlignment.MiddleLeft, Padding = new Padding(7, 0, 7, 0)
        };
        grid.DefaultCellStyle = new DataGridViewCellStyle {
            BackColor = Surface, ForeColor = Ink, SelectionBackColor = Raised, SelectionForeColor = Ink,
            Font = UiFont(11), Alignment = DataGridViewContentAlignment.MiddleLeft, Padding = new Padding(7, 0, 7, 0)
        };
        grid.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(28, 34, 49);
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Series", HeaderText = "Series", FillWeight = 23, MinimumWidth = 110 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Number", HeaderText = "Episode", FillWeight = 15, MinimumWidth = 83 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Title", HeaderText = "Title", FillWeight = 42, MinimumWidth = 150 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Subtitles", HeaderText = "Subtitles", FillWeight = 27, MinimumWidth = 135 });
        foreach (DataGridViewColumn column in grid.Columns) column.SortMode = DataGridViewColumnSortMode.NotSortable;
        return grid;
    }

    private bool loadingSeries;
    private sealed class SeriesChoice {
        public string Name { get;set; }
        public string Id { get;set; }
        public string Library { get;set; }
        public string Folder { get;set; }
        public bool Duplicate;
        public override string ToString(){return Duplicate ? Name+" · "+Folder+" · "+Id.Substring(0,6) : Name;}
    }
    private void LoadReport(string response,SeriesChoice requested=null)
    {
        var serializer = new JavaScriptSerializer { MaxJsonLength = 64 * 1024 * 1024 };
        var result = serializer.Deserialize<ReportData>(response.Trim());
        if(result!=null && result.Catalog!=null){
            loadingSeries=true;
            try{
                episodeRows.Clear();episodeGrid.Rows.Clear();
                seriesPicker.Items.Clear();seriesPicker.Items.Add("Choose a series");
                foreach(var group in result.Catalog.GroupBy(x=>x.Name,StringComparer.CurrentCultureIgnoreCase).OrderBy(x=>x.Key)){
                    foreach(var show in group){show.Duplicate=group.Count()>1;seriesPicker.Items.Add(show);}
                }
                seriesPicker.SelectedIndex=0;
                UpdateSeasonFilter();reportLoaded=true;SelectTab(3);
            }finally{loadingSeries=false;}
            return;
        }
        if (result == null || result.Rows == null) throw new InvalidOperationException("Unable to read the scan results.");
        episodeRows = result.Rows.OrderBy(row => row.Series, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(row => row.Season ?? int.MaxValue).ThenBy(row => row.Number, StringComparer.OrdinalIgnoreCase).ToList();
        if(requested!=null){
            UpdateSeasonFilter();reportLoaded=true;SelectTab(3);ShowEpisodes();return;
        }
        string selected = seriesPicker.SelectedIndex > 0 ? seriesPicker.SelectedItem.ToString() : null;
        seriesPicker.Items.Clear();
        seriesPicker.Items.Add("Choose a series");
        foreach (string series in episodeRows.Select(row => row.Series).Distinct(StringComparer.CurrentCultureIgnoreCase))
            seriesPicker.Items.Add(series);
        seriesPicker.SelectedIndex = selected != null && seriesPicker.Items.Contains(selected) ? seriesPicker.Items.IndexOf(selected) : 0;
        reportLoaded = true;
        SelectTab(3);
        ShowEpisodes();
    }

    private IEnumerable<EpisodeRow> SelectedSeries()
    {
        if(seriesPicker.SelectedItem is SeriesChoice)return episodeRows;
        return seriesPicker.SelectedIndex <= 0 ? Enumerable.Empty<EpisodeRow>() :
            episodeRows.Where(row => string.Equals(row.Series, seriesPicker.SelectedItem.ToString(), StringComparison.CurrentCultureIgnoreCase));
    }

    private void UpdateSeasonFilter()
    {
        seasonPicker.Items.Clear();
        seasonPicker.Items.Add("All Seasons");
        foreach (int season in SelectedSeries().Where(row => row.Season.HasValue).Select(row => row.Season.Value).Distinct().OrderBy(value => value))
            seasonPicker.Items.Add(new SeasonOption(season));
        seasonPicker.SelectedIndex = 0;
    }

    private void ShowEpisodes()
    {
        var selected = seasonPicker.SelectedItem as SeasonOption;
        var rows = SelectedSeries().Where(row => selected == null || row.Season == selected.Number)
            .Where(row => fileFilter.SelectedIndex == 0 || (fileFilter.SelectedIndex == 1 && row.Sidecars != null && row.Sidecars.Length > 0)
                || (fileFilter.SelectedIndex == 2 && !row.External) || (fileFilter.SelectedIndex == 3 && row.HasUnindexedFile)).ToList();
        episodeGrid.SuspendLayout();
        episodeGrid.Rows.Clear();
        episodeGrid.Columns["Series"].Visible = seriesPicker.SelectedIndex <= 0;
        foreach (EpisodeRow episode in rows)
        {
            int index = episodeGrid.Rows.Add(episode.Series, episode.Number, episode.Title, SubtitleLabel(episode));
            episodeGrid.Rows[index].Tag = episode.Sidecars != null && episode.Sidecars.Length > 0 ? episode.VideoPath : null;
            episodeGrid.Rows[index].Cells["Subtitles"].ToolTipText = SubtitleLabel(episode);
            if (episodeGrid.Rows[index].Tag != null) episodeGrid.Rows[index].Cells["Subtitles"].Style.ForeColor = Accent;
            episodeGrid.Rows[index].Cells["Title"].ToolTipText = episode.Title;
            if (episode.AbsoluteNumber.HasValue)
                episodeGrid.Rows[index].Cells["Number"].ToolTipText = "Absolute episode number: " + episode.AbsoluteNumber.Value;
        }
        episodeGrid.ClearSelection();
        episodeGrid.ResumeLayout();
        episodeCount.Text = rows.Count == 0 ? "No matches" : rows.Count + (rows.Count == 1 ? " episode" : " episodes");
    }

    private static string SubtitleLabel(EpisodeRow row)
    {
        if (row.Sidecars != null && row.Sidecars.Length > 0)
            return string.Join(", ", row.Sidecars) + (row.HasUnindexedFile ? " (unindexed)" : "");
        if (row.External) return "Other external";
        if (!row.HasEmbedded) return "No subtitles";
        var languages = new List<string>();
        foreach (string code in row.Embedded ?? new string[0])
        {
            switch (code.ToLowerInvariant())
            {
                case "ar": case "ara": languages.Add("Arabic"); break;
                case "en": case "eng": languages.Add("English"); break;
                case "ja": case "jpn": languages.Add("Japanese"); break;
            }
        }
        return languages.Count == 0 ? "Embedded only" : string.Join(", ", languages.Distinct()) + " only";
    }

    private sealed class SeasonOption
    {
        public readonly int Number;
        public SeasonOption(int number) { Number = number; }
        public override string ToString() { return Number == 0 ? "Specials" : "Season " + Number; }
    }

    private sealed class ReportData
    {
        public SeriesChoice[] Catalog {get;set;}
        public EpisodeRow[] Rows { get; set; }
    }

    private sealed class EpisodeRow
    {
        public string Series { get; set; }
        public int? Season { get; set; }
        public string Number { get; set; }
        public int? AbsoluteNumber { get; set; }
        public string Title { get; set; }
        public string[] Embedded { get; set; }
        public bool HasEmbedded { get; set; }
        public bool HasUnindexedFile { get; set; }
        public bool External { get; set; }
        public string[] Sidecars { get; set; }
        public string VideoPath { get; set; }
    }

    private int progressCurrent, progressTotal;

    // Called from worker threads with each line a job prints; the UI is updated on its own thread.
    private void JobLine(string line)
    {
        // Any later progress line means the sort got the lock.
        if (line.StartsWith("##P|", StringComparison.Ordinal))
            sortWaiting = line.StartsWith("##P|Waiting for the previous sort", StringComparison.Ordinal);
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke((Action)(() => ApplyJobLine(line))); }
        catch (InvalidOperationException) { }
    }

    // "##P|stage|current|total|percent|name" moves the progress bar; any other line is a result shown at once.
    private void ApplyJobLine(string line)
    {
        if (!running || line.StartsWith("##T|", StringComparison.Ordinal)) return;
        if (line.StartsWith("##P|", StringComparison.Ordinal))
        {
            string[] parts = line.Split(new[] { '|' }, 6);
            if (parts.Length < 6) return;
            int current, total, percent;
            int.TryParse(parts[2], out current);
            int.TryParse(parts[3], out total);
            if (!int.TryParse(parts[4], out percent)) percent = -1;
            string stage = parts[1];
            SetStatus(stage + (total > 0 ? "  " + current + " / " + total : "") + "   " + parts[5], Muted);
            if (total > 0) { progressCurrent = current; progressTotal = total; }
            // Upload steps belong to the file being sorted, so its "3 of 12" stays; other stages have their own count.
            else if (stage != "Uploading" && stage != "Saving on the server") progressCurrent = progressTotal = 0;
            // Uploads and the server's saving have their own rows (##U lines and the server queue check).
            if (stage == "Uploading")
            {
                if (percent >= 0) { uploadBar.Style = ProgressBarStyle.Continuous; uploadBar.Value = percent; }
                if (parts[5].Length > 0) uploadName.Text = "Uploading · " + parts[5];
                return;
            }
            if (stage == "Saving on the server")
            {
                SetStatus("Waiting for the server to save " + (parts[5].Length > 0 ? parts[5] : "the files") + "…", Muted);
                return;
            }
            // The first row shows the job itself: sorting with "12 of 27 · about 1 min left", or any other step.
            sortName.Text = stage == "Sorting" ? "Sorting" : stage;
            if ((stage == "Sorting" || stage == "Checking subtitle timing") && progressTotal > 0)
            {
                if (progressCurrent <= 1 || sortStarted == DateTime.MinValue) sortStarted = DateTime.UtcNow;
                double done = Math.Max(0, progressCurrent - 1);
                double perFile = done > 0 ? (DateTime.UtcNow - sortStarted).TotalSeconds / done : 0;
                sortDetail.Text = progressCurrent + " of " + progressTotal +
                    (perFile > 0 ? " · " + TimeLeft(perFile * (progressTotal - progressCurrent + 1)) : "");
            }
            else sortDetail.Text = parts[5].Length > 0 ? parts[5] : "…";
            SetStatus(stage + (parts[5].Length > 0 ? " · " + parts[5] : ""), Muted);
            // Live list: each file appears in the results area as its turn comes; the final results replace it.
            if (stage == "Sorting" && parts[5].Length > 0 && parts[5] != lastLiveFile)
            {
                lastLiveFile = parts[5];
                output.AppendText(Environment.NewLine + "• " + parts[5]);
                output.ScrollToCaret();
            }
            int value = percent >= 0 ? percent : progressTotal > 0 ? (progressCurrent - 1) * 100 / progressTotal : -1;
            if (value < 0) progress.Style = ProgressBarStyle.Marquee;
            else
            {
                progress.Style = ProgressBarStyle.Continuous;
                progress.Value = Math.Max(0, Math.Min(100, value));
            }
            return;
        }
        // "##U|sent bytes|bytes left|files": the upload row's amounts and time left.
        if (line.StartsWith("##U|", StringComparison.Ordinal))
        {
            string[] parts = line.Split('|');
            long sent, left;
            if (parts.Length < 4 || !long.TryParse(parts[1], out sent) || !long.TryParse(parts[2], out left)) return;
            var now = DateTime.UtcNow;
            if (uploadSampleAt != DateTime.MinValue && sent > uploadSampleSent)
            {
                double seconds = (now - uploadSampleAt).TotalSeconds;
                if (seconds >= 1)
                {
                    double rate = (sent - uploadSampleSent) / seconds;
                    uploadRate = uploadRate > 0 ? uploadRate * 0.7 + rate * 0.3 : rate;
                    uploadSampleAt = now; uploadSampleSent = sent;
                }
            }
            else if (uploadSampleAt == DateTime.MinValue) { uploadSampleAt = now; uploadSampleSent = sent; }
            uploadDetail.Text = left > 0
                ? FormatSize(sent) + " sent · " + FormatSize(left) + " left" + (uploadRate > 0 ? " · " + TimeLeft(left / uploadRate) : "")
                : FormatSize(sent) + " sent";
            uploadBar.Style = ProgressBarStyle.Continuous;
            uploadBar.Value = sent + left > 0 ? (int)(sent * 100 / (sent + left)) : 0;
            return;
        }
        string shown = FormatSortOutput(line, "");
        if (shown.Length == 0) return;
        output.AppendText(Environment.NewLine + shown);
        output.ScrollToCaret();
    }

    private void SetStatus(string text, Color color)
    {
        if (color == Warning) AppLog.Write("Warning: " + text);
        status.Text = text;
        status.ForeColor = color;
    }

    private void SetBusy(bool busy)
    {
        running = busy;
        seriesPicker.Enabled = !busy;
        if (closing || IsDisposed) return;
        sortButton.Text = "Sort Inbox";
        sortButton.Enabled = !busy && (!configured || !string.IsNullOrEmpty(settings.Shows));
        setupButton.Enabled = chooseFilesButton.Enabled = !busy;
        lastLiveFile = null;
        progressCurrent = progressTotal = 0;
        sortStarted = uploadSampleAt = DateTime.MinValue;
        uploadSampleSent = 0;
        uploadRate = 0;
        // Idle rows keep their place (the layout never jumps) and say so.
        progress.Style = busy ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
        progress.Value = 0;
        sortName.Text = "Sorting";
        sortDetail.Text = busy ? "Starting…" : "Idle";
        uploadName.Text = "Uploading to the server";
        uploadDetail.Text = "Idle";
        uploadBar.Style = ProgressBarStyle.Continuous;
        uploadBar.Value = 0;
    }

    private static string TimeLeft(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0) return "";
        if (seconds < 60) return "less than a minute left";
        if (seconds < 3600) return "about " + Math.Ceiling(seconds / 60) + " min left";
        return "about " + (seconds / 3600).ToString("0.#") + " h left";
    }

    private static string FormatSize(long bytes)
    {
        if (bytes >= 1L << 30) return (bytes / (double)(1L << 30)).ToString("0.0") + " GB";
        if (bytes >= 1L << 20) return (bytes / (double)(1L << 20)).ToString("0") + " MB";
        return Math.Max(0, bytes / 1024) + " KB";
    }

    // Tabs: 0 Results, 1 Inbox, 2 Log, 3 Subtitles. Opening Subtitles the first time checks them.
    private async Task OpenTab(int index)
    {
        SelectTab(index);
        if (index == 1) RefreshInbox();
        if (index == 3 && !reportLoaded && !running) await RunJob(true);
    }

    // The subtitle check; during a sort it is queued and runs as soon as the sort ends.
    private async Task CheckSubtitles()
    {
        if (!running) { await RunJob(true,series:seriesPicker.SelectedItem as SeriesChoice); return; }
        reportPending = true;
        episodeCount.Text = "Checks after this sort";
    }

    private void SelectTab(int index)
    {
        selectedTab = index;
        if(changePage != null) changePage(index);
        output.Visible = index == 0;
        inboxPanel.Visible = index == 1;
        logView.Visible = index == 2;
        reportPanel.Visible = index == 3;
        Control shown = index == 0 ? output : index == 1 ? inboxPanel : index == 2 ? (Control)logView : reportPanel;
        shown.BringToFront();
        for (int i = 0; i < tabs.Count; i++) { tabs[i].BackColor = i == index ? Raised : Canvas; tabs[i].ForeColor = i == index ? Accent : Muted; tabs[i].Invalidate(); }
    }

    // The Log tab shows this session only (user, 2026-12-05): it starts empty when the app opens and gets each
    // entry as it is written. Earlier sessions stay in the logs folder (Activity log > Log files > Open Logs Folder).
    private void LoadLogView()
    {
        AppendLog("Session started " + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + ". Earlier logs: Activity log > Log files > Open Logs Folder.");
    }

    private void AppendLog(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        logView.AppendText((logView.TextLength > 0 ? Environment.NewLine : "") + text.TrimEnd());
        logView.SelectionStart = logView.TextLength;
        logView.ScrollToCaret();
    }

    // quiet: a background follow-up (Jellyfin refresh) that leaves the results on screen as they are.
    // includeOld: also sort the files left in the Inbox from before (the user agreed, or pressed Sort Inbox).
    private async Task RunJob(bool report, string notes = "", List<string> readyFiles = null, bool fullTitleScan = false, bool quiet = false,
        bool retryUnfound = false, bool includeOld = false, List<string> onlyFiles = null, List<string> syncVideos = null, SeriesChoice series=null,bool fullReport=false)
    {
        if (running || (!configured && !Configure())) return;
        if (!Directory.Exists(settings.Inbox) || !Directory.Exists(settings.Shows))
        {
            if (!quiet) SetStatus("The Inbox or TV library folder is unavailable. Check the paths and server connection.", Warning);
            return;
        }
        var attempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string retryServer = null;   // set when this sort retries UNFOUND for a movie added with Import options
        bool finishedOk = false;
        if (report && !File.Exists(SessionPath()) && !Connect()) return;
        SetBusy(true);
        if (!report)
        {
            sortProcess = null;
            sortState = ProfileState(settings);
            sortWaiting = stopRequested = false;
            sortButton.Text = "Stop sort";
            sortButton.Enabled = true;
        }
        if (!quiet)
        {
            ShowText(report ? "Checking subtitle tracks…" : syncVideos != null ? "Checking subtitle timing…" : "Sorting files from the Inbox…");
        }
        SetStatus((quiet ? "Updating Jellyfin for " : report || syncVideos != null ? "Checking subtitles on " : "Sorting files to ") + settings.Name + "…", Muted);
        try
        {
            string parameters = report ? " -NoOpen -Structured" : " -IntervalSeconds 2 -RunForSeconds 8 -Report -Refresh -NoPrompt";
            if(report && !fullReport)parameters+=series==null?" -ListSeries":" -SeriesId "+Literal(series.Id)+" -LibraryId "+Literal(series.Library);
            if (report && settings.OtherShows.Count > 0)
                parameters += " -OtherLibraries " + Literal(new JavaScriptSerializer().Serialize(settings.OtherShows));
            string profileState = ProfileState(settings);
            Directory.CreateDirectory(profileState);
            string entry;
            ServiceSync serviceSync = null;
            if (report)
            {
                entry = Literal(BundledScript("SubtitleReport", "subtitle-report"));
            }
            else
            {
                entry = Literal(BundledSorter());
                if(syncVideos==null){
                serviceSync = new ServiceSync(profileState, settings.Shows, settings.Server, settings.ServerShows, SessionPath(),
                    settings.OtherShows.Select(library => new[] { library.Shows, library.ServerShows }));
                string events = serviceSync.CreateEventPath();
                if (events != null) parameters += " -IntegrationEventsFile " + Literal(events);
                }
                // The transfer script also keeps the list of half-made files, so the sorter always gets it.
                parameters += " -TransferScript " + Literal(BundledTransfer());
                if (!string.IsNullOrEmpty(settings.UploadShare))
                    parameters += " -UploadShare " + Literal(settings.UploadShare);
                parameters += " -ShowsLabel " + Literal(settings.ShowsLabel) + " -ProgressLines";
                // Movie subtitles dropped in the Inbox go beside their movie (see Find-MovieVideo).
                if (!string.IsNullOrEmpty(settings.Movies))
                    parameters += " -Movies " + Literal(settings.Movies) + " -MoviesLabel " + Literal(settings.MoviesLabel ?? "Movies");
                // Files this app just copied into the Inbox are complete and are sorted without a settling wait.
                string readyList = Path.Combine(profileState, "ready-files.txt");
                File.WriteAllLines(readyList, readyFiles ?? new List<string>(), new UTF8Encoding(false));
                parameters += " -ReadyList " + Literal(readyList);
                if (fullTitleScan) parameters += " -FullTitleScan";
                // A "sort selected" run (onlyFiles) does not look at UNFOUND, so it leaves the pending retry alone.
                if (syncVideos == null && onlyFiles == null && retryUnfoundServers.Contains(settings.Id ?? "")) retryServer = settings.Id ?? "";
                if (retryUnfound || retryServer != null) parameters += " -RetryUnfound";
                string skipList = Path.Combine(profileState, "skip-files.txt");
                if(syncVideos==null){
                    var files=InboxFiles();
                    var selected=onlyFiles==null?null:new HashSet<string>(onlyFiles,StringComparer.OrdinalIgnoreCase);
                    foreach(var file in files){
                        string key=FileKey(file);
                        if(selected!=null ? selected.Contains(file.FullName) : includeOld || (!IsReplacement(file)&&!oldInboxFiles.Contains(key)))attempted.Add(key);
                    }
                    if(selected!=null){
                        string scope=Path.Combine(profileState,"selected-files.txt");
                        File.WriteAllLines(scope,attempted,new UTF8Encoding(false));
                        parameters+=" -OnlyList "+Literal(scope);
                    }else if(!includeOld){
                        File.WriteAllLines(skipList,OldInboxFilesNow(),new UTF8Encoding(false));
                        parameters+=" -ManualReplace -SkipList "+Literal(skipList);
                    }
                }
                if (syncVideos != null || SyncNewSubtitles)
                    parameters += " -TimingPath " + Literal(BundledScript("SubtitleTiming", "SubtitleTiming", ".dll"));
                if (syncVideos != null)
                {
                    string syncList = Path.Combine(profileState, "sync-videos.txt");
                    File.WriteAllLines(syncList, syncVideos, new UTF8Encoding(false));
                    parameters += " -SyncList " + Literal(syncList) + " -Track " + Literal(timingTrack);
                    if (timingPreview) parameters += " -PreviewOnly";
                    if (timingMode == "Manual offset") parameters += " -DelayMs " + timingDelay.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if (timingMode == "Undo last change") parameters += " -UndoTiming";
                }
                if (settings.OtherShows.Count > 0)
                    parameters += " -OtherLibraries " + Literal(new JavaScriptSerializer().Serialize(settings.OtherShows));
            }
            string command = "$OutputEncoding = [Text.UTF8Encoding]::new($false); [Console]::OutputEncoding = $OutputEncoding; & " +
                entry + " -Inbox " + Literal(settings.Inbox) + " -Shows " + Literal(settings.Shows) +
                " -StateDirectory " + Literal(profileState) + " -Server " + Literal(settings.Server) +
                " -TokenPath " + Literal(SessionPath()) + " -ServerShows " + Literal(settings.ServerShows) + parameters;
            string diagnosticPath = Path.Combine(profileState, "sort-diagnostic.log");
            long diagnosticStart = File.Exists(diagnosticPath) ? new FileInfo(diagnosticPath).Length : 0;
            var jobClock = Stopwatch.StartNew();
            JobResult response = await Task.Run(() => report ? RunPowerShell(command) : RunPowerShell(command, JobLine, process => {
                sortProcess = process;
                // Stop sort pressed before the process existed.
                if (stopRequested) StopSortProcesses(process.Id, sortState, false);
            }));
            double jobSeconds = jobClock.Elapsed.TotalSeconds;
            // A sort cut short by a stalled server ("Sorting stopped: …") left UNFOUND unsorted too.
            finishedOk = response.Code == 0 && !stopRequested && !response.Output.Contains("Sorting stopped:");
            bool stopped = !report && stopRequested;
            if (!report)
            {
                // The application log gets this sort's results and the matching lines of the diagnostic log.
                string details = FormatSortOutput(response.Output, response.Errors);
                try
                {
                    if (File.Exists(diagnosticPath))
                        using (var stream = new FileStream(diagnosticPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        {
                            stream.Position = stream.Length >= diagnosticStart ? diagnosticStart : 0;
                            string added = new StreamReader(stream, Encoding.UTF8).ReadToEnd().Trim();
                            if (added.Length > 0) details += Environment.NewLine + "Details:" + Environment.NewLine + added;
                        }
                }
                catch (IOException) { }
                // The application log keeps problems only (see ProblemLines).
                string problems = ProblemLines(details);
                // Every sort gets its own file; the quiet Jellyfin follow-up only when something went wrong.
                if (!quiet || problems.Length > 0 || response.Code != 0)
                    AppLog.Write((quiet ? "Jellyfin follow-up on " : fullTitleScan ? "Episode title check on " : "Sort on ") + settings.Name +
                        (stopped ? " (stopped by the user)" : response.Code != 0 ? " (failed, exit code " + response.Code + ")" : ""),
                        problems.Length > 0 ? problems : response.Code != 0 ? details : "No problems.");
            }
            else if (response.Code != 0) AppLog.Write("Subtitle report failed on " + settings.Name, FormatSortOutput(response.Output, response.Errors));
            if (stopped)
            {
                // Service updates and the Jellyfin follow-up wait for the next sort (it reads every pending event file).
                if (!quiet) ShowText(string.Join(Environment.NewLine, new[] { FormatSortOutput(response.Output, ""),
                    "Sorting stopped. Files not finished stay in the Inbox." }.Where(line => line.Length > 0)));
                SetStatus("Sorting stopped.", Muted);
                return;
            }
            var syncClock = Stopwatch.StartNew();
            if (serviceSync != null && syncVideos == null)
            {
                SetStatus("Syncing connected services…", Muted);
                using (var client = ServiceConnections.MakeClient())
                {
                    string updates = await serviceSync.Notify(client);
                    AppendLog("Services | "+(String.IsNullOrWhiteSpace(updates)?"No service changes pending or reported.":updates));
                    if (!string.IsNullOrEmpty(updates))
                        notes = string.Join(Environment.NewLine, new[] { notes, updates }.Where(line => line.Length > 0));
                }
            }
            if (!report && syncVideos == null && !quiet) reportLoaded = false;
            if(!report && syncVideos==null && !quiet)AppendLog(StageTimes(response.Output,jobSeconds,syncClock.Elapsed.TotalSeconds));
            if (!report && !quiet) stagingSeconds = 0;
            if (report && response.Code == 0) LoadReport(response.Output,series);
            else if (!quiet) ShowText(string.Join(Environment.NewLine,
                new[] { notes, FormatSortOutput(response.Output, response.Errors) }.Where(line => line.Length > 0)));

            string combined = response.Output + response.Errors;
            if (!report && syncVideos == null) RecordInboxReasons(response.Output);
            if (combined.Contains("sign-in is needed once") || System.Text.RegularExpressions.Regex.IsMatch(response.Errors, @"(?i)(?:HTTP|status code|response)\D{0,15}(401|403)\b|\((401|403)\)"))
                SetStatus("Select Connect Jellyfin to renew your server session.", Warning);
            else if (combined.Contains("The Debian upload service is not publishing uploads"))
                SetStatus("The Debian upload service has stopped. Files stay in the Inbox. See the details above.", Warning);
            else if (response.Code != 0)
                SetStatus("The operation failed. See the details above.", Warning);
            else if (combined.Contains("Review needed.") || combined.Contains("No unique matching"))
                SetStatus("Some files need review. See Transfers for details.", Warning);
            else if (syncVideos != null)
                SetStatus(timingPreview ? "Preview complete. No subtitle files changed." : "Subtitle job complete. See Transfers for each file.", Accent);
            else if (combined.Contains("metadata refresh is pending"))
                SetStatus("The Jellyfin update is still pending. See the details above.", Warning);
            else if (combined.Contains("still waiting for Jellyfin"))
                SetStatus("Done. Jellyfin is still indexing the new shows; the app updates them in a minute.", Accent);
            else if (combined.Contains("already running"))
            {
                SetStatus("Another sorting operation is running. The Inbox is sorted again once it ends.", Warning);
                sortLocked = true;
            }
            else
                SetStatus(report ? "Subtitle report updated." :
                    quiet ? "Jellyfin updated for " + settings.Name + "." : "Inbox scan complete for " + settings.Name + ".", Accent);
            if (!report && syncVideos == null) ScheduleJellyfinFollowUp(combined.Contains("still waiting for Jellyfin"));
        }
        catch (Exception error)
        {
            AppLog.Write("Operation failed on " + settings.Name, error.ToString());
            ShowText(error.Message);
            SetStatus("Unable to complete the operation.", Warning);
        }
        finally
        {
            sortProcess = null;
            // The retry is done only when the sorter ran to the end and was not turned away by another sort.
            if (retryServer != null && finishedOk && !sortLocked) retryUnfoundServers.Remove(retryServer);
            SetBusy(false);
            // A sort that found another one running did not look at the Inbox: its files are not marked as
            // seen, and the Inbox is tried again shortly, so files added meanwhile are not left waiting.
            // At most 3 such retries in a row, so a lock that stays held can never start a loop.
            if (sortLocked)
            {
                sortLocked = false;
                if (!closing && AutoSort && ++lockRetries <= 3) lockRetry.Start();
            }
            else if (!report && syncVideos == null)
            {
                lockRetries = 0;
                // Files a sort leaves behind (an upload that failed, a file still being copied) become old files:
                // automatic sorts leave them alone until the user agrees to sort them.
                NoteSortFinished(attempted);
            }
            // A subtitle check asked for during the sort runs now.
            if (!report && reportPending && !closing)
            {
                reportPending = false;
                BeginInvoke((Action)(async () => await RunJob(true)));
            }
        }
    }

    // The lines of a sort's results that need attention: files placed, files already on the server and
    // subtitles still waiting in UNFOUND (logged when they first went there) are left out. The details
    // after "Details:" are kept as they are; the sorter writes only problems there.
    private static string ProblemLines(string details)
    {
        var kept = new List<string>();
        bool inDetails = false;
        foreach (string raw in details.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            string line = raw.Trim();
            if (line == "Details:") { inDetails = true; kept.Add(raw); continue; }
            if (inDetails) { kept.Add(raw); continue; }
            if (line.Length == 0 || line == "No files need review." || line.StartsWith("##", StringComparison.Ordinal) ||
                line.StartsWith("Imported ", StringComparison.Ordinal) || line.StartsWith("Replaced ", StringComparison.Ordinal) ||
                line.StartsWith("Jellyfin ", StringComparison.Ordinal) ||
                line.StartsWith("Transfer complete", StringComparison.Ordinal) ||
                line.Contains(" - Moved to ALREADY THERE.") || line.Contains(" - In UNFOUND.")) continue;
            kept.Add(raw);
        }
        // "Details:" with nothing after it, or as the only line, is not worth a log entry.
        if (kept.Count > 0 && kept[kept.Count - 1].Trim() == "Details:") kept.RemoveAt(kept.Count - 1);
        return string.Join(Environment.NewLine, kept);
    }

    private static string FormatSortOutput(string output, string errors)
    {
        var lines = new List<string>();
        foreach (string text in output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            // Stage timings ("##T|stage|seconds") go to the application log only (see StageTimes).
            if (text.StartsWith("##T|", StringComparison.Ordinal)) continue;
            if (text.StartsWith("Imported ", StringComparison.Ordinal) && !text.StartsWith("Imported subtitle ", StringComparison.Ordinal))
                lines.Add("Imported episode " + text.Substring(9));
            else if (text.StartsWith("Jellyfin Search for missing metadata queued: ", StringComparison.Ordinal))
                lines.Add("Jellyfin missing metadata search requested — " + text.Substring(45));
            else if (text.StartsWith("Source kept after transfer: ", StringComparison.Ordinal))
                lines.Add("Transfer complete. Original file kept in Inbox — " + text.Substring(28));
            else lines.Add(text);
        }
        if (!string.IsNullOrWhiteSpace(errors)) lines.Add(errors.Trim());
        return string.Join(Environment.NewLine, lines);
    }

    // Runs PowerShell and hands each output line to onLine as it arrives (on a worker thread).
    // Only our worker processes and their descendants belong to this job.
    private static readonly object workerLock = new object();
    private static IntPtr workerJob;
    [DllImport("kernel32.dll", SetLastError=true)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string name);
    [DllImport("kernel32.dll", SetLastError=true)]
    private static extern bool SetInformationJobObject(IntPtr job, int type, IntPtr data, int size);
    [DllImport("kernel32.dll", SetLastError=true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    private static void StopWorkers()
    {
        lock (workerLock) {
            if (workerJob != IntPtr.Zero) CloseHandle(workerJob);
            workerJob = IntPtr.Zero;
        }
    }

    private static void StartWorker(Process process)
    {
        lock (workerLock) {
            if (AppClosing) throw new OperationCanceledException();
            if (workerJob == IntPtr.Zero) {
                // JOBOBJECT_EXTENDED_LIMIT_INFORMATION, BasicLimitInformation.LimitFlags
                int size = IntPtr.Size == 8 ? 144 : 112;
                IntPtr data = Marshal.AllocHGlobal(size);
                try {
                    Marshal.Copy(new byte[size], 0, data, size);
                    Marshal.WriteInt32(data, 16, 0x2000); // KILL_ON_JOB_CLOSE
                    IntPtr job = CreateJobObject(IntPtr.Zero, null);
                    if (job == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
                    if (!SetInformationJobObject(job, 9, data, size)) {
                        var error = new System.ComponentModel.Win32Exception();
                        CloseHandle(job);
                        throw error;
                    }
                    workerJob = job;
                } finally { Marshal.FreeHGlobal(data); }
            }
            // The encoded command waits for assignment before starting any children.
            process.StartInfo.RedirectStandardInput = true;
            process.Start();
            try {
                if (!AssignProcessToJobObject(workerJob, process.Handle))
                    throw new System.ComponentModel.Win32Exception();
                using (var input = process.StandardInput) input.WriteLine("run");
            } catch {
                try { process.Kill(); } catch {}
                throw;
            }
        }
    }

    // Stop sort: ends this window's sort with everything it started. A sort still waiting for the lock
    // also ends the sort holding it for the same server (one left running by an earlier window or version).
    // What a stopped sort left half made is cleared by the next one (Clear-PartialFiles).
    private void StopSort()
    {
        if (stopRequested) return;
        stopRequested = true;   // set before sortProcess is read: see the started callback in RunJob
        sortButton.Text = "Stopping…";
        sortButton.Enabled = false;
        SetStatus("Stopping the sort…", Muted);
        Process sorter = sortProcess;
        if (sorter == null) return;   // not started yet: RunJob stops it as soon as it starts
        int id;
        try { id = sorter.Id; } catch (InvalidOperationException) { return; }
        string stateDirectory = sortState;
        bool waiting = sortWaiting;
        Task.Run(() => StopSortProcesses(id, stateDirectory, waiting));
    }

    private static void StopSortProcesses(int sorterId, string stateDirectory, bool waiting)
    {
        try
        {
            var all = ProcessTable();
            var ours = ProcessTree(all, sorterId);
            var targets = new List<int>(ours);
            if (waiting && !string.IsNullOrEmpty(stateDirectory))
            {
                string marker = " -StateDirectory " + Literal(stateDirectory) + " ";
                foreach (var entry in all.Values)
                {
                    if (ours.Contains(entry.Id) || !IsSorterFor(entry, marker)) continue;
                    foreach (int id in ProcessTree(all, entry.Id)) if (!targets.Contains(id)) targets.Add(id);
                    AppLog.Write("Stopped the previous sort (process " + entry.Id + ", started " + entry.Started.ToString("yyyy-MM-dd HH:mm") + ")");
                }
            }
            // Parents first, so none of them starts a new child meanwhile.
            foreach (int id in targets)
            {
                try { using (var process = Process.GetProcessById(id)) process.Kill(); }
                catch (ArgumentException) { }            // already ended
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }   // ending already, or not ours to end
            }
        }
        catch (Exception error) { AppLog.Write("Stopping the sort failed", error.ToString()); }
    }

    private sealed class ProcessEntry { public int Id, Parent; public DateTime Started; public string Name, CommandLine; }

    private static Dictionary<int, ProcessEntry> ProcessTable()
    {
        var table = new Dictionary<int, ProcessEntry>();
        using (var search = new System.Management.ManagementObjectSearcher(
            "SELECT ProcessId, ParentProcessId, CreationDate, Name, CommandLine FROM Win32_Process"))
        using (var results = search.Get())
            foreach (System.Management.ManagementObject item in results)
                using (item)
                {
                    var entry = new ProcessEntry {
                        Id = Convert.ToInt32(item["ProcessId"]), Parent = Convert.ToInt32(item["ParentProcessId"]),
                        Name = item["Name"] as string ?? "", CommandLine = item["CommandLine"] as string ?? ""
                    };
                    string created = item["CreationDate"] as string;
                    entry.Started = created == null ? DateTime.MinValue : System.Management.ManagementDateTimeConverter.ToDateTime(created);
                    table[entry.Id] = entry;
                }
        return table;
    }

    // The process and its descendants, parents before children. A child must have started after its parent
    // (a reused parent id is not followed).
    private static List<int> ProcessTree(Dictionary<int, ProcessEntry> all, int rootId)
    {
        var tree = new List<int>();
        if (!all.ContainsKey(rootId)) return tree;
        tree.Add(rootId);
        for (int i = 0; i < tree.Count; i++)
        {
            ProcessEntry parent = all[tree[i]];
            foreach (var child in all.Values)
                if (child.Parent == parent.Id && child.Id != parent.Id && child.Started >= parent.Started && !tree.Contains(child.Id))
                    tree.Add(child.Id);
        }
        return tree;
    }

    // A sorter for the same server: PowerShell running the bundled sorter with this state folder.
    private static bool IsSorterFor(ProcessEntry entry, string marker)
    {
        if (!entry.Name.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase) &&
            !entry.Name.Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase)) return false;
        string text = entry.CommandLine;
        var encoded = System.Text.RegularExpressions.Regex.Match(text, @"(?i)\s-(?:EncodedCommand|enc|e)\s+([A-Za-z0-9+/=]+)");
        if (encoded.Success)
        {
            try { text = Encoding.Unicode.GetString(Convert.FromBase64String(encoded.Groups[1].Value)); }
            catch (FormatException) { return false; }
        }
        return text.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0 &&
            text.IndexOf(" -Inbox ", StringComparison.OrdinalIgnoreCase) >= 0 &&
            System.Text.RegularExpressions.Regex.IsMatch(text, @"(?i)[\\/]sorter-[0-9A-F]+\.ps1'");
    }

    private static string WorkerCommand(string command)
    {
        return Convert.ToBase64String(Encoding.Unicode.GetBytes(
            "if ([Console]::ReadLine() -ne 'run') { exit 1 }\n" + command));
    }

    // started: told the process once it runs (the sort keeps it for Stop sort).
    private static JobResult RunPowerShell(string command, Action<string> onLine, Action<Process> started = null)
    {
        if (onLine == null) return RunPowerShell(command);
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string system = Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess ? "Sysnative" : "System32";
        var start = new ProcessStartInfo {
            FileName = Path.Combine(windows, system, @"WindowsPowerShell\v1.0\powershell.exe"),
            Arguments = "-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -EncodedCommand " +
                WorkerCommand(command),
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        var output = new StringBuilder();
        using (var process = new Process { StartInfo = start })
        {
            process.OutputDataReceived += (sender, args) => {
                if (args.Data == null) return;
                // Progress markers only drive the progress bar; they are not part of the result text.
                if (!args.Data.StartsWith("##P|", StringComparison.Ordinal) && !args.Data.StartsWith("##U|", StringComparison.Ordinal))
                    lock (output) output.AppendLine(args.Data);
                try { onLine(args.Data); } catch (Exception) { }
            };
            StartWorker(process);
            {
                Task<string> stderr = process.StandardError.ReadToEndAsync();
                process.BeginOutputReadLine();
                if (started != null) started(process);
                process.WaitForExit();
                process.WaitForExit(); // returns once every output line has been delivered
                lock (output)
                    return new JobResult(process.ExitCode, output.ToString(), ReadPowerShellErrors(stderr.GetAwaiter().GetResult()));
            }
        }
    }

    private static JobResult RunPowerShell(string command)
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string system = Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess ? "Sysnative" : "System32";
        var start = new ProcessStartInfo {
            FileName = Path.Combine(windows, system, @"WindowsPowerShell\v1.0\powershell.exe"),
            Arguments = "-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -EncodedCommand " +
                WorkerCommand(command),
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        using (var process = new Process { StartInfo = start })
        {
            StartWorker(process);
            {
                Task<string> stdout = process.StandardOutput.ReadToEndAsync();
                Task<string> stderr = process.StandardError.ReadToEndAsync();
                process.WaitForExit();
                return new JobResult(process.ExitCode, stdout.GetAwaiter().GetResult(), ReadPowerShellErrors(stderr.GetAwaiter().GetResult()));
            }
        }
    }

    private static string ReadPowerShellErrors(string errors)
    {
        const string marker = "#< CLIXML";
        if (!errors.StartsWith(marker, StringComparison.Ordinal)) return errors;
        try
        {
            var document = new System.Xml.XmlDocument { XmlResolver = null };
            document.LoadXml(errors.Substring(marker.Length).Trim());
            var messages = document.SelectNodes("//*[local-name()='S' and @S='Error']");
            return string.Join(Environment.NewLine, messages.Cast<System.Xml.XmlNode>()
                .Select(node => System.Xml.XmlConvert.DecodeName(node.InnerText).TrimEnd()));
        }
        catch (System.Xml.XmlException) { return errors; }
    }

    // PowerShell ends a single-quoted string at ' and also at the curly quotes ‘ ’ ‚ ‛: each is doubled.
    private static string Literal(string path)
    {
        var text = new StringBuilder("'");
        foreach (char c in path)
        {
            if (c == '\'' || c == '‘' || c == '’' || c == '‚' || c == '‛') text.Append(c);
            text.Append(c);
        }
        return text.Append('\'').ToString();
    }
    private static string Quote(string path) { return "\"" + path + "\""; }

    private sealed class JobResult
    {
        public readonly int Code;
        public readonly string Output;
        public readonly string Errors;
        public JobResult(int code, string output, string errors) { Code = code; Output = output; Errors = errors; }
    }

    private sealed class ServerProfiles
    {
        public string ActiveId { get; set; }
        public List<SetupSettings> Servers { get; set; }

        public void Validate()
        {
            if (Servers == null || Servers.Count == 0 || Servers.Any(server => server == null) ||
                Servers.Select(server => server.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Servers.Count)
                throw new InvalidOperationException("Unable to read the server list.");
            foreach (var server in Servers)
            {
                Guid id;
                if (server.Id != SetupSettings.LegacyId && !Guid.TryParseExact(server.Id, "N", out id))
                    throw new InvalidOperationException("Unable to read the server settings.");
                if (server.Id == SetupSettings.LegacyId)
                {
                    // Translate names generated by earlier releases without changing custom server names.
                    if (server.Name == "Jellyfin \u0627\u0644\u0645\u062d\u0644\u064a") server.Name = "Local Jellyfin";
                    else if (server.Name == "\u0633\u064a\u0631\u0641\u0631 Jellyfin \u0627\u0644\u062d\u0627\u0644\u064a") server.Name = "Current Jellyfin Server";
                }
                server.Validate();
            }
        }
    }

    private sealed class SetupSettings
    {
        public const string LocalServer = "http://127.0.0.1:8096";
        public const string LegacyId = "local-default";
        public string Id { get; set; }
        public string Name { get; set; }
        public bool Configured { get; set; }
        public string Inbox { get; set; }
        public string Shows { get; set; }
        public string Movies { get; set; }
        public string UploadShare { get; set; }
        public string Server { get; set; }
        public string ServerShows { get; set; }
        // Upload labels must match the library names given to the Debian upload service.
        public string ShowsLabel { get; set; }
        public string MoviesLabel { get; set; }
        // More TV libraries searched for existing shows; new shows still go to Shows.
        public List<LibraryShare> OtherShows { get; set; }

        public IEnumerable<string> AllShowFolders()
        {
            if (Shows.Length > 0) yield return Shows;
            foreach (var library in OtherShows ?? new List<LibraryShare>()) yield return library.Shows;
        }

        public static bool IsWithin(string path, string folder)
        {
            return path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        public void Validate()
        {
            Server = NormalizeAddress(Server);
            Name = (Name ?? "").Trim();
            if (Name.Length == 0) Name = new Uri(Server).Host;
            if (Name.Length > 48) throw new InvalidOperationException("Enter a server name of up to 48 characters.");
            Inbox = ValidateFolder(Inbox, false);
            Shows = string.IsNullOrWhiteSpace(Shows) ? "" : ValidateFolder(Shows, true);
            Movies = string.IsNullOrWhiteSpace(Movies) ? "" : ValidateFolder(Movies, true);
            UploadShare = string.IsNullOrWhiteSpace(UploadShare) ? "" : ValidateFolder(UploadShare, true);
            if (Shows.Length == 0 && Movies.Length == 0)
                throw new InvalidOperationException("Enter the Anime folder, Movies folder, or both.");
            if (PathsOverlap(Inbox, Shows) || PathsOverlap(Inbox, Movies) || PathsOverlap(Shows, Movies))
                throw new InvalidOperationException("Choose separate folders for Anime, Movies, and the Inbox.");
            if (PathsOverlap(UploadShare, Shows) || PathsOverlap(UploadShare, Movies) || PathsOverlap(UploadShare, Inbox))
                throw new InvalidOperationException("The upload share must be separate from the libraries and local Inbox.");
            ServerShows = (ServerShows ?? "").Trim();
            ShowsLabel = ValidLabel(ShowsLabel, "Anime");
            MoviesLabel = ValidLabel(MoviesLabel, "Movies");
            var others = new List<LibraryShare>();
            foreach (var library in OtherShows ?? new List<LibraryShare>())
            {
                if (library == null || string.IsNullOrWhiteSpace(library.Shows)) continue;
                var checkedLibrary = new LibraryShare {
                    Label = ValidLabel(library.Label, null), Shows = ValidateFolder(library.Shows, true),
                    ServerShows = (library.ServerShows ?? "").Trim()
                };
                if (Shows.Length == 0) throw new InvalidOperationException("Enter the main Anime or TV folder before other TV libraries.");
                if (new[] { Inbox, Shows, Movies, UploadShare }.Concat(others.Select(other => other.Shows)).Any(path => PathsOverlap(path, checkedLibrary.Shows)) ||
                    checkedLibrary.Label == ShowsLabel || others.Any(other => other.Label == checkedLibrary.Label))
                    throw new InvalidOperationException("Each TV library needs its own folder and name: " + checkedLibrary.Shows);
                others.Add(checkedLibrary);
            }
            OtherShows = others;
        }

        private static string ValidLabel(string label, string fallback)
        {
            label = (label ?? "").Trim();
            if (label.Length == 0 && fallback != null) return fallback;
            if (label.Length == 0 || label.Length > 64 || !label.All(c => c < 128 && char.IsLetterOrDigit(c)))
                throw new InvalidOperationException("A library name in the settings is not valid. Import the Linux settings again.");
            return label;
        }

        public static string NormalizeAddress(string server)
        {
            string address = (server ?? "").Trim();
            Uri uri;
            if (!Uri.TryCreate(address, UriKind.Absolute, out uri) || (uri.Scheme != "http" && uri.Scheme != "https") ||
                uri.Host.Length == 0 || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
                throw new InvalidOperationException("Enter the full Jellyfin URL, including http:// or https://.");
            return uri.AbsoluteUri.TrimEnd('/');
        }

        private static string ValidateFolder(string value, bool allowShareRoot)
        {
            string path = (value ?? "").Trim().Replace('/', Path.DirectorySeparatorChar);
            bool network = path.StartsWith(@"\\", StringComparison.Ordinal);
            if (!Path.IsPathRooted(path) || path.StartsWith(@"\\?\") || path.StartsWith(@"\\.\") ||
                (network && path.TrimStart('\\').Split('\\').Take(2).Count(part => part.Length > 0) != 2) ||
                (!network && (path.Length < 3 || path[1] != ':' || path[2] != '\\')))
                throw new InvalidOperationException("Enter the full folder path or select Browse.");
            path = Path.GetFullPath(path);
            if (!(network && allowShareRoot) &&
                path.TrimEnd('\\').Equals(Path.GetPathRoot(path).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Choose a folder inside the drive or share.");
            path = path.TrimEnd('\\');
            return path;
        }

        public override string ToString() { return Configured ? Name : Name + " (Setup required)"; }
    }

    private sealed class LibraryShare
    {
        public string Label { get; set; }
        public string Shows { get; set; }
        public string ServerShows { get; set; }
    }

    private sealed class SetupDialog : Form
    {
        public SetupSettings Settings { get; private set; }
        public string Session { get; private set; }

        public SetupDialog(SetupSettings current, string sessionPath, Action<SetupSettings> save)
        {
            Text = current.Configured ? "Edit Destination" : "Set Up a Destination";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(610, 396);
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            BackColor = Canvas;
            ForeColor = Ink;
            Font = UiFont(11);
            var fields = new TableLayoutPanel {
                Dock = DockStyle.Fill, Padding = new Padding(22, 12, 22, 12), ColumnCount = 2, RowCount = 16
            };
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 116));
            foreach (int height in new[] { 42, 25, 34, 25, 34, 25, 34, 25, 34, 25, 34, 27, 0, 0, 45, 42 })
                fields.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            AddWide(fields, LabelFor("Import Linux Settings or enter the server and folders below.", 11, Muted), 0);
            var serverField = AddField(fields, 1, "Jellyfin server URL", current.Server, false);
            var serverShowsField = AddField(fields, 3, "Anime or TV path inside Jellyfin", current.ServerShows, false);
            fields.SetColumnSpan(serverShowsField, 1);
            var find = ActionButton("Find Library", false, 104);
            find.Font = UiFont(10);
            find.Height = 30;
            fields.Controls.Add(find, 1, 4);
            var showsField = AddField(fields, 5, "Anime or TV folder in Windows", current.Shows, true);
            var moviesField = AddField(fields, 7, "Movies folder in Windows", current.Movies, true);
            var nameField = AddField(fields, 9, "Display name (optional)", current.Name, false);
            var advanced = new CheckBox { Text = "Change the default Inbox folder", ForeColor = Ink, AutoSize = true };
            AddWide(fields, advanced, 11);
            var inboxField = AddField(fields, 12, "Inbox folder", current.Inbox, true);
            var inboxControls = fields.Controls.Cast<Control>().Where(control => fields.GetRow(control) == 12 || fields.GetRow(control) == 13).ToArray();
            foreach (var control in inboxControls) control.Visible = false;
            var note = LabelFor("", 10, Warning);
            AddWide(fields, note, 14);
            var actions = ButtonRow();
            var submit = ActionButton("Save Settings", true, 140);
            submit.Height = 36;
            var import = ActionButton("Import Linux Settings", false, 184);
            import.Height = 36;
            var cancel = ActionButton("Cancel", false, 100);
            cancel.Height = 36;
            cancel.DialogResult = DialogResult.Cancel;
            actions.Controls.Add(submit);
            actions.Controls.Add(import);
            actions.Controls.Add(cancel);
            AddWide(fields, actions, 15);
            Controls.Add(fields);
            ClientSize = new Size(610, fields.RowStyles.Cast<RowStyle>().Sum(row => (int)row.Height) + fields.Padding.Vertical);
            advanced.CheckedChanged += (sender, args) => {
                SuspendLayout();
                fields.RowStyles[12].Height = advanced.Checked ? 25 : 0;
                fields.RowStyles[13].Height = advanced.Checked ? 34 : 0;
                foreach (var control in inboxControls) control.Visible = advanced.Checked;
                ClientSize = new Size(ClientSize.Width, ClientSize.Height + (advanced.Checked ? 59 : -59));
                ResumeLayout(true);
            };
            AcceptButton = submit;
            CancelButton = cancel;
            string sessionServer = null;
            string session = null;
            string libraryServer = current.Configured ? current.Server : null;
            string libraryPath = current.ServerShows;
            string uploadShare = current.UploadShare;
            string showsLabel = current.ShowsLabel, moviesLabel = current.MoviesLabel;
            var otherShows = current.OtherShows ?? new List<LibraryShare>();
            // The main TV library as last saved or imported, so it can become an extra one when the user swaps them.
            string mainShows = current.Shows ?? "", mainServerShows = current.ServerShows ?? "";
            import.Click += (sender, args) => {
                using (var picker = new OpenFileDialog { Title = "Open the settings file from Linux", Filter = "Jellyfin Linux settings|*.txt" })
                {
                    if (picker.ShowDialog(this) != DialogResult.OK) return;
                    try
                    {
                        var imported = ReadLinuxSettings(picker.FileName);
                        libraryServer = serverField.Text = imported.Server;
                        libraryPath = serverShowsField.Text = mainServerShows = imported.ServerShows;
                        showsField.Text = mainShows = imported.Shows;
                        moviesField.Text = imported.Movies;
                        uploadShare = imported.UploadShare;
                        showsLabel = imported.ShowsLabel;
                        moviesLabel = imported.MoviesLabel;
                        otherShows = imported.OtherShows;
                        note.Text = otherShows.Count == 0 ? "Protected uploads enabled. Check the folders, then select Save Settings." :
                            "Also searches: " + string.Join(", ", otherShows.Select(library => library.Label)) + ". Select Save Settings.";
                    }
                    catch (Exception error) { note.Text = error.Message; AppLog.Write("Destination settings: " + error.Message); }
                }
            };
            find.Click += async (sender, args) => {
                find.Enabled = submit.Enabled = import.Enabled = false;
                try
                {
                    string server = SetupSettings.NormalizeAddress(serverField.Text);
                    if (sessionServer != server)
                    {
                        session = server == current.Server && File.Exists(sessionPath) ? File.ReadAllText(sessionPath) : null;
                        sessionServer = server;
                    }
                    if (session == null)
                    {
                        using (var login = new JellyfinLogin(server, null))
                        {
                            if (login.ShowDialog(this) != DialogResult.OK) return;
                            session = login.EncryptedSession;
                        }
                    }
                    note.Text = "Loading libraries…";
                    var folders = await GetLibraryFolders(server, session);
                    if (IsDisposed) return;
                    if (SetupSettings.NormalizeAddress(serverField.Text) != server)
                    {
                        note.Text = "The server URL changed. Select Find Library again.";
                        return;
                    }
                    var selected = PickLibrary(this, folders, serverShowsField.Text);
                    if (selected != null)
                    {
                        libraryServer = server;
                        serverShowsField.Text = libraryPath = selected.Path;
                        if (string.IsNullOrWhiteSpace(showsField.Text) && new Uri(server).IsLoopback &&
                            selected.Path.Length > 2 && selected.Path[1] == ':' && Directory.Exists(selected.Path))
                            showsField.Text = selected.Path;
                        note.Text = "Selected “" + selected.Name + "”. Check the Windows folder below, then save.";
                    }
                    else note.Text = "";
                }
                catch (Exception error)
                {
                    sessionServer = null;
                    session = null;
                    if (!IsDisposed) note.Text = error.Message;
                }
                finally { if (!IsDisposed) find.Enabled = submit.Enabled = import.Enabled = true; }
            };
            submit.Click += (sender, args) => {
                try
                {
                    // Choosing one of the extra TV libraries as the main one swaps the two.
                    string label = showsLabel, chosenServerShows = serverShowsField.Text;
                    var others = otherShows;
                    var swap = otherShows.FirstOrDefault(library => string.Equals(library.Shows.TrimEnd('\\'),
                        showsField.Text.Trim().Replace('/', '\\').TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
                    if (swap != null)
                    {
                        others = otherShows.Where(library => library != swap).ToList();
                        if (!string.IsNullOrWhiteSpace(mainShows))
                            others.Add(new LibraryShare { Label = showsLabel, Shows = mainShows, ServerShows = mainServerShows });
                        label = swap.Label;
                        if (string.IsNullOrWhiteSpace(chosenServerShows) || chosenServerShows.Trim() == mainServerShows.Trim())
                            chosenServerShows = swap.ServerShows;
                    }
                    var settings = new SetupSettings {
                        Id = current.Id, Name = nameField.Text, Inbox = inboxField.Text, Shows = showsField.Text,
                        Server = serverField.Text, ServerShows = chosenServerShows, Movies = moviesField.Text, UploadShare = uploadShare,
                        ShowsLabel = label, MoviesLabel = moviesLabel, OtherShows = others
                    };
                    settings.Validate();
                    if (libraryServer != null && settings.Server != libraryServer && settings.ServerShows.Length > 0 && settings.ServerShows == libraryPath)
                        throw new InvalidOperationException("The server URL changed. Select Find Library for the new server or enter its library folder.");
                    if (settings.ServerShows.Length == 0 && settings.Shows.StartsWith(@"\\") && !new Uri(settings.Server).IsLoopback)
                        throw new InvalidOperationException("Select Find Library or enter the folder path shown in Jellyfin for this network share.");
                    save(settings);
                    Settings = settings;
                    Session = settings.Server == sessionServer ? session : null;
                    DialogResult = DialogResult.OK;
                }
                catch (Exception error) { note.Text = error.Message; AppLog.Write("Destination settings: " + error.Message); }
            };
        }

        internal static SetupSettings ReadLinuxSettings(string path)
        {
            if (new FileInfo(path).Length > 8192) throw new InvalidOperationException("Choose the small settings file generated by Linux setup.");
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            var libraries = new List<string[]>();
            foreach (string line in File.ReadAllLines(path))
            {
                int separator = line.IndexOf('=');
                if (separator <= 0) continue;
                string key = line.Substring(0, separator), value = line.Substring(separator + 1).Trim();
                // Version 3: Library=label|kind|Windows share|folder in Jellyfin (one line per library).
                if (key == "Library") libraries.Add(value.Split(new[] { '|' }, 4));
                else values[key] = value;
            }
            string version, server, shows = null, serverShows = null, movies = null, upload;
            string showsLabel = "Anime", moviesLabel = "Movies";
            var others = new List<LibraryShare>();
            if (!values.TryGetValue("JellyfinLibrarySettings", out version) || (version != "2" && version != "3") || !values.TryGetValue("Server", out server) ||
                !values.TryGetValue("UploadShare", out upload) || !ShareName(ref upload))
                throw new InvalidOperationException("Run the updated Debian setup and select its new settings file.");
            if (version == "2")
            {
                values.TryGetValue("AnimeShare", out shows);
                values.TryGetValue("AnimePath", out serverShows);
                values.TryGetValue("MoviesShare", out movies);
                if (!string.IsNullOrWhiteSpace(shows) && !ShareName(ref shows)) shows = null;
                if (!string.IsNullOrWhiteSpace(movies) && !ShareName(ref movies)) movies = null;
            }
            else
            {
                if (libraries.Any(entry => entry.Length != 4 || (entry[1] != "tv" && entry[1] != "movies") || !ShareName(ref entry[2])))
                    throw new InvalidOperationException("The settings file has a library line that could not be read. Run the Debian setup again.");
                // New shows go to the library named Anime, or else the first TV library.
                var tv = libraries.Where(entry => entry[1] == "tv").OrderBy(entry => entry[0] == "Anime" ? 0 : 1).ToList();
                if (tv.Count > 0)
                {
                    showsLabel = tv[0][0]; shows = tv[0][2]; serverShows = tv[0][3];
                    others.AddRange(tv.Skip(1).Select(entry => new LibraryShare { Label = entry[0], Shows = entry[2], ServerShows = entry[3] }));
                }
                var film = libraries.FirstOrDefault(entry => entry[1] == "movies");
                if (film != null) { moviesLabel = film[0]; movies = film[2]; }
            }
            if (string.IsNullOrWhiteSpace(shows) && string.IsNullOrWhiteSpace(movies))
                throw new InvalidOperationException("This file does not contain any Shows or Movies shares.");
            return new SetupSettings {
                Server = SetupSettings.NormalizeAddress(server), Shows = shows ?? "", ServerShows = serverShows ?? "", Movies = movies ?? "",
                UploadShare = upload, ShowsLabel = showsLabel, MoviesLabel = moviesLabel, OtherShows = others
            };
        }

        // Accepts \\server\share; a share copied with one leading backslash is repaired.
        private static bool ShareName(ref string share)
        {
            share = (share ?? "").Trim();
            if (share.StartsWith(@"\", StringComparison.Ordinal) && !share.StartsWith(@"\\", StringComparison.Ordinal)) share = @"\" + share;
            return share.StartsWith(@"\\", StringComparison.Ordinal) && share.Length > 2;
        }

        private static void AddWide(TableLayoutPanel fields, Control control, int row)
        {
            fields.Controls.Add(control, 0, row);
            fields.SetColumnSpan(control, 2);
        }

        private static TextBox AddField(TableLayoutPanel fields, int row, string caption, string value, bool browse)
        {
            AddWide(fields, LabelFor(caption, 10, Ink), row);
            var entry = new TextBox {
                Text = value, Dock = DockStyle.Fill, BackColor = Surface, ForeColor = Ink, BorderStyle = BorderStyle.FixedSingle
            };
            if (browse)
            {
                fields.Controls.Add(entry, 0, row + 1);
                var choose = ActionButton("Browse", false, 87);
                choose.Height = 30;
                choose.Font = UiFont(10);
                fields.Controls.Add(choose, 1, row + 1);
                choose.Click += (sender, args) => {
                    using (var picker = new FolderBrowserDialog { Description = caption, SelectedPath = entry.Text })
                        if (picker.ShowDialog(fields.FindForm()) == DialogResult.OK) entry.Text = picker.SelectedPath;
                };
            }
            else AddWide(fields, entry, row + 1);
            return entry;
        }
    }

    private sealed class JellyfinLogin : Form
    {
        private readonly string server;
        private readonly string sessionPath;
        public string EncryptedSession { get; private set; }
        private readonly TextBox username = new TextBox();
        private readonly TextBox password = new TextBox { UseSystemPasswordChar = true };
        private readonly Button submit = ActionButton("Connect", true, 140);
        private readonly Label note = LabelFor("", 10, Muted);

        public JellyfinLogin(string serverAddress, string tokenPath)
        {
            server = serverAddress;
            sessionPath = tokenPath;
            Text = "Connect Jellyfin";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(410, 230);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            BackColor = Canvas;
            ForeColor = Ink;
            Font = UiFont(11);
            var fields = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(22, 12, 22, 16), ColumnCount = 1, RowCount = 6 };
            foreach (int height in new[] { 25, 32, 25, 32, 46, 32 }) fields.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            fields.Controls.Add(LabelFor("Jellyfin username", 10, Ink), 0, 0);
            fields.Controls.Add(StyleInput(username), 0, 1);
            fields.Controls.Add(LabelFor("Password", 10, Ink), 0, 2);
            fields.Controls.Add(StyleInput(password), 0, 3);
            var actions = ButtonRow();
            actions.Controls.Add(submit);
            fields.Controls.Add(actions, 0, 4);
            fields.Controls.Add(note, 0, 5);
            Controls.Add(fields);
            AcceptButton = submit;
            submit.Click += async (sender, args) => await SignIn();
        }

        private static TextBox StyleInput(TextBox field)
        {
            field.Dock = DockStyle.Fill;
            field.BackColor = Surface;
            field.ForeColor = Ink;
            field.BorderStyle = BorderStyle.FixedSingle;
            return field;
        }

        private async Task SignIn()
        {
            if (string.IsNullOrWhiteSpace(username.Text)) { note.Text = "Enter a username."; return; }
            submit.Enabled = false;
            note.Text = "Connecting…";
            try
            {
                using (var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
                using (var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) })
                {
                    client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",
                        "MediaBrowser Client=\"Episode Inbox\", Device=\"Windows\", DeviceId=\"episode-inbox-windows\", Version=\"1.1\"");
                    var serializer = new JavaScriptSerializer();
                    string json = serializer.Serialize(new { Username = username.Text.Trim(), Pw = password.Text });
                    password.Clear();
                    using (var body = new StringContent(json, Encoding.UTF8, "application/json"))
                    using (HttpResponseMessage response = await client.PostAsync(server + "/Users/AuthenticateByName", body))
                    {
                        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("Unable to sign in to Jellyfin.");
                        var session = serializer.DeserializeObject(await response.Content.ReadAsStringAsync()) as Dictionary<string, object>;
                        var user = session["User"] as Dictionary<string, object>;
                        var policy = user["Policy"] as Dictionary<string, object>;
                        if (!Convert.ToBoolean(policy["IsAdministrator"])) throw new InvalidOperationException("Use a Jellyfin administrator account.");
                        byte[] token = Encoding.UTF8.GetBytes((string)session["AccessToken"]);
                        try
                        {
                            EncryptedSession = Convert.ToBase64String(ProtectedData.Protect(token, null, DataProtectionScope.CurrentUser));
                            if (sessionPath != null) SaveSession(sessionPath, EncryptedSession);
                        }
                        finally { Array.Clear(token, 0, token.Length); }
                    }
                }
                DialogResult = DialogResult.OK;
                Close();
            }
            catch (Exception error)
            {
                note.Text = error is InvalidOperationException ? error.Message : "Unable to save the connection. Check that Jellyfin is running.";
                note.ForeColor = Warning;
            }
            finally { if (!submit.IsDisposed) submit.Enabled = true; }
        }
    }
}

// A thin progress line in the app's colours (the Windows bar is always green). Marquee: a short segment
// slides across while the length of the work is unknown.
internal sealed class ThinProgress : Control
{
    private readonly Color track, fill;
    private readonly Timer marquee = new Timer { Interval = 30 };
    private ProgressBarStyle style = ProgressBarStyle.Marquee;
    private int value, offset;

    public ThinProgress(Color track, Color fill)
    {
        this.track = track;
        this.fill = fill;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        marquee.Tick += (sender, args) => { offset = (offset + 6) % Math.Max(1, Width + Width / 4); Invalidate(); };
        VisibleChanged += (sender, args) => UpdateTimer();
        Disposed += (sender, args) => marquee.Dispose();
    }

    public ProgressBarStyle Style
    {
        get { return style; }
        set { style = value; UpdateTimer(); Invalidate(); }
    }

    public int Value
    {
        get { return value; }
        set { this.value = Math.Max(0, Math.Min(100, value)); Invalidate(); }
    }

    private void UpdateTimer() { marquee.Enabled = Visible && style == ProgressBarStyle.Marquee; }

    protected override void OnPaint(PaintEventArgs e)
    {
        using (var back = new SolidBrush(track)) e.Graphics.FillRectangle(back, ClientRectangle);
        using (var bar = new SolidBrush(fill))
        {
            if (style == ProgressBarStyle.Marquee)
            {
                int segment = Math.Max(40, Width / 4);
                e.Graphics.FillRectangle(bar, offset - segment, 0, segment, Height);
            }
            else e.Graphics.FillRectangle(bar, 0, 0, Width * value / 100, Height);
        }
    }
}

// A drop-down list in the app's dark colours: Windows draws a flat ComboBox with a white border and arrow
// box, and its selected text in the system blue. Items are drawn here; the border and arrow are painted over.
internal sealed class DarkComboBox : ComboBox
{
    private readonly Color back, ink, muted, hover;

    public DarkComboBox(Color back, Color ink, Color muted, Color hover)
    {
        this.back = back; this.ink = ink; this.muted = muted; this.hover = hover;
        DropDownStyle = ComboBoxStyle.DropDownList;
        FlatStyle = FlatStyle.Flat;
        DrawMode = DrawMode.OwnerDrawFixed;
        BackColor = back;
        ForeColor = ink;
        ItemHeight = Math.Max(ItemHeight, 24);
    }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0) return;
        bool edit = (e.State & DrawItemState.ComboBoxEdit) != 0;
        bool hot = !edit && (e.State & DrawItemState.Selected) != 0;
        using (var fill = new SolidBrush(hot ? hover : back)) e.Graphics.FillRectangle(fill, e.Bounds);
        TextRenderer.DrawText(e.Graphics, GetItemText(Items[e.Index]), Font, Rectangle.Inflate(e.Bounds, -4, 0), ink,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg != 0x000F) return;  // WM_PAINT
        using (var g = Graphics.FromHwnd(Handle))
        {
            var r = ClientRectangle;
            int arrowWidth = SystemInformation.VerticalScrollBarWidth;
            var arrow = new Rectangle(r.Width - arrowWidth - 1, 1, arrowWidth, r.Height - 2);
            using (var fill = new SolidBrush(back)) g.FillRectangle(fill, arrow);
            using (var border = new Pen(hover)) g.DrawRectangle(border, 0, 0, r.Width - 1, r.Height - 1);
            int cx = arrow.Left + arrow.Width / 2, cy = arrow.Top + arrow.Height / 2;
            using (var mark = new SolidBrush(Enabled ? muted : hover))
                g.FillPolygon(mark, new[] { new Point(cx - 4, cy - 2), new Point(cx + 4, cy - 2), new Point(cx, cy + 3) });
        }
    }
}


