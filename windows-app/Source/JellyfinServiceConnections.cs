using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal enum MediaService { Seerr, Bazarr, Radarr, Sonarr }

internal sealed class ServiceConnection
{
    public string Address { get; set; }
    public string Key { get; set; }
    public string LibraryPath { get; set; }
    public string LocalMovieRoot { get; set; }

    public static string ParseAddress(string value)
    {
        Uri uri;
        if (!Uri.TryCreate((value ?? "").Trim(), UriKind.Absolute, out uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ServiceException("Enter the full service URL, including http:// or https://.");
        return uri.AbsoluteUri.TrimEnd('/');
    }
}

internal sealed class ServiceException : Exception
{
    public ServiceException(string message) : base(message) {}
}

internal sealed class ServiceConnections
{
    public const string RecentSeerrJob = "jellyfin-recently-added-scan";
    private readonly string directory;
    internal static JavaScriptSerializer Json() { return new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 }; }

    public ServiceConnections(string state) { directory = Path.Combine(state, "services"); }

    private string ConnectionPath(MediaService service) { return Path.Combine(directory, service + ".dpapi"); }

    public ServiceConnection Load(MediaService service)
    {
        string path = ConnectionPath(service);
        if (!File.Exists(path)) return null;
        byte[] data = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
        try
        {
            var connection = Json().Deserialize<ServiceConnection>(Encoding.UTF8.GetString(data));
            connection.Address = ServiceConnection.ParseAddress(connection.Address);
            return connection;
        }
        finally { Array.Clear(data, 0, data.Length); }
    }

    public void Save(MediaService service, ServiceConnection connection)
    {
        Directory.CreateDirectory(directory);
        byte[] data = Encoding.UTF8.GetBytes(Json().Serialize(connection));
        try
        {
            LibraryWindow.WriteAtomically(ConnectionPath(service),
                ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser));
        }
        finally { Array.Clear(data, 0, data.Length); }
    }

    public void Disconnect(MediaService service) { File.Delete(ConnectionPath(service)); }

