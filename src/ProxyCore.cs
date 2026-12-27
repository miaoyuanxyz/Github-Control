using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GitHubProxy
{
    public static class GitHubHosts
    {
        // Sent to the local proxy only by the watchdog/self-tests. It never reaches the network.
        public const string HttpProxyHost = "github-control.invalid";
        public const string HealthPath = "/__health";
        public const string PacPath = "/github-control.pac";

        public static readonly string[] Suffixes = new string[]
        {
            "github.com", "githubusercontent.com", "githubassets.com", "github.io", "github.dev",
            "github.blog", "githubapp.com", "githubcopilot.com", "githubstatus.com", "ghcr.io", "git.io"
        };

        public static bool IsGitHubHost(string host)
        {
            if (string.IsNullOrEmpty(host)) return false;
            host = host.Trim().TrimEnd('.').ToLowerInvariant();
            foreach (string suffix in Suffixes)
            {
                if (host == suffix || host.EndsWith("." + suffix, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        // Only GitHub hosts use the local proxy; all other hosts return DIRECT.
        // The trailing DIRECT is a browser fallback when the local proxy is unavailable.
        public static string BuildPac(int proxyPort)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("function FindProxyForURL(url, host) {");
            sb.AppendLine("  var d = String(host).toLowerCase().replace(/\\.$/, \"\");");
            sb.Append("  var domains = [");
            for (int i = 0; i < Suffixes.Length; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append("\"").Append(Suffixes[i]).Append("\"");
            }
            sb.AppendLine("];");
            sb.AppendLine("  for (var i = 0; i < domains.length; i++) {");
            sb.AppendLine("    var s = domains[i];");
            sb.AppendLine("    if (d === s || d.substring(d.length - s.length - 1) === \".\" + s) {");
            sb.AppendLine("      return \"PROXY 127.0.0.1:" + proxyPort.ToString(CultureInfo.InvariantCulture) + "; DIRECT\";");
            sb.AppendLine("    }");
            sb.AppendLine("  }");
            sb.AppendLine("  return \"DIRECT\";");
            sb.AppendLine("}");
            return sb.ToString();
        }
    }

    public sealed class ProxyOptions
    {
        public int HttpPort = 18086;
        public int SocksPort = 8086;
        public int MaxConnections = 256;
        public int MaxHeaderBytes = 65536;
        public int HeaderTimeoutMs = 10000;
        public int ClientIoTimeoutMs = 10000;
        public int ConnectBudgetMs = 12000;
        public int ConnectAttemptTimeoutMs = 5000;
        public int DirectConnectBudgetMs = 8000;
        public int MaxAttempts = 3;
        public int RetryBaseDelayMs = 250;
        public int RetryMaxDelayMs = 1000;
        public int IdleTimeoutMs = 120000;
        public int HalfCloseGraceMs = 10000;
        public int BufferSize = 16384;
        public Func<string, bool> RouteOverride;

        public bool IsViaWarp(string host)
        {
            return RouteOverride != null ? RouteOverride(host) : GitHubHosts.IsGitHubHost(host);
        }

        public int RetryDelayMs(int failedAttempt)
        {
            int shift = Math.Max(0, Math.Min(failedAttempt - 1, 10));
            long delay = (long)RetryBaseDelayMs * (1L << shift);
            return (int)Math.Min(delay, (long)RetryMaxDelayMs);
        }
    }

    public sealed class BufferPool
    {
        readonly ConcurrentBag<byte[]> buffers = new ConcurrentBag<byte[]>();
        readonly int bufferSize;
        readonly int maxRetained;
        int retained;
        long rented;
        long reused;

        public BufferPool(int bufferSize, int maxRetained)
        {
            this.bufferSize = bufferSize;
            this.maxRetained = Math.Max(1, maxRetained);
        }

        public int BufferSize { get { return bufferSize; } }
        public long RentedCount { get { return Interlocked.Read(ref rented); } }
        public long ReusedCount { get { return Interlocked.Read(ref reused); } }
        public int RetainedCount { get { return Thread.VolatileRead(ref retained); } }

        public byte[] Rent()
        {
            Interlocked.Increment(ref rented);
            byte[] buffer;
            if (buffers.TryTake(out buffer))
            {
                Interlocked.Decrement(ref retained);
                Interlocked.Increment(ref reused);
                return buffer;
            }
            return new byte[bufferSize];
        }

        public void Return(byte[] buffer)
        {
            if (buffer == null || buffer.Length != bufferSize) return;
            Array.Clear(buffer, 0, buffer.Length);
            if (Thread.VolatileRead(ref retained) >= maxRetained) return;
            buffers.Add(buffer);
            Interlocked.Increment(ref retained);
        }
    }

    // Bounded restart token bucket: exponential cooldown, a rolling-window attempt cap,
    // and a long pause instead of an endless tight restart loop.
    public sealed class RestartPolicy
    {
        readonly Queue<DateTime> history = new Queue<DateTime>();
        readonly int maxRestarts;
        readonly long windowMs;
        readonly long baseCooldownMs;
        readonly long maxCooldownMs;
        readonly long pauseMs;
        DateTime lastRestartUtc = DateTime.MinValue;
        DateTime pauseUntilUtc = DateTime.MinValue;
        int consecutive;

        public RestartPolicy(TimeSpan window, int maxRestarts, TimeSpan baseCooldown, TimeSpan maxCooldown, TimeSpan pause)
        {
            this.maxRestarts = Math.Max(1, maxRestarts);
            this.windowMs = (long)window.TotalMilliseconds;
            this.baseCooldownMs = (long)baseCooldown.TotalMilliseconds;
            this.maxCooldownMs = (long)maxCooldown.TotalMilliseconds;
            this.pauseMs = (long)pause.TotalMilliseconds;
        }

        public bool TryTake(DateTime utcNow, out int waitMs)
        {
            waitMs = 0;
            if (pauseUntilUtc != DateTime.MinValue)
            {
                if (utcNow < pauseUntilUtc)
                {
                    waitMs = (int)Math.Min(int.MaxValue, (pauseUntilUtc - utcNow).TotalMilliseconds);
                    return false;
                }
                pauseUntilUtc = DateTime.MinValue;
                history.Clear();
                consecutive = 0;
            }

            while (history.Count > 0 && (utcNow - history.Peek()).TotalMilliseconds > windowMs) history.Dequeue();
            if (history.Count == 0) consecutive = 0;

            if (history.Count >= maxRestarts)
            {
                pauseUntilUtc = utcNow.AddMilliseconds(pauseMs);
                history.Clear();
                consecutive = 0;
                waitMs = (int)Math.Min(int.MaxValue, pauseMs);
                return false;
            }

            if (lastRestartUtc != DateTime.MinValue)
            {
                int shift = Math.Min(Math.Max(0, consecutive - 1), 10);
                long cooldown = Math.Min(baseCooldownMs * (1L << shift), maxCooldownMs);
                DateTime earliest = lastRestartUtc.AddMilliseconds(cooldown);
                if (utcNow < earliest)
                {
                    waitMs = (int)Math.Min(int.MaxValue, (earliest - utcNow).TotalMilliseconds);
                    return false;
                }
            }

            history.Enqueue(utcNow);
            lastRestartUtc = utcNow;
            consecutive++;
            return true;
        }
    }

    public sealed class TunnelException : Exception
    {
        public readonly string Category;
        public readonly string Phase;

        public TunnelException(string category, string phase, string message, Exception inner)
            : base(message, inner)
        {
            Category = category;
            Phase = phase;
        }
    }

    public sealed class ConnectFailure : Exception
    {
        public readonly string Category;
        public readonly string Phase;
        public readonly int Attempts;
        public readonly long ElapsedMs;

        public ConnectFailure(string category, string phase, string message, Exception inner, int attempts, long elapsedMs)
            : base(message, inner)
        {
            Category = category;
            Phase = phase;
            Attempts = attempts;
            ElapsedMs = elapsedMs;
        }
    }

    public sealed class SocksConnectResult
    {
        public TcpClient Client;
        public long SocksTcpMs;
        public long SocksHandshakeMs;
    }

    public sealed class ConnectResult
    {
        public TcpClient Client;
        public string Route;
        public long DnsMs;
        public long TcpMs;
        public long SocksMs;
        public long TotalMs;
        public int Attempts;
    }

    public static class SocksTransport
    {
        public static async Task<SocksConnectResult> ConnectAsync(string host, int port, int socksPort, int timeoutMs, CancellationToken token)
        {
            if (string.IsNullOrEmpty(host)) throw new TunnelException("invalid_host", "socks_request", "empty host", null);
            if (port < 1 || port > 65535) throw new TunnelException("invalid_port", "socks_request", "bad port", null);
            byte[] hostBytes = Encoding.ASCII.GetBytes(host);
            if (hostBytes.Length == 0 || hostBytes.Length > 255)
                throw new TunnelException("invalid_host", "socks_request", "host name length is invalid for SOCKS5", null);

            TcpClient client = new TcpClient();
            NetUtil.MakeNonInheritable(client.Client);
            Stopwatch total = Stopwatch.StartNew();
            string phase = "socks_tcp";
            using (CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                cts.CancelAfter(Math.Max(1, timeoutMs));
                CancellationTokenRegistration reg = cts.Token.Register(delegate
                {
                    try { client.Close(); } catch { }
                });
                try
                {
                    await client.ConnectAsync(IPAddress.Loopback, socksPort);
                    long tcpMs = total.ElapsedMilliseconds;
                    client.NoDelay = true;
                    NetworkStream ns = client.GetStream();

                    phase = "socks_greeting";
                    byte[] greeting = new byte[] { 5, 1, 0 };
                    await ns.WriteAsync(greeting, 0, greeting.Length, cts.Token);
                    byte[] hello = await ReadExactAsync(ns, 2, cts.Token);
                    if (hello[0] != 5 || hello[1] != 0)
                        throw new TunnelException("socks_auth", phase, "SOCKS5 authentication method rejected", null);

                    phase = "socks_connect";
                    byte[] request = new byte[7 + hostBytes.Length];
                    request[0] = 5;
                    request[1] = 1;
                    request[2] = 0;
                    request[3] = 3;
                    request[4] = (byte)hostBytes.Length;
                    Buffer.BlockCopy(hostBytes, 0, request, 5, hostBytes.Length);
                    request[5 + hostBytes.Length] = (byte)(port >> 8);
                    request[6 + hostBytes.Length] = (byte)(port & 0xff);
                    await ns.WriteAsync(request, 0, request.Length, cts.Token);

                    byte[] reply = await ReadExactAsync(ns, 4, cts.Token);
                    if (reply[0] != 5) throw new TunnelException("socks_protocol", phase, "invalid SOCKS5 reply version", null);
                    if (reply[1] != 0) throw new TunnelException("socks_reply_" + reply[1], phase, "SOCKS5 connect rejected rep=" + reply[1], null);
                    int skip;
                    if (reply[3] == 1) skip = 6;
                    else if (reply[3] == 4) skip = 18;
                    else if (reply[3] == 3)
                    {
                        byte[] len = await ReadExactAsync(ns, 1, cts.Token);
                        skip = len[0] + 2;
                    }
                    else throw new TunnelException("socks_protocol", phase, "invalid SOCKS5 address type", null);
                    if (skip > 0) await ReadExactAsync(ns, skip, cts.Token);

                    SocksConnectResult result = new SocksConnectResult();
                    result.Client = client;
                    result.SocksTcpMs = tcpMs;
                    result.SocksHandshakeMs = total.ElapsedMilliseconds - tcpMs;
                    reg.Dispose();
                    return result;
                }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested) throw new OperationCanceledException(token);
                    bool timedOut = cts.IsCancellationRequested;
                    try { reg.Dispose(); } catch { }
                    try { client.Close(); } catch { }
                    if (ex is TunnelException) throw;
                    if (ex is OperationCanceledException || ex is TimeoutException || timedOut)
                        throw new TunnelException("timeout", phase, "SOCKS5 timeout during " + phase, ex);
                    SocketException se = ex as SocketException;
                    if (se != null)
                        throw new TunnelException("socket_" + se.SocketErrorCode.ToString().ToLowerInvariant(), phase, "SOCKS5 socket error: " + se.Message, ex);
                    IOException ioe = ex as IOException;
                    if (ioe != null)
                        throw new TunnelException("io", phase, "SOCKS5 I/O error: " + ioe.Message, ex);
                    ObjectDisposedException ode = ex as ObjectDisposedException;
                    if (ode != null)
                        throw new TunnelException("timeout", phase, "SOCKS5 connection closed during " + phase, ex);
                    throw new TunnelException("unexpected", phase, ex.Message, ex);
                }
            }
        }

        static async Task<byte[]> ReadExactAsync(NetworkStream ns, int count, CancellationToken token)
        {
            byte[] buffer = new byte[count];
            int got = 0;
            while (got < count)
            {
                int n = await ns.ReadAsync(buffer, got, count - got, token);
                if (n <= 0) throw new IOException("unexpected eof during SOCKS5 handshake");
                got += n;
            }
            return buffer;
        }
    }

    public sealed class ProxyServer
    {
        readonly ProxyOptions options;
        readonly BufferPool pool;
        readonly SemaphoreSlim slots;
        readonly ConcurrentDictionary<long, TcpClient> activeClients = new ConcurrentDictionary<long, TcpClient>();
        readonly ConcurrentDictionary<string, int> failureCategories = new ConcurrentDictionary<string, int>();
        TcpListener listener;
        CancellationTokenSource lifetime;
        Task acceptTask;
        long nextConnectionId;
        int active;
        long totalConnections;
        long succeeded;
        long failed;
        long rejected;
        long warpSucceeded;
        long directSucceeded;
        long bytesRelayed;
        int port;

        public ProxyServer(ProxyOptions options)
        {
            this.options = options ?? new ProxyOptions();
            pool = new BufferPool(this.options.BufferSize, Math.Max(32, this.options.MaxConnections * 3));
            slots = new SemaphoreSlim(this.options.MaxConnections, this.options.MaxConnections);
        }

        public int Port { get { return port; } }
        public int ActiveConnections { get { return Thread.VolatileRead(ref active); } }
        public long TotalConnections { get { return Interlocked.Read(ref totalConnections); } }
        public long Succeeded { get { return Interlocked.Read(ref succeeded); } }
        public long Failed { get { return Interlocked.Read(ref failed); } }
        public long Rejected { get { return Interlocked.Read(ref rejected); } }
        public long WarpSucceeded { get { return Interlocked.Read(ref warpSucceeded); } }
        public long DirectSucceeded { get { return Interlocked.Read(ref directSucceeded); } }
        public long BytesRelayed { get { return Interlocked.Read(ref bytesRelayed); } }
        public BufferPool Buffers { get { return pool; } }

        public void Start()
        {
            if (listener != null) throw new InvalidOperationException("proxy already started");
            lifetime = new CancellationTokenSource();
            listener = new TcpListener(IPAddress.Loopback, options.HttpPort);
            NetUtil.MakeNonInheritable(listener.Server);
            listener.Start(512);
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
            acceptTask = Task.Run(new Func<Task>(AcceptLoopAsync));
        }

        public void Stop()
        {
            if (listener == null) return;
            try { lifetime.Cancel(); } catch { }
            try { listener.Stop(); } catch { }
            foreach (KeyValuePair<long, TcpClient> pair in activeClients)
            {
                try { pair.Value.Close(); } catch { }
            }
            try { if (acceptTask != null) acceptTask.Wait(3000); } catch { }
            listener = null;
        }

        async Task AcceptLoopAsync()
        {
            CancellationToken token = lifetime.Token;
            while (!token.IsCancellationRequested)
            {
                TcpClient client = null;
                bool retryDelay = false;
                try
                {
                    client = await listener.AcceptTcpClientAsync();
                }
                catch (ObjectDisposedException) { break; }
                catch (SocketException)
                {
                    if (token.IsCancellationRequested) break;
                    retryDelay = true;
                }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested) break;
                    AppLog.Warn("event=proxy_accept_error error=" + ex.Message);
                    retryDelay = true;
                }
                if (retryDelay)
                {
                    try { await Task.Delay(50, token); } catch (OperationCanceledException) { break; }
                    continue;
                }
                if (client == null) continue;
                NetUtil.MakeNonInheritable(client.Client);

                long id = Interlocked.Increment(ref nextConnectionId);
                activeClients[id] = client;
                Task handler = HandleConnectionAsync(client, id, token);
                Task ignored = handler.ContinueWith(delegate(Task t)
                {
                    // HandleConnectionAsync catches its own errors; observe anything unexpected.
                    if (t.Exception != null) { }
                }, TaskContinuationOptions.OnlyOnFaulted);
            }
        }

        async Task HandleConnectionAsync(TcpClient client, long id, CancellationToken serverToken)
        {
            NetworkStream clientStream = null;
            TcpClient upstream = null;
            bool hasSlot = false;
            Interlocked.Increment(ref totalConnections);
            try
            {
                string errorStatus = null;
                try
                {
                    client.NoDelay = true;
                    clientStream = client.GetStream();
                    HeaderResult header = await ReadHeaderAsync(clientStream, client, serverToken);
                    if (header == null) return;

                    string[] lines = header.Text.Split(new string[] { "\r\n" }, StringSplitOptions.None);
                    if (lines.Length == 0) { errorStatus = "400 Bad Request"; }
                    else
                    {
                        string[] parts = lines[0].Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length != 3) { errorStatus = "400 Bad Request"; }
                        else
                        {
                            string method = parts[0].ToUpperInvariant();
                            string target = parts[1];

                            bool isPacRequest = false;
                            if (method == "GET" || method == "HEAD")
                            {
                                if (target == GitHubHosts.PacPath) isPacRequest = true;
                                else
                                {
                                    Uri pacUri;
                                    if (Uri.TryCreate(target, UriKind.Absolute, out pacUri) && pacUri.IsLoopback && pacUri.AbsolutePath == GitHubHosts.PacPath)
                                        isPacRequest = true;
                                }
                            }

                            if (isPacRequest)
                            {
                                await SendPacAsync(client, method == "HEAD", serverToken);
                            }
                            else if (method == "CONNECT")
                            {
                                string host;
                                int targetPort;
                                if (!SplitHostPort(target, 443, out host, out targetPort))
                                {
                                    errorStatus = "400 Bad Request";
                                }
                                else if (!TryAcquireSlot(ref hasSlot)) { errorStatus = "503 Service Unavailable"; }
                                else
                                {
                                    bool viaWarp = options.IsViaWarp(host);
                                    AppLog.Debug(string.Format(CultureInfo.InvariantCulture, "event=request method=CONNECT host={0} port={1} route={2}", host, targetPort, viaWarp ? "warp" : "direct"));
                                    ConnectResult result = await ConnectUpstreamAsync(host, targetPort, viaWarp, serverToken);
                                    upstream = result.Client;
                                    byte[] established = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\nProxy-Agent: GitHub-Control\r\n\r\n");
                                    await WriteWithTimeoutAsync(clientStream, established, client, serverToken);
                                    LogConnectSuccess(host, targetPort, viaWarp, result);
                                    await RelayAsync(client, clientStream, upstream, upstream.GetStream(), header.Leftover, serverToken);
                                    Interlocked.Increment(ref succeeded);
                                }
                            }
                            else
                            {
                                Uri uri;
                                if (!Uri.TryCreate(target, UriKind.Absolute, out uri) || !string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase))
                                {
                                    errorStatus = "400 Bad Request";
                                }
                                else if (string.Equals(uri.Host, GitHubHosts.HttpProxyHost, StringComparison.OrdinalIgnoreCase) && uri.AbsolutePath == GitHubHosts.HealthPath)
                                {
                                    await SendHealthAsync(client, serverToken);
                                }
                                else if (!TryAcquireSlot(ref hasSlot)) { errorStatus = "503 Service Unavailable"; }
                                else
                                {
                                    string directHost = uri.Host;
                                    int directPort = uri.Port;
                                    bool directViaWarp = options.IsViaWarp(directHost);
                                    AppLog.Debug(string.Format(CultureInfo.InvariantCulture, "event=request method={0} host={1} port={2} route={3}", method, directHost, directPort, directViaWarp ? "warp" : "direct"));

                                    ConnectResult directResult = await ConnectUpstreamAsync(directHost, directPort, directViaWarp, serverToken);
                                    upstream = directResult.Client;
                                    StringBuilder request = new StringBuilder();
                                    request.Append(method).Append(' ').Append(uri.PathAndQuery).Append(' ').Append(parts[2]).Append("\r\n");
                                    for (int i = 1; i < lines.Length; i++)
                                    {
                                        if (lines[i].Length == 0) continue;
                                        string lower = lines[i].ToLowerInvariant();
                                        if (lower.StartsWith("proxy-connection:") || lower.StartsWith("proxy-authorization:")) continue;
                                        request.Append(lines[i]).Append("\r\n");
                                    }
                                    request.Append("\r\n");
                                    byte[] requestBytes = Encoding.ASCII.GetBytes(request.ToString());
                                    NetworkStream upstreamStream = upstream.GetStream();
                                    await WriteWithTimeoutAsync(upstreamStream, requestBytes, upstream, serverToken);
                                    if (header.Leftover != null && header.Leftover.Length > 0)
                                        await WriteWithTimeoutAsync(upstreamStream, header.Leftover, upstream, serverToken);
                                    LogConnectSuccess(directHost, directPort, directViaWarp, directResult);
                                    await RelayAsync(client, clientStream, upstream, upstreamStream, null, serverToken);
                                    Interlocked.Increment(ref succeeded);
                                }
                            }
                        }
                    }
                }
                catch (ConnectFailure failure)
                {
                    Interlocked.Increment(ref failed);
                    failureCategories.AddOrUpdate(failure.Category, 1, delegate(string key, int value) { return value + 1; });
                    AppLog.Warn(string.Format(CultureInfo.InvariantCulture,
                        "event=connect_failed id={0} category={1} phase={2} attempts={3} elapsed_ms={4} error={5}",
                        id, failure.Category, failure.Phase, failure.Attempts, failure.ElapsedMs, failure.Message));
                    errorStatus = failure.Category == "timeout" || failure.Category == "budget_exhausted" ? "504 Gateway Timeout" : "502 Bad Gateway";
                }
                catch (OperationCanceledException)
                {
                    // Manager is stopping; client connections are closed on purpose.
                }
                catch (TimeoutException ex)
                {
                    Interlocked.Increment(ref failed);
                    failureCategories.AddOrUpdate("timeout", 1, delegate(string key, int value) { return value + 1; });
                    AppLog.Warn(string.Format(CultureInfo.InvariantCulture, "event=client_error id={0} category=timeout error={1}", id, ex.Message));
                    errorStatus = "504 Gateway Timeout";
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failed);
                    failureCategories.AddOrUpdate("client_error", 1, delegate(string key, int value) { return value + 1; });
                    AppLog.Warn(string.Format(CultureInfo.InvariantCulture, "event=client_error id={0} error={1}", id, ex.Message));
                    errorStatus = "502 Bad Gateway";
                }
                if (errorStatus != null) await SendErrorAsync(client, errorStatus, serverToken);
            }
            finally
            {
                try { if (upstream != null) upstream.Close(); } catch { }
                try { client.Close(); } catch { }
                TcpClient ignored;
                activeClients.TryRemove(id, out ignored);
                if (hasSlot)
                {
                    Interlocked.Decrement(ref active);
                    try { slots.Release(); } catch { }
                }
            }
        }

        bool TryAcquireSlot(ref bool hasSlot)
        {
            if (!slots.Wait(0)) { Interlocked.Increment(ref rejected); return false; }
            hasSlot = true;
            Interlocked.Increment(ref active);
            return true;
        }

        void LogConnectSuccess(string host, int targetPort, bool viaWarp, ConnectResult r)
        {
            if (viaWarp) Interlocked.Increment(ref warpSucceeded); else Interlocked.Increment(ref directSucceeded);
            string line = string.Format(CultureInfo.InvariantCulture,
                "event=connect_ok route={0} host={1} port={2} dns_ms={3} tcp_ms={4} socks_ms={5} total_ms={6} attempts={7}",
                viaWarp ? "warp" : "direct", host, targetPort, r == null ? 0 : r.DnsMs, r == null ? 0 : r.TcpMs,
                r == null ? 0 : r.SocksMs, r == null ? 0 : r.TotalMs, r == null ? 1 : r.Attempts);
            if (viaWarp) AppLog.Info(line); else AppLog.Debug(line);
        }

        async Task<ConnectResult> ConnectUpstreamAsync(string host, int port, bool viaWarp, CancellationToken token)
        {
            if (!viaWarp) return await ConnectDirectAsync(host, port, token);

            Stopwatch total = Stopwatch.StartNew();
            ConnectFailure last = null;
            for (int attempt = 1; attempt <= options.MaxAttempts; attempt++)
            {
                int remaining = options.ConnectBudgetMs - (int)total.ElapsedMilliseconds;
                if (remaining <= 50)
                {
                    last = new ConnectFailure("budget_exhausted", "budget", "WARP connect budget exhausted", null, attempt - 1, total.ElapsedMilliseconds);
                    break;
                }
                int attemptTimeout = Math.Max(1, Math.Min(options.ConnectAttemptTimeoutMs, remaining));
                try
                {
                    SocksConnectResult socks = await SocksTransport.ConnectAsync(host, port, options.SocksPort, attemptTimeout, token);
                    ConnectResult result = new ConnectResult();
                    result.Client = socks.Client;
                    result.Route = "warp";
                    result.DnsMs = 0;
                    result.TcpMs = 0;
                    result.SocksMs = socks.SocksTcpMs + socks.SocksHandshakeMs;
                    result.TotalMs = total.ElapsedMilliseconds;
                    result.Attempts = attempt;
                    return result;
                }
                catch (OperationCanceledException) { throw; }
                catch (TunnelException ex)
                {
                    last = new ConnectFailure(ex.Category, ex.Phase, ex.Message, ex, attempt, total.ElapsedMilliseconds);
                    AppLog.Warn(string.Format(CultureInfo.InvariantCulture,
                        "event=connect_attempt_failed route=warp host={0} port={1} attempt={2}/{3} category={4} phase={5} elapsed_ms={6} error={7}",
                        host, port, attempt, options.MaxAttempts, ex.Category, ex.Phase, total.ElapsedMilliseconds, ex.Message));
                }
                catch (Exception ex)
                {
                    last = new ConnectFailure("unexpected", "socks", ex.Message, ex, attempt, total.ElapsedMilliseconds);
                    AppLog.Warn(string.Format(CultureInfo.InvariantCulture,
                        "event=connect_attempt_failed route=warp host={0} port={1} attempt={2}/{3} category=unexpected elapsed_ms={4} error={5}",
                        host, port, attempt, options.MaxAttempts, total.ElapsedMilliseconds, ex.Message));
                }

                if (attempt < options.MaxAttempts)
                {
                    int delay = options.RetryDelayMs(attempt);
                    remaining = options.ConnectBudgetMs - (int)total.ElapsedMilliseconds;
                    if (delay >= remaining) break;
                    try { await Task.Delay(delay, token); }
                    catch (OperationCanceledException) { throw; }
                }
            }
            if (last == null) last = new ConnectFailure("timeout", "budget", "WARP connect failed", null, 0, total.ElapsedMilliseconds);
            throw last;
        }

        async Task<ConnectResult> ConnectDirectAsync(string host, int port, CancellationToken token)
        {
            Stopwatch total = Stopwatch.StartNew();
            string phase = "dns";
            int attempts = 0;
            try
            {
                IPAddress[] addresses;
                Stopwatch dnsWatch = Stopwatch.StartNew();
                IPAddress literal;
                if (IPAddress.TryParse(host, out literal))
                {
                    addresses = new IPAddress[] { literal };
                }
                else
                {
                    Task<IPAddress[]> dnsTask = Dns.GetHostAddressesAsync(host);
                    int remainingDns = options.DirectConnectBudgetMs - (int)total.ElapsedMilliseconds;
                    if (remainingDns <= 0) throw new TimeoutException("dns timeout");
                    Task delay = Task.Delay(remainingDns, token);
                    Task finished = await Task.WhenAny(dnsTask, delay);
                    if (finished != dnsTask)
                    {
                        Task ignoredDns = dnsTask.ContinueWith(delegate(Task<IPAddress[]> t) { if (t.Exception != null) { } }, TaskContinuationOptions.OnlyOnFaulted);
                        token.ThrowIfCancellationRequested();
                        throw new TimeoutException("dns timeout");
                    }
                    addresses = await dnsTask;
                }
                long dnsMs = dnsWatch.ElapsedMilliseconds;
                phase = "tcp";
                Exception last = null;
                if (addresses == null || addresses.Length == 0) throw new IOException("no address for " + host);
                foreach (IPAddress address in addresses)
                {
                    int remaining = options.DirectConnectBudgetMs - (int)total.ElapsedMilliseconds;
                    if (remaining <= 0) break;
                    attempts++;
                    int perAttempt = Math.Max(1, Math.Min(options.ConnectAttemptTimeoutMs, remaining));
                    TcpClient client = new TcpClient(address.AddressFamily);
                    NetUtil.MakeNonInheritable(client.Client);
                    Stopwatch tcpWatch = Stopwatch.StartNew();
                    using (CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        cts.CancelAfter(perAttempt);
                        bool success = false;
                        CancellationTokenRegistration reg = cts.Token.Register(delegate { try { client.Close(); } catch { } });
                        try
                        {
                            await client.ConnectAsync(address, port);
                            if (token.IsCancellationRequested) throw new OperationCanceledException(token);
                            client.NoDelay = true;
                            ConnectResult result = new ConnectResult();
                            result.Client = client;
                            result.Route = "direct";
                            result.DnsMs = dnsMs;
                            result.TcpMs = tcpWatch.ElapsedMilliseconds;
                            result.SocksMs = 0;
                            result.TotalMs = total.ElapsedMilliseconds;
                            result.Attempts = attempts;
                            success = true;
                            reg.Dispose();
                            return result;
                        }
                        catch (OperationCanceledException) { if (token.IsCancellationRequested) throw; }
                        catch (Exception ex) { last = cts.IsCancellationRequested ? new TimeoutException("connect timeout") : ex; }
                        finally
                        {
                            if (!success) { try { reg.Dispose(); } catch { } try { client.Close(); } catch { } }
                        }
                    }
                }
                throw (last ?? new TimeoutException("connect budget exhausted"));
            }
            catch (OperationCanceledException) { throw; }
            catch (ConnectFailure) { throw; }
            catch (Exception ex)
            {
                string category;
                if (ex is TimeoutException) category = "timeout";
                else
                {
                    SocketException se = ex as SocketException;
                    if (se != null) category = "socket_" + se.SocketErrorCode.ToString().ToLowerInvariant();
                    else if (ex is IOException) category = "io";
                    else category = "unexpected";
                }
                throw new ConnectFailure(category, phase, ex.Message, ex, Math.Max(1, attempts), total.ElapsedMilliseconds);
            }
        }

        sealed class HeaderResult
        {
            public string Text;
            public byte[] Leftover;
        }

        async Task<HeaderResult> ReadHeaderAsync(NetworkStream stream, TcpClient client, CancellationToken serverToken)
        {
            byte[] buffer = pool.Rent();
            MemoryStream collected = new MemoryStream();
            byte[] end = new byte[] { 13, 10, 13, 10 };
            int matched = 0;
            using (CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(serverToken))
            {
                cts.CancelAfter(options.HeaderTimeoutMs);
                CancellationTokenRegistration reg = cts.Token.Register(delegate { try { client.Close(); } catch { } });
                try
                {
                    while (collected.Length < options.MaxHeaderBytes)
                    {
                        int n = await stream.ReadAsync(buffer, 0, buffer.Length, cts.Token);
                        if (n <= 0)
                        {
                            if (collected.Length == 0) return null;
                            throw new IOException("connection closed before request headers completed");
                        }
                        for (int i = 0; i < n; i++)
                        {
                            byte b = buffer[i];
                            collected.WriteByte(b);
                            if (b == end[matched]) matched++;
                            else matched = b == end[0] ? 1 : 0;
                            if (matched == 4)
                            {
                                int leftoverCount = n - i - 1;
                                byte[] leftover = new byte[leftoverCount];
                                if (leftoverCount > 0) Buffer.BlockCopy(buffer, i + 1, leftover, 0, leftoverCount);
                                HeaderResult result = new HeaderResult();
                                result.Text = Encoding.ASCII.GetString(collected.ToArray(), 0, (int)collected.Length - 4);
                                result.Leftover = leftover;
                                return result;
                            }
                            if (collected.Length >= options.MaxHeaderBytes)
                                throw new IOException("request headers too large");
                        }
                    }
                    throw new IOException("request headers too large");
                }
                catch (OperationCanceledException)
                {
                    if (serverToken.IsCancellationRequested) throw;
                    throw new TimeoutException("request header timeout");
                }
                catch (IOException)
                {
                    if (cts.IsCancellationRequested && !serverToken.IsCancellationRequested)
                        throw new TimeoutException("request header timeout");
                    throw;
                }
                finally
                {
                    reg.Dispose();
                    pool.Return(buffer);
                }
            }
        }

        async Task WriteWithTimeoutAsync(NetworkStream stream, byte[] data, TcpClient owner, CancellationToken token)
        {
            using (CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                cts.CancelAfter(options.ClientIoTimeoutMs);
                CancellationTokenRegistration reg = cts.Token.Register(delegate { try { owner.Close(); } catch { } });
                try
                {
                    await stream.WriteAsync(data, 0, data.Length, cts.Token);
                }
                catch (OperationCanceledException)
                {
                    if (token.IsCancellationRequested) throw;
                    throw new TimeoutException("write timeout");
                }
                catch (IOException)
                {
                    if (cts.IsCancellationRequested && !token.IsCancellationRequested) throw new TimeoutException("write timeout");
                    throw;
                }
                finally { reg.Dispose(); }
            }
        }

        async Task SendErrorAsync(TcpClient client, string status, CancellationToken token)
        {
            try
            {
                byte[] bytes = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                await WriteWithTimeoutAsync(client.GetStream(), bytes, client, token);
            }
            catch { }
        }

        async Task SendHealthAsync(TcpClient client, CancellationToken token)
        {
            try
            {
                byte[] body = Encoding.ASCII.GetBytes("ok");
                byte[] head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: " + body.Length + "\r\nConnection: close\r\n\r\n");
                using (CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    cts.CancelAfter(Math.Min(options.ClientIoTimeoutMs, 3000));
                    NetworkStream ns = client.GetStream();
                    await ns.WriteAsync(head, 0, head.Length, cts.Token);
                    await ns.WriteAsync(body, 0, body.Length, cts.Token);
                }
            }
            catch { }
        }

        async Task SendPacAsync(TcpClient client, bool headOnly, CancellationToken token)
        {
            try
            {
                byte[] body = Encoding.UTF8.GetBytes(GitHubHosts.BuildPac(port));
                string headText = "HTTP/1.1 200 OK\r\nContent-Type: application/x-ns-proxy-autoconfig\r\nContent-Length: "
                    + body.Length + "\r\nCache-Control: no-cache, no-store, must-revalidate\r\nConnection: close\r\n\r\n";
                byte[] head = Encoding.ASCII.GetBytes(headText);
                using (CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    cts.CancelAfter(Math.Min(options.ClientIoTimeoutMs, 3000));
                    NetworkStream ns = client.GetStream();
                    await ns.WriteAsync(head, 0, head.Length, cts.Token);
                    if (!headOnly) await ns.WriteAsync(body, 0, body.Length, cts.Token);
                }
                AppLog.Debug("event=pac_served port=" + port);
            }
            catch { }
        }

        async Task RelayAsync(TcpClient client, NetworkStream clientStream, TcpClient upstream, NetworkStream upstreamStream, byte[] initial, CancellationToken serverToken)
        {
            byte[] clientBuffer = null;
            byte[] upstreamBuffer = null;
            using (CancellationTokenSource idle = CancellationTokenSource.CreateLinkedTokenSource(serverToken))
            {
                idle.CancelAfter(options.IdleTimeoutMs);
                CancellationTokenRegistration reg = idle.Token.Register(delegate
                {
                    try { client.Close(); } catch { }
                    try { upstream.Close(); } catch { }
                });
                try
                {
                    if (initial != null && initial.Length > 0)
                    {
                        await WriteWithTimeoutAsync(upstreamStream, initial, upstream, idle.Token);
                        idle.CancelAfter(options.IdleTimeoutMs);
                    }
                    clientBuffer = pool.Rent();
                    upstreamBuffer = pool.Rent();
                    Task a = CopyDirectionAsync(clientStream, upstreamStream, upstream.Client, clientBuffer, idle);
                    Task b = CopyDirectionAsync(upstreamStream, clientStream, client.Client, upstreamBuffer, idle);
                    // Start the half-close grace only after one side has actually finished.
                    // Starting it at connect time would kill every long-lived tunnel/stream at
                    // HalfCloseGraceMs (WebSocket control links, SSE model responses, big downloads).
                    await Task.WhenAny(a, b);
                    Task all = Task.WhenAll(a, b);
                    Task grace = Task.Delay(options.HalfCloseGraceMs, serverToken);
                    Task finished = await Task.WhenAny(all, grace);
                    if (finished != all) idle.Cancel();
                    try { await all; } catch { }
                }
                finally
                {
                    reg.Dispose();
                    if (clientBuffer != null) pool.Return(clientBuffer);
                    if (upstreamBuffer != null) pool.Return(upstreamBuffer);
                }
            }
        }

        async Task CopyDirectionAsync(NetworkStream source, NetworkStream destination, Socket destinationSocket, byte[] buffer, CancellationTokenSource idle)
        {
            try
            {
                while (true)
                {
                    int n = await source.ReadAsync(buffer, 0, buffer.Length, idle.Token);
                    if (n <= 0) break;
                    idle.CancelAfter(options.IdleTimeoutMs);
                    await destination.WriteAsync(buffer, 0, n, idle.Token);
                    idle.CancelAfter(options.IdleTimeoutMs);
                    Interlocked.Add(ref bytesRelayed, n);
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex) { AppLog.Debug("event=relay_copy_error error=" + ex.Message); }
            finally
            {
                try { destinationSocket.Shutdown(SocketShutdown.Send); } catch { }
            }
        }

        public string GetFailureSummary()
        {
            if (failureCategories.IsEmpty) return "none";
            List<string> parts = new List<string>();
            foreach (KeyValuePair<string, int> pair in failureCategories) parts.Add(pair.Key + "=" + pair.Value);
            parts.Sort(StringComparer.Ordinal);
            return string.Join(",", parts.ToArray());
        }

        static bool SplitHostPort(string value, int defaultPort, out string host, out int port)
        {
            host = null;
            port = defaultPort;
            if (string.IsNullOrEmpty(value)) return false;
            if (value.StartsWith("["))
            {
                int end = value.IndexOf(']');
                if (end < 0) return false;
                host = value.Substring(1, end - 1);
                if (value.Length > end + 1 && value[end + 1] == ':')
                {
                    if (!int.TryParse(value.Substring(end + 2), NumberStyles.None, CultureInfo.InvariantCulture, out port)) return false;
                }
                return host.Length > 0 && port >= 1 && port <= 65535;
            }
            int colon = value.LastIndexOf(':');
            if (colon > 0)
            {
                host = value.Substring(0, colon);
                if (!int.TryParse(value.Substring(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out port)) return false;
            }
            else
            {
                host = value;
            }
            return host.Length > 0 && port >= 1 && port <= 65535;
        }
    }

    public sealed class ProbeResult
    {
        public bool Ok;
        public string Category;
        public string Detail;
        public long TotalMs;
        public long SocksMs;
        public long TlsMs;
        public long HttpMs;
    }

    public static class HealthProbe
    {
        public static async Task<ProbeResult> CheckWarpAsync(int socksPort, int timeoutMs, CancellationToken token)
        {
            Stopwatch total = Stopwatch.StartNew();
            try
            {
                SocksConnectResult socks = await SocksTransport.ConnectAsync("one.one.one.one", 443, socksPort, timeoutMs, token);
                try { socks.Client.Close(); } catch { }
                ProbeResult result = new ProbeResult();
                result.Ok = true;
                result.SocksMs = socks.SocksTcpMs + socks.SocksHandshakeMs;
                result.TotalMs = total.ElapsedMilliseconds;
                return result;
            }
            catch (OperationCanceledException) { if (token.IsCancellationRequested) throw; return Failure("timeout", "socks", "timeout", total, 0, 0, 0); }
            catch (TunnelException ex) { return Failure(ex.Category, ex.Phase, ex.Message, total, 0, 0, 0); }
            catch (Exception ex) { return Failure("unexpected", "socks", ex.Message, total, 0, 0, 0); }
        }

        public static async Task<ProbeResult> CheckGitHubAsync(int socksPort, int timeoutMs, CancellationToken token)
        {
            Stopwatch total = Stopwatch.StartNew();
            TcpClient client = null;
            string phase = "socks";
            long socksMs = 0, tlsMs = 0, httpMs = 0;
            using (CancellationTokenSource overall = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                overall.CancelAfter(timeoutMs);
                CancellationTokenRegistration reg = overall.Token.Register(delegate
                {
                    TcpClient current = client;
                    if (current != null) { try { current.Close(); } catch { } }
                });
                try
                {
                    int remaining = Math.Max(1, timeoutMs - (int)total.ElapsedMilliseconds);
                    SocksConnectResult socks = await SocksTransport.ConnectAsync("github.com", 443, socksPort, remaining, overall.Token);
                    client = socks.Client;
                    socksMs = socks.SocksTcpMs + socks.SocksHandshakeMs;

                    phase = "tls";
                    Stopwatch phaseWatch = Stopwatch.StartNew();
                    NetworkStream ns = client.GetStream();
                    SslStream ssl = new SslStream(ns, false, delegate(object sender, X509Certificate certificate, X509Chain chain, SslPolicyErrors errors)
                    {
                        return errors == SslPolicyErrors.None;
                    });
                    await ssl.AuthenticateAsClientAsync("github.com", null, SslProtocols.Tls12, false);
                    tlsMs = phaseWatch.ElapsedMilliseconds;

                    phase = "http";
                    phaseWatch.Restart();
                    byte[] request = Encoding.ASCII.GetBytes("HEAD / HTTP/1.1\r\nHost: github.com\r\nUser-Agent: GitHub-Control-Health\r\nConnection: close\r\n\r\n");
                    await ssl.WriteAsync(request, 0, request.Length, overall.Token);
                    MemoryStream response = new MemoryStream();
                    byte[] buffer = new byte[1024];
                    while (response.Length < 4096)
                    {
                        int n = await ssl.ReadAsync(buffer, 0, buffer.Length, overall.Token);
                        if (n <= 0) break;
                        response.Write(buffer, 0, n);
                        string partial = Encoding.ASCII.GetString(response.ToArray());
                        if (partial.Contains("\r\n\r\n")) break;
                    }
                    httpMs = phaseWatch.ElapsedMilliseconds;
                    string head = Encoding.ASCII.GetString(response.ToArray());
                    string firstLine = head.Split(new string[] { "\r\n" }, StringSplitOptions.None)[0];
                    string[] parts = firstLine.Split(' ');
                    int status;
                    if (parts.Length < 2 || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out status))
                        return Failure("http_invalid", "http", "unexpected GitHub response", total, socksMs, tlsMs, httpMs);
                    if (status < 200 || status >= 400)
                        return Failure("http_" + status, "http", "GitHub returned HTTP " + status, total, socksMs, tlsMs, httpMs);

                    ProbeResult result = new ProbeResult();
                    result.Ok = true;
                    result.Category = "ok";
                    result.Detail = "HTTP " + status;
                    result.TotalMs = total.ElapsedMilliseconds;
                    result.SocksMs = socksMs;
                    result.TlsMs = tlsMs;
                    result.HttpMs = httpMs;
                    try { ssl.Close(); } catch { }
                    return result;
                }
                catch (OperationCanceledException)
                {
                    if (token.IsCancellationRequested) throw;
                    return Failure("timeout", phase, "GitHub probe timeout", total, socksMs, tlsMs, httpMs);
                }
                catch (TunnelException ex)
                {
                    return Failure(ex.Category, ex.Phase, ex.Message, total, socksMs, tlsMs, httpMs);
                }
                catch (Exception ex)
                {
                    if (overall.IsCancellationRequested && !token.IsCancellationRequested)
                        return Failure("timeout", phase, "GitHub probe timeout", total, socksMs, tlsMs, httpMs);
                    return Failure(phase + "_error", phase, ex.Message, total, socksMs, tlsMs, httpMs);
                }
                finally
                {
                    try { reg.Dispose(); } catch { }
                    if (client != null) { try { client.Close(); } catch { } }
                }
            }
        }

        static ProbeResult Failure(string category, string phase, string detail, Stopwatch total, long socksMs, long tlsMs, long httpMs)
        {
            ProbeResult result = new ProbeResult();
            result.Ok = false;
            result.Category = category;
            result.Detail = phase + ": " + detail;
            result.TotalMs = total.ElapsedMilliseconds;
            result.SocksMs = socksMs;
            result.TlsMs = tlsMs;
            result.HttpMs = httpMs;
            return result;
        }
    }

    public static class LocalProxyProbe
    {
        public static async Task<bool> CheckAsync(int port, int timeoutMs, CancellationToken token)
        {
            TcpClient client = new TcpClient();
            NetUtil.MakeNonInheritable(client.Client);
            using (CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                cts.CancelAfter(timeoutMs);
                CancellationTokenRegistration reg = cts.Token.Register(delegate { try { client.Close(); } catch { } });
                try
                {
                    await client.ConnectAsync(IPAddress.Loopback, port);
                    client.NoDelay = true;
                    NetworkStream ns = client.GetStream();
                    byte[] request = Encoding.ASCII.GetBytes("GET http://" + GitHubHosts.HttpProxyHost + GitHubHosts.HealthPath
                        + " HTTP/1.1\r\nHost: " + GitHubHosts.HttpProxyHost + "\r\nConnection: close\r\n\r\n");
                    await ns.WriteAsync(request, 0, request.Length, cts.Token);
                    MemoryStream response = new MemoryStream();
                    byte[] buffer = new byte[512];
                    while (response.Length < 4096)
                    {
                        int n = await ns.ReadAsync(buffer, 0, buffer.Length, cts.Token);
                        if (n <= 0) break;
                        response.Write(buffer, 0, n);
                    }
                    string text = Encoding.ASCII.GetString(response.ToArray());
                    return (text.StartsWith("HTTP/1.1 200", StringComparison.Ordinal) || text.StartsWith("HTTP/1.0 200", StringComparison.Ordinal))
                        && text.EndsWith("ok", StringComparison.Ordinal);
                }
                catch (OperationCanceledException)
                {
                    if (token.IsCancellationRequested) throw;
                    return false;
                }
                catch
                {
                    return false;
                }
                finally
                {
                    reg.Dispose();
                    try { client.Close(); } catch { }
                }
            }
        }
    }

    public static class NetUtil
    {
        const int HandleFlagInherit = 0x00000001;

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetHandleInformation(IntPtr hObject, int dwMask, int dwFlags);

        // .NET Framework sockets are inheritable by default. warp-plus is started with
        // redirected stdio (CreateProcess bInheritHandles=TRUE), so it would inherit the
        // HTTP listener socket and keep port 18086 bound after the manager is killed.
        public static void MakeNonInheritable(Socket socket)
        {
            if (socket == null) return;
            try { SetHandleInformation(socket.Handle, HandleFlagInherit, 0); } catch { }
        }

        public static async Task<bool> IsTcpListeningAsync(int port, int timeoutMs, CancellationToken token)
        {
            TcpClient client = new TcpClient();
            MakeNonInheritable(client.Client);
            using (CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                cts.CancelAfter(timeoutMs);
                CancellationTokenRegistration reg = cts.Token.Register(delegate { try { client.Close(); } catch { } });
                try
                {
                    await client.ConnectAsync(IPAddress.Loopback, port);
                    return true;
                }
                catch (OperationCanceledException) { if (token.IsCancellationRequested) throw; return false; }
                catch { return false; }
                finally { reg.Dispose(); try { client.Close(); } catch { } }
            }
        }
    }
}
