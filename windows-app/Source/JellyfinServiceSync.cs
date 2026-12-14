using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

internal sealed class ServiceSync
{
    private readonly ServiceConnections connections;
    private readonly string directory;
    private readonly string shows;
    private readonly string serverShows;
    private readonly string jellyfin;
    private readonly string sessionPath;
    private readonly string sorterLock;
    private readonly Dictionary<MediaService, ServiceConnection> active = new Dictionary<MediaService, ServiceConnection>();
    private readonly List<string> messages = new List<string>();

    // Every TV library as { folder in Windows, folder in Jellyfin }; the first is the main library.
    private readonly List<string[]> roots = new List<string[]>();

    public ServiceSync(string state, string shows, string jellyfin, string serverShows, string sessionPath,
        IEnumerable<string[]> otherLibraries = null)
    {
        this.shows = shows;
        this.serverShows = string.IsNullOrWhiteSpace(serverShows) ? shows : serverShows;
        roots.Add(new[] { shows, this.serverShows });
        foreach (var library in otherLibraries ?? Enumerable.Empty<string[]>())
            roots.Add(new[] { library[0], string.IsNullOrWhiteSpace(library[1]) ? library[0] : library[1] });
        this.jellyfin = jellyfin;
        this.sessionPath = sessionPath;
        sorterLock = Path.Combine(state, "sort.lock");
        connections = new ServiceConnections(state);
        using (var sha = SHA256.Create())
        {
            var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(jellyfin + "\n" + shows.ToUpperInvariant() + "\n" + this.serverShows));
            directory = Path.Combine(state, "services", "pending-" + BitConverter.ToString(bytes).Replace("-", ""));
        }
        foreach (MediaService service in new[] { MediaService.Seerr, MediaService.Bazarr, MediaService.Sonarr })
        {
            try
            {
                var item = connections.Load(service);
                if (item != null) active.Add(service, item);
            }
            catch (Exception) { messages.Add(Label(service) + " — Open Services and reconnect."); }
        }
    }

    public string CreateEventPath()
    {
        if (active.Count == 0) return null;
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, Guid.NewGuid().ToString("N") + ".events");
    }

    // The sorter's lock is held for the length of a sort: wait for it (up to a minute) instead of giving up.
    private static async Task<FileStream> OpenExclusive(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            bool busy = false;
            try { return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { if (attempt >= 60) throw; busy = true; }
            if (busy) await Task.Delay(1000);
        }
    }

    public async Task<string> Notify(HttpClient client)
    {
        if (!Directory.Exists(directory) || active.Count == 0) return string.Join(Environment.NewLine, messages);
        try
        {
            using (File.Open(Path.Combine(directory, "sync.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                var pendingPath = Path.Combine(directory, "pending.json");
                var json = ServiceConnections.Json();
                var queue = File.Exists(pendingPath) ? json.Deserialize<List<PendingMedia>>(File.ReadAllText(pendingPath)) :
                    new List<PendingMedia>();
                using (await OpenExclusive(sorterLock))
                {
                    foreach (string path in Directory.GetFiles(directory, "*.events"))
                    {
                        foreach (string line in File.ReadLines(path).Where(line => !string.IsNullOrWhiteSpace(line)))
                        {
                            PendingMedia item;
                            try { item = json.Deserialize<PendingMedia>(line); }
                            catch (ArgumentException) { continue; }
                            if (!Valid(item) || queue.Any(prior => prior.Kind == item.Kind &&
                                prior.VideoPath.Equals(item.VideoPath, StringComparison.OrdinalIgnoreCase))) continue;
                            item.Seerr = item.Kind == "Episode" && active.ContainsKey(MediaService.Seerr);
                            item.Sonarr = item.Kind == "Episode" && active.ContainsKey(MediaService.Sonarr);
                            item.Bazarr = item.Kind == "Subtitle" && active.ContainsKey(MediaService.Bazarr);
                            if (item.Seerr || item.Sonarr || item.Bazarr) queue.Add(item);
                        }
                        SaveQueue(pendingPath, queue);
                        File.Delete(path);
                    }
                }
                queue.RemoveAll(item => !Valid(item));
                await Run(MediaService.Sonarr, () => NotifySonarr(client, queue));
                await Run(MediaService.Bazarr, () => NotifyBazarr(client, queue));
                await Run(MediaService.Seerr, () => NotifySeerr(client, queue));
                SaveQueue(pendingPath, queue);
            }
        }
        catch (IOException) { messages.Add("Service updates will retry on the next sort."); }
        catch (Exception) { messages.Add("Unable to prepare service updates. The app will retry on the next sort."); }
        return string.Join(Environment.NewLine, messages);
    }

    private bool Valid(PendingMedia item)
    {
        return item != null && (item.Kind == "Episode" || item.Kind == "Subtitle") &&
            item.SeriesPath != null && roots.Any(root => string.Equals(Path.GetDirectoryName(item.SeriesPath), root[0], StringComparison.OrdinalIgnoreCase)) &&
            item.VideoPath != null && item.VideoPath.StartsWith(item.SeriesPath + "\\", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(item.VideoPath);
    }

    private static void SaveQueue(string path, List<PendingMedia> queue)
    {
        var remaining = queue.Where(item => item.Seerr || item.Sonarr || item.Bazarr).ToList();
        LibraryWindow.WriteAtomically(path, Encoding.UTF8.GetBytes(ServiceConnections.Json().Serialize(remaining)));
    }

    private async Task Run(MediaService service, Func<Task> notify)
    {
        if (!active.ContainsKey(service)) return;
        try { await notify(); }
        catch (ServiceException error) { messages.Add(Label(service) + " — " + error.Message + " The app will retry on the next sort."); }
        catch (Exception) { messages.Add(Label(service) + " — The update failed. The app will retry on the next sort."); }
    }

    private async Task NotifySonarr(HttpClient client, List<PendingMedia> queue)
    {
        var updates = queue.Where(item => item.Sonarr).GroupBy(item => item.SeriesPath, StringComparer.OrdinalIgnoreCase).ToList();
        if (updates.Count == 0) return;
        var service = active[MediaService.Sonarr];
        var series = ServiceConnections.Json().Deserialize<ServiceConnections.MediaItem[]>(
            await ServiceConnections.Request(client, service, HttpMethod.Get, "/api/v3/series"));
        int sent = 0;
        foreach (var group in updates)
        {
            var matches = series.Where(item => item.id > 0 && MatchesPath(item.path, ServicePath(service, group.Key))).ToList();
            // The service may mount the library at another path: then the show's folder name must be unique there.
            if (matches.Count == 0) matches = series.Where(item => item.id > 0 && SameTail(item.path, group.Key, 1)).ToList();
            if (matches.Count != 1) continue;
            await ServiceConnections.QueueArrCommand(client, service, new { name = "RescanSeries", seriesId = matches[0].id });
            foreach (var item in group) item.Sonarr = false;
            sent++;
        }
        if (sent > 0) messages.Add("Sonarr — A scan was requested for the new episodes.");
        if (sent < updates.Count) messages.Add("Sonarr — Some series need to be registered under the same library path.");
    }

    private async Task NotifyBazarr(HttpClient client, List<PendingMedia> queue)
    {
        var updates = queue.Where(item => item.Bazarr).GroupBy(item => item.SeriesPath, StringComparer.OrdinalIgnoreCase).ToList();
        if (updates.Count == 0) return;
        var service = active[MediaService.Bazarr];
        var series = ServiceConnections.Json().Deserialize<ServiceConnections.MediaList>(
            await ServiceConnections.Request(client, service, HttpMethod.Get, "/api/series")).data;
        int sent = 0;
        foreach (var group in updates)
        {
            var matches = series.Where(item => item.sonarrSeriesId > 0 && MatchesPath(item.path, ServicePath(service, group.Key))).ToList();
            if (matches.Count == 0) matches = series.Where(item => item.sonarrSeriesId > 0 && SameTail(item.path, group.Key, 1)).ToList();
            if (matches.Count != 1) continue;
            int id = matches[0].sonarrSeriesId;
            var episodes = ServiceConnections.Json().Deserialize<ServiceConnections.MediaList>(
                await ServiceConnections.Request(client, service, HttpMethod.Get, "/api/episodes?seriesid%5B%5D=" + id)).data;
            var ready = group.Where(change => episodes.Any(item => MatchesPath(item.path, ServicePath(service, change.VideoPath)) ||
                SameTail(item.path, change.VideoPath, 3))).ToList();
            if (ready.Count == 0) continue;
            string route = "/api/series?action=scan-disk&seriesid=" + id;
            await ServiceConnections.Request(client, service, new HttpMethod("PATCH"), route);
            foreach (var item in ready) item.Bazarr = false;
            sent++;
        }
        if (sent > 0) messages.Add("Bazarr — A scan of the subtitle files was requested.");
        if (updates.SelectMany(group => group).Any(item => item.Bazarr))
            messages.Add("Bazarr — Remaining updates will retry once the episodes appear in its library.");
    }

    private async Task NotifySeerr(HttpClient client, List<PendingMedia> queue)
    {
        var updates = queue.Where(item => item.Seerr).GroupBy(item => item.SeriesPath, StringComparer.OrdinalIgnoreCase).ToList();
        if (updates.Count == 0) return;
        if (!File.Exists(sessionPath)) throw new ServiceException("Connect Jellyfin so the app can check that episodes are indexed.");
        var service = active[MediaService.Seerr];
        byte[] token = ProtectedData.Unprotect(Convert.FromBase64String(File.ReadAllText(sessionPath)), null, DataProtectionScope.CurrentUser);
        try
        {
            var mediaServer = new ServiceConnection { Address = jellyfin, Key = Encoding.UTF8.GetString(token) };
            var ready = await FindIndexedEpisodes(client, mediaServer, updates);
            if (ready.Count < updates.Sum(group => group.Count()))
            {
                await Task.Delay(1800);
                ready = await FindIndexedEpisodes(client, mediaServer, updates);
            }
            if (ready.Count > 0)
            {
                var jobs = ServiceConnections.Json().Deserialize<ServiceConnections.SeerrJob[]>(
                    await ServiceConnections.Request(client, service, HttpMethod.Get, "/api/v1/settings/jobs"));
                var job = jobs.FirstOrDefault(item => item.id == ServiceConnections.RecentSeerrJob) ??
                    jobs.FirstOrDefault(item => item.id == "jellyfin-full-scan");
                if (job == null) throw new ServiceException("Enable the Jellyfin library scan in Jellyseerr settings.");
                if (job.running)
                {
                    messages.Add("Jellyseerr — A scan is already running. The app will retry on the next sort.");
                    return;
                }
                var started = ServiceConnections.Json().Deserialize<ServiceConnections.SeerrJob>(
                    await ServiceConnections.Request(client, service, HttpMethod.Post,
                        "/api/v1/settings/jobs/" + job.id + "/run"));
                if (started == null || started.id != job.id) throw new ServiceException("Unable to confirm the library scan request.");
                foreach (var item in ready) item.Seerr = false;
                messages.Add("Jellyseerr — A library scan was requested after Jellyfin indexed the episodes.");
            }
            if (updates.SelectMany(group => group).Any(item => item.Seerr))
                messages.Add("Jellyseerr — Some episodes are waiting for Jellyfin to index them. The app will retry on the next sort.");
        }
        finally { Array.Clear(token, 0, token.Length); }
    }

    private async Task<List<PendingMedia>> FindIndexedEpisodes(HttpClient client, ServiceConnection mediaServer,
        List<IGrouping<string, PendingMedia>> groups)
    {
        var ready = new List<PendingMedia>();
        JellyfinItem[] allSeries = null;
        foreach (var group in groups)
        {
            string seriesPath = JellyfinPath(group.Key);
            string name = Path.GetFileName(group.Key);
            string query = "/Items?recursive=true&includeItemTypes=Series&fields=Path&searchTerm=" + Uri.EscapeDataString(name);
            var indexed = await JellyfinItems(client, mediaServer, query);
            var series = indexed.FirstOrDefault(item => MatchesPath(item.Path, seriesPath));
            // The metadata provider can use a different display title from the folder.
            if (series == null)
            {
                if (allSeries == null)
                    allSeries = await JellyfinItems(client, mediaServer, "/Items?recursive=true&includeItemTypes=Series&fields=Path");
                series = allSeries.FirstOrDefault(item => MatchesPath(item.Path, seriesPath));
            }
            Guid id;
            if (series == null || !Guid.TryParse(series.Id, out id)) continue;
            var episodes = await JellyfinItems(client, mediaServer,
                "/Items?parentId=" + id.ToString("N") + "&recursive=true&includeItemTypes=Episode&fields=Path");
            var paths = new HashSet<string>(episodes.Where(item => item.Path != null).Select(item => Normalize(item.Path)),
                StringComparer.OrdinalIgnoreCase);
            ready.AddRange(group.Where(item => paths.Contains(JellyfinPath(item.VideoPath))));
        }
        return ready;
    }

    private static async Task<JellyfinItem[]> JellyfinItems(HttpClient client, ServiceConnection server, string query)
    {
        return ServiceConnections.Json().Deserialize<JellyfinResults>(
            await ServiceConnections.Request(client, server, HttpMethod.Get, query, header: "X-Emby-Token")).Items;
    }

    // A service's own library path applies to the main library; other libraries use their Jellyfin folder,
    // which is the same in the other containers when they share Jellyfin's /data mapping.
    private string ServicePath(ServiceConnection connection, string localPath)
    {
        string[] root = RootOf(localPath);
        bool main = root == roots[0];
        return RemotePath(main && !string.IsNullOrWhiteSpace(connection.LibraryPath) ? connection.LibraryPath : root[1], root[0], localPath);
    }

    private string JellyfinPath(string localPath)
    {
        string[] root = RootOf(localPath);
        return RemotePath(root[1], root[0], localPath);
    }

    private string[] RootOf(string localPath)
    {
        return roots.FirstOrDefault(root => localPath.StartsWith(root[0] + "\\", StringComparison.OrdinalIgnoreCase)) ?? roots[0];
    }

    private static string RemotePath(string root, string localRoot, string localPath)
    {
        return Normalize(root) + "/" + Normalize(localPath.Substring(localRoot.Length + 1));
    }

    private static string Normalize(string path) { return path.Replace('\\', '/').TrimEnd('/'); }

    // True when the last "depth" folder/file names agree: 1 = the show folder, 3 = show/season/file.
    private static bool SameTail(string candidate, string localPath, int depth)
    {
        if (candidate == null || localPath == null) return false;
        string[] remote = Normalize(candidate).Split('/'), local = Normalize(localPath).Split('/');
        return remote.Length >= depth && local.Length >= depth &&
            remote.Skip(remote.Length - depth).SequenceEqual(local.Skip(local.Length - depth), StringComparer.OrdinalIgnoreCase);
    }
    private static bool MatchesPath(string candidate, string path)
    {
        return candidate != null && string.Equals(Normalize(candidate), path, StringComparison.OrdinalIgnoreCase);
    }
    private static string Label(MediaService service) { return service == MediaService.Seerr ? "Jellyseerr" : service.ToString(); }

    internal sealed class PendingMedia
    {
        public string Kind { get; set; }
        public string SeriesPath { get; set; }
        public string VideoPath { get; set; }
        public bool Seerr { get; set; }
        public bool Sonarr { get; set; }
        public bool Bazarr { get; set; }
    }
    internal sealed class JellyfinResults { public JellyfinItem[] Items { get; set; } }
    internal sealed class JellyfinItem { public string Id { get; set; } public string Path { get; set; } }
}
