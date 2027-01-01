using System;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SwissTechKnife.Core
{
    /// <summary>
    /// Waits for the update service (tools/catalog-worker) to say that the catalog changed, so a running app hears about
    /// a release within seconds without asking for it. One idle WebSocket, off the UI thread; when it drops, the app
    /// connects again and the service repeats the current commit, which covers whatever was missed meanwhile.
    /// </summary>
    public sealed class UpdateListener : IDisposable
    {
        public static readonly Uri DefaultEndpoint = new Uri("wss://stk-catalog-worker.luingry-winputlan.workers.dev/updates");

        private const string Source = "Updates";
        private static readonly Regex CatalogMessage = new Regex("^catalog ([0-9a-f]{40})$", RegexOptions.CultureInvariant);
        private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);
        /// <summary>A frame this often keeps routers from dropping the idle connection and finds out when it is dead (sleep, another network).</summary>
        private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan LongestRetry = TimeSpan.FromMinutes(5);

        private readonly Uri _endpoint;
        private readonly Action<string> _catalogChanged;
        private readonly TimeSpan _firstRetry;
        private readonly Ipv4Fallback _route = new Ipv4Fallback();
        private readonly Random _random = new Random();
        private CancellationTokenSource _running;
        private volatile bool _isConnected;

        /// <param name="catalogChanged">Called on a background thread with the commit that holds the current catalog; often one already known.</param>
        public UpdateListener(Uri endpoint, Action<string> catalogChanged) : this(endpoint, catalogChanged, TimeSpan.FromSeconds(5))
        {
        }

        /// <param name="firstRetry">Wait before the first new attempt (tests).</param>
        internal UpdateListener(Uri endpoint, Action<string> catalogChanged, TimeSpan firstRetry)
        {
            _endpoint = endpoint;
            _catalogChanged = catalogChanged;
            _firstRetry = firstRetry;
        }

        /// <summary>While true, news arrives by itself and regular checks are only a safety net.</summary>
        public bool IsConnected => _isConnected;

        /// <summary>Starts or stops listening; repeating the current state does nothing. Not thread-safe (UI thread).</summary>
        public void Listen(bool on)
        {
            if (on == (_running != null))
            {
                return;
            }
            if (on)
            {
                _running = new CancellationTokenSource();
                CancellationToken stop = _running.Token;
                _ = Task.Run(() => RunAsync(stop));
            }
            else
            {
                _running.Cancel();
                _running = null;
                _isConnected = false;
            }
        }

        public void Dispose() => Listen(false);

        private async Task RunAsync(CancellationToken stop)
        {
            bool failing = false;
            TimeSpan retry = _firstRetry;
            while (!stop.IsCancellationRequested)
            {
                bool wasConnected = false;
                string reason = "closed by the service";
                try
                {
                    using (ClientWebSocket socket = await ConnectAsync(stop).ConfigureAwait(false))
                    {
                        wasConnected = true;
                        _isConnected = !stop.IsCancellationRequested;
                        if (failing)
                        {
                            failing = false;
                            Log.Info(Source, "Listening for updates again");
                        }
                        await ReceiveAsync(socket, () => retry = _firstRetry, stop).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    reason = ex.GetBaseException().Message;
                }
                if (stop.IsCancellationRequested)
                {
                    return; // A newer run may already own IsConnected.
                }
                _isConnected = false;
                // A dropped connection is routine; only a service that can't be reached is worth a line, once.
                if (!wasConnected && !failing)
                {
                    failing = true;
                    Log.Warn(Source, "Can't listen for updates; checking every few minutes instead: " + reason);
                }
                try
                {
                    // Spread out, so that apps disconnected together do not all come back at the same moment.
                    await Task.Delay(TimeSpan.FromTicks((long)(retry.Ticks * (0.5 + _random.NextDouble()))), stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                retry = TimeSpan.FromTicks(Math.Min(retry.Ticks * 2, LongestRetry.Ticks));
            }
        }

        private async Task<ClientWebSocket> ConnectAsync(CancellationToken stop)
        {
            var http = new UriBuilder(_endpoint) { Scheme = _endpoint.Scheme == "wss" ? Uri.UriSchemeHttps : Uri.UriSchemeHttp }.Uri;
            var socket = new ClientWebSocket();
            try
            {
                socket.Options.KeepAliveInterval = KeepAlive;
                using (var limit = CancellationTokenSource.CreateLinkedTokenSource(stop))
                {
                    limit.CancelAfter(ConnectTimeout);
                    await _route.PrepareAsync(http).ConfigureAwait(false);
                    await socket.ConnectAsync(_endpoint, limit.Token).ConfigureAwait(false);
                }
                return socket;
            }
            catch (Exception ex)
            {
                if (!(ex.GetBaseException() is WebException { Response: not null }))
                {
                    _route.Forget(http); // No answer at all: the route may be what failed.
                }
                socket.Dispose();
                throw;
            }
        }

        /// <param name="heard">Called for every message: a connection that delivers is a good one.</param>
        private async Task ReceiveAsync(ClientWebSocket socket, Action heard, CancellationToken stop)
        {
            var buffer = new ArraySegment<byte>(new byte[256]); // longer than any message the app knows
            bool whole = true;
            while (true)
            {
                WebSocketReceiveResult received = await socket.ReceiveAsync(buffer, stop).ConfigureAwait(false);
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }
                bool first = whole;
                whole = received.EndOfMessage;
                if (!first || !whole || received.MessageType != WebSocketMessageType.Text)
                {
                    continue;
                }
                heard();
                Match match = CatalogMessage.Match(Encoding.UTF8.GetString(buffer.Array, 0, received.Count));
                if (match.Success)
                {
                    _catalogChanged(match.Groups[1].Value);
                }
            }
        }
    }
}
