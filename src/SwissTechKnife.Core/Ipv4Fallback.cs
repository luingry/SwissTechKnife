using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace SwissTechKnife.Core
{
    /// <summary>
    /// Keeps requests working when a host publishes IPv6 addresses that this network can't reach. .NET Framework tries
    /// the addresses one after the other and waits about 20 s on each, so four dead IPv6 addresses use up the whole
    /// request timeout before IPv4 gets a turn. Before the first request to a host, both families are tried side by
    /// side; when IPv4 answers and IPv6 does not, connections to that host skip IPv6.
    /// </summary>
    /// <remarks>Covers the requested host, not the hosts it redirects to.</remarks>
    internal sealed class Ipv4Fallback : DelegatingHandler
    {
        private const string Source = "Network";
        /// <summary>How long IPv6 may take before IPv4 is accepted in its place.</summary>
        private static readonly TimeSpan Ipv6HeadStart = TimeSpan.FromSeconds(1);
        /// <summary>Long enough for a lost packet to be sent again.</summary>
        private static readonly TimeSpan ProbeLimit = TimeSpan.FromSeconds(8);
        /// <summary>The network can change while the app runs (another Wi-Fi, a VPN), so the answer expires.</summary>
        private static readonly TimeSpan ProbeLifetime = TimeSpan.FromMinutes(10);
        private readonly Dictionary<string, Probe> _probes = new Dictionary<string, Probe>(StringComparer.OrdinalIgnoreCase);

        public Ipv4Fallback(HttpMessageHandler inner) : base(inner)
        {
        }

        /// <summary>Only for <see cref="PrepareAsync"/>: connections made without an HttpClient (WebSockets).</summary>
        public Ipv4Fallback()
        {
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri;
            if (uri.HostNameType == UriHostNameType.Dns)
            {
                // Off the caller's thread: name resolution and proxy detection can block.
                await Task.Run(() => PrepareAsync(uri), cancellationToken).ConfigureAwait(false);
            }
            try
            {
                return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // The route may be what failed: the next attempt looks again instead of repeating it.
                Forget(uri);
                throw;
            }
        }

        /// <summary>Picks the route for the next connection to this http(s) address.</summary>
        internal async Task PrepareAsync(Uri uri)
        {
            ServicePoint servicePoint = ServicePointManager.FindServicePoint(uri);
            if (!string.Equals(servicePoint.Address.Host, uri.Host, StringComparison.OrdinalIgnoreCase))
            {
                return; // Through a proxy: the proxy picks the route.
            }
            bool skipIpv6 = await ProbeAsync(uri).ConfigureAwait(false);
            // Set on every request: idle service points are discarded and come back without it.
            servicePoint.BindIPEndPointDelegate = skipIpv6 ? SkipIpv6 : (BindIPEndPoint)null;
        }

        private Task<bool> ProbeAsync(Uri uri)
        {
            string key = Key(uri);
            lock (_probes)
            {
                if (!_probes.TryGetValue(key, out Probe probe) || DateTime.UtcNow >= probe.ExpiresUtc)
                {
                    probe = new Probe { ExpiresUtc = DateTime.UtcNow + ProbeLifetime, OnlyIpv4 = ProbeHostAsync(uri.Host, uri.Port) };
                    _probes[key] = probe;
                }
                return probe.OnlyIpv4;
            }
        }

        internal void Forget(Uri uri)
        {
            lock (_probes)
            {
                _probes.Remove(Key(uri));
            }
        }

        /// <summary>Whether the answer for this host is being reused (tests).</summary>
        internal bool Remembers(Uri uri)
        {
            lock (_probes)
            {
                return _probes.ContainsKey(Key(uri));
            }
        }

        private static string Key(Uri uri) => uri.Host + ":" + uri.Port;

        private static async Task<bool> ProbeHostAsync(string host, int port)
        {
            try
            {
                IPAddress[] addresses = await Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
                bool onlyIpv4 = await OnlyIpv4AnswersAsync(addresses, address => AnswersAsync(address, port), Ipv6HeadStart).ConfigureAwait(false);
                if (onlyIpv4)
                {
                    Log.Info(Source, host + " does not answer over IPv6: using IPv4");
                }
                return onlyIpv4;
            }
            catch (Exception ex) when (ex is SocketException || ex is ArgumentException)
            {
                return false; // The request itself reports the failure.
            }
        }

        /// <summary>
        /// True when there are addresses of both families and IPv4 is the first to accept a connection, with IPv6
        /// given a head start. A slow IPv4 answer still counts: it only has to come before IPv6's.
        /// </summary>
        internal static async Task<bool> OnlyIpv4AnswersAsync(IPAddress[] addresses, Func<IPAddress, Task<bool>> answers, TimeSpan ipv6HeadStart)
        {
            IPAddress six = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetworkV6);
            IPAddress four = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            if (six == null || four == null)
            {
                return false;
            }
            Task<bool> fourAnswers = answers(four);
            Task<bool> sixAnswers = answers(six);
            await Task.WhenAny(sixAnswers, Task.Delay(ipv6HeadStart)).ConfigureAwait(false);
            if (!sixAnswers.IsCompleted)
            {
                await Task.WhenAny(sixAnswers, fourAnswers).ConfigureAwait(false);
            }
            if (sixAnswers.IsCompleted && await sixAnswers.ConfigureAwait(false))
            {
                return false;
            }
            // IPv6 failed or is still silent. If IPv4 gave up first, IPv6 is the only one left to hope for.
            return await fourAnswers.ConfigureAwait(false);
        }

        private static async Task<bool> AnswersAsync(IPAddress address, int port)
        {
            try
            {
                using (var client = new TcpClient(address.AddressFamily))
                {
                    Task connect = client.ConnectAsync(address, port);
                    // Closing the socket fails a pending connect; nobody awaits it by then.
                    _ = connect.ContinueWith(t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                    await Task.WhenAny(connect, Task.Delay(ProbeLimit)).ConfigureAwait(false);
                    return connect.Status == TaskStatus.RanToCompletion;
                }
            }
            catch (SocketException)
            {
                return false; // This address family is not available here.
            }
        }

        /// <summary>Throwing makes the connection move on to the host's next address.</summary>
        private static IPEndPoint SkipIpv6(ServicePoint servicePoint, IPEndPoint remote, int retryCount)
        {
            if (remote.AddressFamily == AddressFamily.InterNetworkV6)
            {
                throw new InvalidOperationException("IPv6 skipped: the host does not answer over it.");
            }
            return null;
        }

        private sealed class Probe
        {
            public DateTime ExpiresUtc;
            public Task<bool> OnlyIpv4;
        }
    }
}