    public static HttpClient MakeClient()
    {
        return new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false }) {
            Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 16 * 1024 * 1024
        };
    }

    public static async Task<string> Request(HttpClient client, ServiceConnection connection, HttpMethod method, string path,
        object payload = null, string header = "X-Api-Key")
    {
        using (var message = new HttpRequestMessage(method, connection.Address + path))
        {
            if (string.IsNullOrWhiteSpace(connection.Key) ||
                connection.Key.Any(c => c < 33 || c > 126) || !message.Headers.TryAddWithoutValidation(header, connection.Key))
                throw new ServiceException("Check the API key.");
            message.Headers.Accept.ParseAdd("application/json");
            if (payload != null) message.Content = new StringContent(Json().Serialize(payload), Encoding.UTF8, "application/json");
            using (var response = await client.SendAsync(message))
            {
                int status = (int)response.StatusCode;
                if (status == 401 || status == 403) throw new ServiceException("The service rejected the API key or its permissions.");
                if (status >= 300 && status < 400) throw new ServiceException("Use the service's final URL, including its base path if applicable.");
                if (!response.IsSuccessStatusCode) throw new ServiceException("The service returned HTTP " + status + ".");
                return response.Content == null ? "" : await response.Content.ReadAsStringAsync();
            }
        }
    }

    public static async Task Verify(HttpClient client, MediaService service, ServiceConnection connection)
    {
        if (service == MediaService.Seerr)
        {
            var jobs = Json().Deserialize<SeerrJob[]>(await Request(client, connection, HttpMethod.Get, "/api/v1/settings/jobs"));
            if (jobs == null || !jobs.Any(job => job.id == RecentSeerrJob || job.id == "jellyfin-full-scan"))
                throw new ServiceException("Connect Jellyfin in Jellyseerr settings and enable the library first.");
            return;
        }
        if (service == MediaService.Bazarr)
        {
            var library = Json().Deserialize<MediaList>(await Request(client, connection, HttpMethod.Get, "/api/series?start=0&length=1"));
            if (library == null || library.data == null) throw new ServiceException("The Bazarr server did not return a TV library.");
            return;
        }
        var status = Json().Deserialize<ArrStatus>(await Request(client, connection, HttpMethod.Get, "/api/v3/system/status"));
        if (status == null || !string.Equals(status.appName, service.ToString(), StringComparison.OrdinalIgnoreCase))
            throw new ServiceException("The URL does not match " + service + ".");
    }

    public static async Task<MediaItem[]> RadarrMovies(HttpClient client, ServiceConnection connection)
    {
        var movies = Json().Deserialize<MediaItem[]>(await Request(client, connection, HttpMethod.Get, "/api/v3/movie"));
        return movies.Where(movie => movie.id > 0 && !string.IsNullOrWhiteSpace(movie.title))
            .OrderBy(movie => movie.title, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public static async Task RescanMovie(HttpClient client, ServiceConnection connection, int id)
    {
        await QueueArrCommand(client, connection, new { name = "RescanMovie", movieId = id });
    }

    public static async Task<string> ImportMovie(HttpClient client, ServiceConnection connection, int id, string source)
    {
        var movie = Json().Deserialize<MediaItem>(await Request(client, connection, HttpMethod.Get, "/api/v3/movie/" + id));
        if (movie == null || movie.id != id || string.IsNullOrWhiteSpace(movie.path))
            throw new ServiceException("Unable to find the movie folder in Radarr.");
        if (movie.hasFile) throw new ServiceException("Radarr already has a file for this movie.");
        string destination = await Task.Run(() => CopyMovie(connection, movie, source));
        try
        {
            await RescanMovie(client, connection, movie.id);
            return "Added " + Path.GetFileName(destination) + " and requested a Radarr rescan.";
        }
        catch (Exception)
        {
            return "Added " + Path.GetFileName(destination) + ". Unable to request a Radarr rescan.";
        }
    }

    private static string CopyMovie(ServiceConnection connection, MediaItem movie, string source)
    {
        string root = ExistingMovieRoot(connection.LocalMovieRoot);
        string serverRoot = string.IsNullOrWhiteSpace(connection.LibraryPath) ? root : connection.LibraryPath;
        string prefix = serverRoot.Replace('\\', '/').TrimEnd('/') + "/";
        string serverPath = movie.path.Replace('\\', '/').TrimEnd('/');
        if (!serverPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new ServiceException("The movie folder is outside the configured Radarr library.");
        string folder = serverPath.Substring(prefix.Length);
        string name = movie.title + (movie.year > 0 ? " (" + movie.year + ")" : "");
        foreach (char invalid in Path.GetInvalidFileNameChars()) name = name.Replace(invalid, ' ');
        name = name.Trim().TrimEnd('.');
        return CopyMovieFile(root, folder, SafeName(name) ? name : folder, source);
    }

    internal static readonly string[] MovieExtensions = { ".mkv", ".mp4", ".m4v", ".avi", ".mov", ".webm", ".wmv", ".ts", ".m2ts", ".mpg", ".mpeg" };

    internal static string CopyMovieFile(string root, string folder, string name, string source)
    {
        if (!MovieExtensions.Contains(Path.GetExtension(source), StringComparer.OrdinalIgnoreCase))
            throw new ServiceException("Choose a video file for the movie.");
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new ServiceException("The movie library folder is a link.");
        if (!SafeName(folder)) throw new ServiceException("The movie folder name is not valid on Windows.");
        string targetFolder = Path.Combine(root, folder);
        if (Directory.Exists(targetFolder) && (File.GetAttributes(targetFolder) & FileAttributes.ReparsePoint) != 0)
            throw new ServiceException("The movie folder is a link to another location.");
        Directory.CreateDirectory(targetFolder);
        using (var importLock = new FileStream(Path.Combine(targetFolder, ".jellyfin-import.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose))
        {
            if (Directory.EnumerateFiles(targetFolder).Any(file => MovieExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)))
                throw new ServiceException("The movie folder already contains a video.");
            string destination = Path.Combine(targetFolder, name + Path.GetExtension(source).ToLowerInvariant());
            string temp = Path.Combine(targetFolder, Guid.NewGuid().ToString("N") + ".incoming");
            Leftovers.Add(temp);
            try
            {
                using (var input = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var output = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    if (input.Length == 0) throw new ServiceException("The movie file is empty.");
                    input.CopyTo(output);
                }
                File.Move(temp, destination);
                return destination;
            }
            finally { File.Delete(temp); Leftovers.Done(temp); }
        }
    }

    private static bool SafeName(string name)
    {
        return !string.IsNullOrWhiteSpace(name) && name != "." && name != ".." &&
            name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !name.EndsWith(".") && !name.EndsWith(" ") &&
            !System.Text.RegularExpressions.Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(?:\.|$)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    }

    public static string ExistingMovieRoot(string value)
    {
        var root = (value ?? "").Trim().Replace('/', '\\').TrimEnd('\\');
        if (!Path.IsPathRooted(root) || root.StartsWith(@"\\?\") || root.StartsWith(@"\\.\") ||
            (!root.StartsWith(@"\\") && (root.Length < 3 || root[1] != ':' || root[2] != '\\')) ||
            !Directory.Exists(root))
            throw new ServiceException("Choose an existing movie folder that this computer can access.");
        root = Path.GetFullPath(root).TrimEnd('\\');
        if (root.Equals(Path.GetPathRoot(root).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ||
            (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new ServiceException("Choose a movie folder inside the drive or share that is not a link.");
        return root;
    }

    internal static async Task QueueArrCommand(HttpClient client, ServiceConnection connection, object command)
    {
        var result = Json().Deserialize<MediaItem>(await Request(client, connection, HttpMethod.Post, "/api/v3/command", command));
        if (result == null || result.id <= 0) throw new ServiceException("The service did not return a rescan request ID.");
    }

    internal sealed class ArrStatus { public string appName { get; set; } }
    internal sealed class SeerrJob { public string id { get; set; } public bool running { get; set; } }
    internal sealed class MediaList
    {
        public MediaItem[] data { get; set; }
    }
    internal sealed class MediaItem
    {
        public int id { get; set; }
        public int sonarrSeriesId { get; set; }
        public int year { get; set; }
        public string title { get; set; }
        public string path { get; set; }
        public bool hasFile { get; set; }
        public override string ToString() { return year > 0 ? title + " (" + year + ")" : title; }
    }
}

internal sealed class ServiceConnectionsDialog : Form
{
    private readonly ServiceConnections connections;
    private readonly ComboBox services = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox movies = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox address = Input();
    private readonly TextBox key = Input();
    private readonly TextBox path = Input();
    private readonly TextBox movieRoot = Input();
    private readonly Label pathLabel;
    private readonly Label movieRootLabel;
    private readonly Label note;
    private readonly Button save;
    private readonly Button disconnect;
    private readonly Button loadMovies;
    private readonly Button rescan;
    private readonly Button importMovie;
    private ServiceConnection current;
    private bool busy;

    public ServiceConnectionsDialog(string state)
    {
        connections = new ServiceConnections(state);
        var canvas = Color.FromArgb(13, 23, 36);
        var ink = Color.FromArgb(232, 242, 251);
        var muted = Color.FromArgb(161, 185, 205);
        Text = "Service Connections";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(610, 475);
        MinimumSize = new Size(560, 500);
        AutoScaleMode = AutoScaleMode.Dpi;
        MaximizeBox = MinimizeBox = false;
        BackColor = canvas;
        ForeColor = ink;
        Font = LibraryWindow.UiFont(11);

        var fields = new TableLayoutPanel {
            Dock = DockStyle.Fill, Padding = new Padding(22, 12, 22, 12), ColumnCount = 1, RowCount = 14
        };
        foreach (int height in new[] { 25, 31, 25, 31, 25, 31, 25, 31, 25, 31, 45, 31, 45 })
            fields.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
        fields.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        fields.Controls.Add(LibraryWindow.LabelFor("Service", 10, ink), 0, 0);
        fields.Controls.Add(services, 0, 1);
        fields.Controls.Add(LibraryWindow.LabelFor("Service URL", 10, ink), 0, 2);
        fields.Controls.Add(address, 0, 3);
        fields.Controls.Add(LibraryWindow.LabelFor("API key", 10, ink), 0, 4);
        key.UseSystemPasswordChar = true;
        fields.Controls.Add(key, 0, 5);
        pathLabel = LibraryWindow.LabelFor("TV library path as seen by the service (optional)", 10, ink);
        fields.Controls.Add(pathLabel, 0, 6);
        fields.Controls.Add(path, 0, 7);
        movieRootLabel = LibraryWindow.LabelFor("Movie folder accessible from this computer (for importing files)", 10, ink);
        fields.Controls.Add(movieRootLabel, 0, 8);
        fields.Controls.Add(movieRoot, 0, 9);
        var actions = LibraryWindow.ButtonRow();
        save = LibraryWindow.ActionButton("Test and Save", true, 142);
        disconnect = LibraryWindow.ActionButton("Disconnect", false, 125);
        loadMovies = LibraryWindow.ActionButton("Show Movies", false, 122);
        actions.Controls.AddRange(new Control[] { save, disconnect, loadMovies });
        fields.Controls.Add(actions, 0, 10);
        fields.Controls.Add(movies, 0, 11);
        var movieActions = LibraryWindow.ButtonRow();
        rescan = LibraryWindow.ActionButton("Rescan Movie", false, 157);
        importMovie = LibraryWindow.ActionButton("Add Movie File", false, 157);
        movieActions.Controls.Add(rescan);
        movieActions.Controls.Add(importMovie);
        fields.Controls.Add(movieActions, 0, 12);
        note = LibraryWindow.LabelFor("", 10, muted);
        fields.Controls.Add(note, 0, 13);
        Controls.Add(fields);
        FormClosing += (sender, args) => { if (busy) args.Cancel = true; };
        services.Items.AddRange(new object[] { "Jellyseerr / Seerr", "Bazarr", "Radarr", "Sonarr" });
        services.SelectedIndexChanged += (sender, args) => SelectService();
        movies.SelectedIndexChanged += (sender, args) => UpdateControls();
        save.Click += async (sender, args) => await RunOperation(SaveCurrent);
        disconnect.Click += (sender, args) => {
            try
            {
                connections.Disconnect(SelectedService);
                SelectService();
            }
            catch (IOException) { note.Text = "Unable to disconnect the service."; }
            catch (UnauthorizedAccessException) { note.Text = "Unable to disconnect the service."; }
        };
        loadMovies.Click += async (sender, args) => await RunOperation(async () => {
            using (var client = ServiceConnections.MakeClient())
            {
                var list = await ServiceConnections.RadarrMovies(client, current);
                movies.DataSource = list;
                note.Text = list.Length == 0 ? "The Radarr library is empty." : "Select a movie to rescan its files.";
            }
        });
        rescan.Click += async (sender, args) => await RunOperation(async () => {
            var movie = (ServiceConnections.MediaItem)movies.SelectedItem;
            using (var client = ServiceConnections.MakeClient())
                await ServiceConnections.RescanMovie(client, current, movie.id);
            note.Text = "A movie rescan was requested in Radarr.";
        });
        importMovie.Click += async (sender, args) => await RunOperation(async () => {
            var movie = (ServiceConnections.MediaItem)movies.SelectedItem;
            using (var picker = new OpenFileDialog {
                Title = "Select a file for " + movie,
                Filter = "Video files|*.mkv;*.mp4;*.m4v;*.avi;*.mov;*.webm;*.wmv;*.ts;*.m2ts;*.mpg;*.mpeg"
            })
            {
                if (picker.ShowDialog(this) != DialogResult.OK) { note.Text = "Select a movie from the Radarr library."; return; }
                using (var client = ServiceConnections.MakeClient())
                    note.Text = await ServiceConnections.ImportMovie(client, current, movie.id, picker.FileName);
            }
        });
        services.SelectedIndex = 0;
    }

    private MediaService SelectedService { get { return (MediaService)services.SelectedIndex; } }

    private static TextBox Input()
    {
        return new TextBox { Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle,
            BackColor = Color.FromArgb(20, 35, 51), ForeColor = Color.FromArgb(232, 242, 251) };
    }

    private void SelectService()
    {
        current = null;
        bool hasRoot = SelectedService != MediaService.Seerr;
        pathLabel.Visible = path.Visible = hasRoot;
        bool isRadarr = SelectedService == MediaService.Radarr;
        movies.Visible = rescan.Visible = loadMovies.Visible = importMovie.Visible = isRadarr;
        movieRootLabel.Visible = movieRoot.Visible = isRadarr;
        pathLabel.Text = isRadarr ? "Movie library path in Radarr (if different)" :
            "TV library path as seen by the service (optional)";
        key.Clear();
        movies.DataSource = null;
        try
        {
            current = connections.Load(SelectedService);
            note.Text = current == null ? "Enter the service URL and API key, then select Test and Save." : "Connection saved. Leave the API key blank to keep the current key.";
        }
        catch (Exception) { note.Text = "Unable to read the saved connection. Enter the API key again."; }
        address.Text = current == null ? "" : current.Address;
        path.Text = current == null ? "" : current.LibraryPath;
        movieRoot.Text = current == null ? "" : current.LocalMovieRoot;
        UpdateControls();
    }

    private async Task SaveCurrent()
    {
        var connection = new ServiceConnection {
            Address = ServiceConnection.ParseAddress(address.Text),
            Key = key.Text.Trim(),
            LibraryPath = path.Visible ? path.Text.Trim() : "",
            LocalMovieRoot = movieRoot.Visible && movieRoot.Text.Trim().Length > 0 ?
                ServiceConnections.ExistingMovieRoot(movieRoot.Text) : ""
        };
        if (connection.Key.Length == 0 && current != null && current.Address == connection.Address)
            connection.Key = current.Key;
        if (connection.Key.Length == 0) throw new ServiceException("Enter the service's API key.");
        using (var client = ServiceConnections.MakeClient())
            await ServiceConnections.Verify(client, SelectedService, connection);
        connections.Save(SelectedService, connection);
        SelectService();
        note.Text = "Connection verified and saved.";
    }

    private async Task RunOperation(Func<Task> action)
    {
        busy = true;
        UpdateControls();
        note.Text = "Connecting to the service…";
        try { await action(); }
        catch (ServiceException error) { note.Text = error.Message; }
        catch (Exception) { note.Text = "Unable to connect or read the response. Check the URL and service settings."; }
        finally { busy = false; UpdateControls(); }
    }

    private void UpdateControls()
    {
        services.Enabled = address.Enabled = path.Enabled = movieRoot.Enabled = key.Enabled = save.Enabled = movies.Enabled = !busy;
        disconnect.Enabled = loadMovies.Enabled = !busy && current != null;
        rescan.Enabled = !busy && current != null && movies.SelectedItem != null;
        importMovie.Enabled = rescan.Enabled && !string.IsNullOrWhiteSpace(current.LocalMovieRoot);
    }
}
