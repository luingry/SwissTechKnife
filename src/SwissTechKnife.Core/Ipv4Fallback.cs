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
    /// side; when only IPv4 answers, connections to that host skip IPv6.
    /// </summary>
    /// <remarks>Covers the requested host, not the hosts it redirects to.</remarks>
    internal sealed class Ipv4Fallback : DelegatingHandler
    {
        private const string Source = "Network";
        private static readonly TimeSpan ProbeWait = TimeSpan.FromSeconds(1);
        /// <summary>The network can change while the app runs (another Wi-Fi, a VPN), so the answer expires.</summary>
        private static readonly TimeSpan ProbeLifetime = TimeSpan.FromMinutes(10);
        private readonly Dictionary<string, Probe> _probes = new Dictionary<string, Probe>(StringComparer.OrdinalIgnoreCase);

        public Ipv4Fallback(HttpMessageHandler inner) : base(inner)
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
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        private async Task PrepareAsync(Uri uri)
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
            string key = uri.Host + ":" + uri.Port;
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

        private static async Task<bool> ProbeHostAsync(string host, int port)
        {
            try
            {
                IPAddress[] addresses = await Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
                bool onlyIpv4 = await OnlyIpv4AnswersAsync(addresses, port).ConfigureAwait(false);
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

        /// <summary>True when there are addresses of both families and only the IPv4 one accepts a connection.</summary>
        internal static async Task<bool> OnlyIpv4AnswersAsync(IPAddress[] addresses, int port)
        {
            IPAddress six = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetworkV6);
            IPAddress four = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            if (six == null || four == null)
            {
                return false;
            }
            Task<bool> fourAnswers = AnswersAsync(four, port);
            return !await AnswersAsync(six, port).ConfigureAwait(false) && await fourAnswers.ConfigureAwait(false);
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
                    await Task.WhenAny(connect, Task.Delay(ProbeWait)).ConfigureAwait(false);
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
