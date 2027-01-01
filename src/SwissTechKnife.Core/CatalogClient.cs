using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace SwissTechKnife.Core
{
    public sealed class CatalogResult
    {
        public CatalogResult(Catalog catalog, Uri source, bool fromCache, Exception error)
        {
            Catalog = catalog;
            Source = source;
            FromCache = fromCache;
            Error = error;
        }

        public Catalog Catalog { get; }

        public Uri Source { get; }

        /// <summary>True when the live catalog failed and the last good copy was used instead.</summary>
        public bool FromCache { get; }

        public Exception Error { get; }
    }

    /// <summary>Fetches catalog.json (http/https/file) and keeps the last good copy for offline starts.</summary>
    public sealed class CatalogClient
    {
        private const string Source = "Catalog";
        private static readonly Lazy<HttpClient> SharedHttp = new Lazy<HttpClient>(CreateHttp);
        private readonly HostPaths _paths;
        private readonly HttpClient _http;
        /// <summary>The last catalog this session got from its source, so a repeated check can tell that nothing changed.</summary>
        private volatile Snapshot _last;
        private volatile Announcement _announced;

        public CatalogClient(HostPaths paths) : this(paths, null)
        {
        }

        /// <param name="http">Replaces the shared client (tests).</param>
        internal CatalogClient(HostPaths paths, HttpClient http)
        {
            _paths = paths;
            _http = http;
        }

        /// <summary>Published catalog: module and host updates reach every install through it.</summary>
        public const string DefaultCatalogUrl = "https://raw.githubusercontent.com/luingry/SwissTechKnife/main/catalog/catalog.json";

        /// <summary>The same file as of one commit. Unlike the address of a branch, GitHub never serves an older copy of it.</summary>
        private const string CommitCatalogUrl = "https://raw.githubusercontent.com/luingry/SwissTechKnife/{0}/catalog/catalog.json";

        /// <summary>GitHub may serve the branch's previous file for 5 minutes after a push; twice that, to be safe.</summary>
        private static readonly TimeSpan BranchDelay = TimeSpan.FromMinutes(10);

        /// <summary>
        /// The published catalog is now the one in this commit. Until the branch's address has surely caught up, every
        /// load and check reads the commit, so nothing goes back to the older file. False when it was already known.
        /// </summary>
        public bool Announce(string commit)
        {
            if (_announced?.Commit == commit)
            {
                return false;
            }
            _announced = new Announcement(commit, DateTime.UtcNow + BranchDelay);
            return true;
        }

        /// <summary>Where the catalog is read from right now; it keeps being known by <paramref name="uri"/>.</summary>
        private Uri AddressOf(Uri uri)
        {
            Announcement announced = _announced;
            return announced != null && DateTime.UtcNow < announced.ExpiresUtc && uri.AbsoluteUri == DefaultCatalogUrl
                ? new Uri(string.Format(CommitCatalogUrl, announced.Commit))
                : uri;
        }

        /// <summary>Catalog bundled with the installer: used offline before any online catalog was cached.</summary>
        public static Uri BundledCatalogUri(string appDirectory) => new Uri(Path.GetFullPath(Path.Combine(appDirectory, "feed", "catalog.json")));

        public static Uri ResolveCatalogUri(string setting, string appDirectory)
        {
            string value = string.IsNullOrWhiteSpace(setting) ? DefaultCatalogUrl : setting.Trim();
            if (Uri.TryCreate(value, UriKind.Absolute, out Uri absolute) && (absolute.Scheme == Uri.UriSchemeHttps || absolute.Scheme == Uri.UriSchemeHttp || absolute.IsFile))
            {
                return absolute;
            }
            string path = Path.IsPathRooted(value) ? value : Path.Combine(appDirectory, value);
            return new Uri(Path.GetFullPath(path));
        }

        /// <summary>
        /// Address of a package, installer or icon named by a catalog. It must be https; only a catalog on this computer
        /// (a development feed) may also name local files and local servers.
        /// </summary>
        public static bool TryResolve(Uri catalogUri, string address, out Uri uri) =>
            Uri.TryCreate(catalogUri, address, out uri)
            && (uri.Scheme == Uri.UriSchemeHttps || ((catalogUri.IsFile || catalogUri.IsLoopback) && (uri.IsFile || IsAllowed(uri))));

        /// <summary>https, or http to this computer (development and tests).</summary>
        private static bool IsAllowed(Uri uri) =>
            uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);

        /// <summary>Last resort when the catalog is unreachable and nothing is cached (e.g. first start offline).</summary>
        public Uri FallbackUri { get; set; }

        private string CacheSourceFile => _paths.CatalogCacheFile + ".source";

        public async Task<CatalogResult> LoadAsync(Uri uri, CancellationToken cancellationToken)
        {
            try
            {
                return await FetchAsync(uri, null, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                _last = null; // An older copy is shown from here on: the next check has to deliver the catalog again.
                Log.Warn(Source, "Catalog unavailable at " + uri + ": " + ex.Message);
                if (CacheMatches(uri))
                {
                    try
                    {
                        Catalog cached = Sanitize(Json.ReadFile<Catalog>(_paths.CatalogCacheFile));
                        return new CatalogResult(cached, uri, fromCache: true, error: ex);
                    }
                    catch (Exception cacheError)
                    {
                        Log.Warn(Source, "Catalog cache unreadable: " + cacheError.Message);
                    }
                }
                if (FallbackUri != null && FallbackUri != uri && FallbackUri.IsFile && File.Exists(FallbackUri.LocalPath))
                {
                    try
                    {
                        Catalog bundled = Sanitize(Json.ReadFile<Catalog>(FallbackUri.LocalPath));
                        // Relative package paths resolve against the bundled feed, so its packages still install offline.
                        return new CatalogResult(bundled, FallbackUri, fromCache: true, error: ex);
                    }
                    catch (Exception bundledError)
                    {
                        Log.Warn(Source, "Bundled catalog unreadable: " + bundledError.Message);
                    }
                }
                return new CatalogResult(new Catalog(), uri, fromCache: false, error: ex);
            }
        }

        /// <summary>
        /// Cheap repeated check: null when the catalog is still the one last fetched in this session. Unlike
        /// <see cref="LoadAsync"/> it throws when the source is unreachable, so the caller keeps what it already shows.
        /// </summary>
        public Task<CatalogResult> CheckAsync(Uri uri, CancellationToken cancellationToken)
        {
            Snapshot last = _last;
            return FetchAsync(uri, last != null && last.Source == uri ? last : null, cancellationToken);
        }

        /// <param name="known">The copy to compare with: null is returned when the source still has it.</param>
        private async Task<CatalogResult> FetchAsync(Uri uri, Snapshot known, CancellationToken cancellationToken)
        {
            byte[] bytes;
            string etag = null;
            if (uri.IsFile)
            {
                bytes = await ReadAllAsync(uri, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                using (HttpResponseMessage response = await GetAsync(_http, AddressOf(uri), HttpCompletionOption.ResponseContentRead, cancellationToken, known?.ETag).ConfigureAwait(false))
                {
                    if (known != null && response.StatusCode == HttpStatusCode.NotModified)
                    {
                        return null;
                    }
                    response.EnsureSuccessStatusCode();
                    bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    etag = response.Headers.ETag?.ToString();
                }
            }
            if (known != null && known.Bytes.SequenceEqual(bytes))
            {
                return null; // Files, and servers without ETags.
            }
            Catalog catalog = Sanitize(Json.Deserialize<Catalog>(bytes));
            TryWriteCache(bytes, uri);
            _last = new Snapshot(uri, bytes, etag);
            return new CatalogResult(catalog, uri, fromCache: false, error: null);
        }

        /// <summary>
        /// Uses the last saved catalog without touching the network (update checks not due).
        /// Falls back to a live load when nothing is cached yet.
        /// </summary>
        public async Task<CatalogResult> LoadCachedAsync(Uri uri, CancellationToken cancellationToken)
        {
            return await TryLoadSavedAsync(uri, cancellationToken).ConfigureAwait(false)
                ?? await LoadAsync(uri, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>The last saved catalog, never touching the network; null when there is none for this address.</summary>
        public Task<CatalogResult> TryLoadSavedAsync(Uri uri, CancellationToken cancellationToken) => Task.Run(() =>
        {
            if (!CacheMatches(uri))
            {
                return null;
            }
            try
            {
                return new CatalogResult(Sanitize(Json.ReadFile<Catalog>(_paths.CatalogCacheFile)), uri, fromCache: true, error: null);
            }
            catch (Exception ex)
            {
                Log.Warn(Source, "Catalog cache unreadable: " + ex.Message);
                return null;
            }
        }, cancellationToken);

        /// <summary>Drops malformed and duplicate entries so one bad entry never hides the rest.</summary>
        internal static Catalog Sanitize(Catalog catalog)
        {
            var result = new Catalog { Schema = catalog?.Schema ?? 1 };
            if (catalog?.Host != null)
            {
                if (HostUpdate.IsValid(catalog.Host))
                {
                    result.Host = catalog.Host;
                }
                else
                {
                    Log.Warn(Source, "Skipped invalid host entry: " + (catalog.Host.Version ?? "<null>"));
                }
            }
            if (catalog?.Modules == null)
            {
                return result;
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (CatalogEntry entry in catalog.Modules)
            {
                if (entry == null || !ModuleId.IsValid(entry.Id) || string.IsNullOrWhiteSpace(entry.Name))
                {
                    Log.Warn(Source, "Skipped invalid catalog entry: " + (entry?.Id ?? "<null>"));
                    continue;
                }
                if (!seen.Add(entry.Id))
                {
                    Log.Warn(Source, "Skipped duplicate catalog entry: " + entry.Id);
                    continue;
                }
                result.Modules.Add(entry);
            }
            return result;
        }

        public static async Task<byte[]> ReadAllAsync(Uri uri, CancellationToken cancellationToken)
        {
            if (uri.IsFile)
            {
                return await Task.Run(() => File.ReadAllBytes(uri.LocalPath), cancellationToken).ConfigureAwait(false);
            }
            using (HttpResponseMessage response = await GetAsync(null, uri, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// GET with the shared client. HttpClient reports its own timeout as a cancellation, which callers rightly let
        /// through as "the user gave up"; here it becomes the network failure it is. Only https is used, also after a redirect.
        /// </summary>
        /// <param name="etag">Asks for the content only if it no longer has this ETag (304 otherwise).</param>
        internal static async Task<HttpResponseMessage> GetAsync(HttpClient http, Uri uri, HttpCompletionOption completion, CancellationToken cancellationToken, string etag = null)
        {
            RequireAllowed(uri);
            http = http ?? SharedHttp.Value;
            HttpResponseMessage response;
            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
                {
                    if (etag != null)
                    {
                        request.Headers.TryAddWithoutValidation("If-None-Match", etag);
                    }
                    response = await http.SendAsync(request, completion, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new HttpRequestException($"No answer from {uri.Host} within {http.Timeout.TotalSeconds:0.#} s.", ex);
            }
            try
            {
                RequireAllowed(response.RequestMessage?.RequestUri ?? uri);
            }
            catch
            {
                response.Dispose();
                throw;
            }
            return response;
        }

        private static void RequireAllowed(Uri uri)
        {
            if (!IsAllowed(uri))
            {
                throw new HttpRequestException("Only https addresses are used, not " + uri);
            }
        }

        /// <summary>The cache is only valid for the catalog it came from (relative URLs resolve against it).</summary>
        private bool CacheMatches(Uri uri)
        {
            try
            {
                return File.Exists(_paths.CatalogCacheFile)
                    && File.Exists(CacheSourceFile)
                    && string.Equals(File.ReadAllText(CacheSourceFile).Trim(), uri.AbsoluteUri, StringComparison.Ordinal);
            }
            catch (IOException)
            {
                return false;
            }
        }

        private void TryWriteCache(byte[] bytes, Uri source)
        {
            try
            {
                Directory.CreateDirectory(_paths.Cache);
                File.WriteAllText(CacheSourceFile, source.AbsoluteUri);
                string temp = _paths.CatalogCacheFile + ".tmp";
                File.WriteAllBytes(temp, bytes);
                if (File.Exists(_paths.CatalogCacheFile))
                {
                    File.Delete(_paths.CatalogCacheFile);
                }
                File.Move(temp, _paths.CatalogCacheFile);
            }
            catch (Exception ex)
            {
                Log.Warn(Source, "Could not cache catalog: " + ex.Message);
            }
        }

        private sealed class Announcement
        {
            public Announcement(string commit, DateTime expiresUtc)
            {
                Commit = commit;
                ExpiresUtc = expiresUtc;
            }

            public string Commit { get; }

            public DateTime ExpiresUtc { get; }
        }

        private sealed class Snapshot
        {
            public Snapshot(Uri source, byte[] bytes, string etag)
            {
                Source = source;
                Bytes = bytes;
                ETag = etag;
            }

            public Uri Source { get; }

            public byte[] Bytes { get; }

            public string ETag { get; }
        }

        private static HttpClient CreateHttp()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var client = new HttpClient(new Ipv4Fallback(new HttpClientHandler()))
            {
                Timeout = TimeSpan.FromSeconds(60),
                // What is read into memory (catalog, icons); packages and installers are streamed with their own limit.
                MaxResponseContentBufferSize = 16 * 1024 * 1024,
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("SwissTechKnife/" + typeof(CatalogClient).Assembly.GetName().Version);
            return client;
        }
    }
}
