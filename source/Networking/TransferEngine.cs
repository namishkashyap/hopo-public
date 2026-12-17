using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using Lantoss.Core;

namespace Lantoss.Networking;

/// <summary>
/// Coordinates discovery, pinned TLS, pairing and approved native transfers. Partial files add reconnection, shared-space operations and folder synchronization.
/// </summary>
public sealed partial class TransferEngine : IDisposable
{
    private readonly MetadataStore store;
    private readonly Identity identity;
    private readonly bool allowLoopback;
    private readonly SemaphoreSlim connections = new(32, 32), sending = new(2, 2), receiving = new(2, 2), pairing = new(1, 1);
    private readonly ConcurrentDictionary<TcpClient, string> sockets = new();
    private readonly ConcurrentDictionary<string, Peer> nearby = new();
    private readonly ConcurrentDictionary<long, Task> workers = new();
    private long nextWorker;
    private Task acceptLoop = Task.CompletedTask;
    private readonly Dictionary<string, (int Count, DateTime Start)> attempts = [];
    private readonly Queue<DateTime> nearbyPairAttempts = new();
    // One address may hold four connections before it signs in, so a LAN host cannot take every slot.
    private const int AddressConnections = 4;
    /// <summary>Files a sender sends ahead of the receiver's checksum replies.</summary>
    private const int MaxUnconfirmedFiles = 32;
    private readonly ConcurrentDictionary<string, int> inbound = new();
    private readonly Dictionary<string, (DateTime Start, int Count)> textPosts = [];
    private readonly object gate = new();
    private TcpListener? listener; private CancellationTokenSource? lifetime; private MdnsDiscovery? discovery;
    private int disposed;
    public TransferRegistry Transfers
    {
        get;
    }
    public PairingCode PairingCode { get; } = new();
    public BrowserPortal Browser
    {
        get;
    }
    public Func<PairRequest, CancellationToken, Task<bool>>? ApprovePair
    {
        get; set;
    }
    /// <summary>Where a trusted PC's files go without asking; the Android app gives each transfer its own folder before moving it to Downloads.</summary>
    public Func<string, Manifest, string>? TrustedFolder
    {
        get; set;
    }
    public Func<ReceiveRequest, CancellationToken, Task<ReceiveDecision>>? ApproveReceive
    {
        get; set;
    }
    public event Action? PeersChanged;
    public event Action<string>? Status;
    public event Action<TransferRecord>? Completed;
    public event Action<Exception>? Diagnostic;
    public NetworkAdapter? Adapter
    {
        get; private set;
    }
    public int Port
    {
        get; private set;
    }
    public string Endpoint => Adapter == null ? "Not receiving" : $"{Adapter.Address}:{Port}";
    public bool Running => listener != null;
    public string Fingerprint => identity.Fingerprint;
    private string advertisedBrowserUrl = "";
    public string DiscoveryStatus { get; private set; } = "Start receiving to discover nearby PCs.";
    public Peer[] Peers
    {
        get
        {
            List<Peer> list = store.Peers.ToList();
            foreach (Peer candidate in nearby.Values.Where(p => p.Online))
            {
                int index = list.FindIndex(p => p.Fingerprint == candidate.Fingerprint);
                if (index < 0)
                    list.Add(candidate);
                // Advertisements are not proof that a saved identity is present.
                // Saved peers become online only after an authenticated probe.
            }
            return list.Where(p => p.Fingerprint != Fingerprint).OrderByDescending(p => p.Favorite).ThenByDescending(p => p.Online).ThenBy(p => p.Name).ToArray();
        }
    }
    public TransferEngine(MetadataStore store, Identity identity, bool allowLoopback = false, bool automaticSync = true)
    {
        this.store = store;
        this.identity = identity;
        this.allowLoopback = allowLoopback;
        Transfers = new(store);
        Browser = new(store, Transfers, PairingCode, allowLoopback, identity.Fingerprint);
        // Only paired PCs are listed: an unverified announcement could point phones at a look-alike page.
        Browser.AvailableBrowserDevices = () => Peers.Where(peer => peer.Online && peer.Paired && !peer.Blocked && LocalNameClaim.DeviceUrlAllowed(peer.BrowserUrl, peer.Fingerprint))
            .Select(peer => (object)new { name = peer.Name, url = peer.BrowserUrl }).ToArray();
        Browser.Changed += () => { string url = Browser.DeviceUrl; if (Interlocked.Exchange(ref advertisedBrowserUrl, url) != url) discovery?.Publish(); };
        Browser.ApproveReceive = (request, token) => ApproveReceive?.Invoke(request, token) ?? Task.FromResult(new ReceiveDecision(false, request.DefaultFolder));
        Transfers.Changed += r => { if (r.State == TransferState.Completed) Completed?.Invoke(r); };
    }
    public void Start(NetworkAdapter adapter, int requestedPort = 48585, bool advertise = true)
    {
        if (Running)
            throw new InvalidOperationException("Receiving is already on.");
        if (!NetworkAdapter.Private(adapter.Address) && !(allowLoopback && IPAddress.IsLoopback(adapter.Address)))
            throw new InvalidOperationException("Choose a private IPv4 home or workplace network.");
        FileCatalog.CheckSafeDirectory(store.Preferences.ReceiveFolder);
        TcpListener candidate = new(IPAddress.IsLoopback(adapter.Address) ? adapter.Address : IPAddress.Any, requestedPort)
        {
            ExclusiveAddressUse = true
        };
        candidate.Start(8);
        lifetime = new();
        listener = candidate;
        Adapter = adapter;
        receiveNetworks = IPAddress.IsLoopback(adapter.Address) ? [adapter] : NetworkAdapter.Available().Append(adapter).DistinctBy(network => network.Address).ToArray();
        Port = ((IPEndPoint)candidate.LocalEndpoint).Port;
        CancellationToken receiverToken = lifetime.Token;
        acceptLoop = Task.Run(() => AcceptAsync(candidate, receiverToken));
        if (advertise && !IPAddress.IsLoopback(adapter.Address))
        {
            try
            {
                discovery = new MdnsDiscovery(adapter, identity.Fingerprint, store.Preferences.DeviceName, Port, store.Preferences.Discoverable, store.Preferences.RequireConnectionCode, () => Browser.DeviceUrl);
                discovery.Found += Observe;
                discovery.Start();
                DiscoveryStatus = store.Preferences.Discoverable ? "mDNS discovery is on for this network." : "Listening for peers; this PC is hidden from discovery.";
            }
            catch (Exception error) when (error is SocketException or IOException)
            {
                discovery?.Dispose();
                discovery = null;
                DiscoveryStatus = "Discovery unavailable. Pair using an address instead. " + error.Message;
            }
        }
        Status?.Invoke("Receiving is on. Approvals are required for every transfer.");
        if (identity.ExpiresSoon)
            Status?.Invoke("This PC's device certificate expires on " + identity.Certificate.NotAfter.ToShortDateString() + ". After that date, pair the other PCs again.");
        StartLanDiscovery();
        ApplyBrowserSettings();
        RefreshDiscovery();
        RunWorker(() => MaintainConnectionsAsync(receiverToken));
        PeersChanged?.Invoke();
    }
    public void Stop()
    {
        Interlocked.Increment(ref browserGeneration);
        Browser.Stop();
        lifetime?.Cancel();
        listener?.Stop();
        listener = null;
        discovery?.Dispose();
        discovery = null;
        lanDiscovery?.Dispose();
        lanDiscovery = null;
        foreach (TcpClient socket in sockets.Keys)
            socket.Dispose();
        Transfers.CancelAll();
        Adapter = null;
        Port = 0;
        nearby.Clear();
        DiscoveryStatus = "Receiving is off. Manual outgoing connections are still available.";
        Status?.Invoke("Receiving stopped. Active connections closed.");
        PeersChanged?.Invoke();
    }
    public async Task ShutdownAsync(CancellationToken token)
    {
        Stop();
        await acceptLoop.WaitAsync(token);
        while (true)
        {
            Task[] active = workers.Values.Where(task => !task.IsCompleted).ToArray();
            if (active.Length == 0)
                break;
            await Task.WhenAll(active).WaitAsync(token);
        }
        await Browser.WhenStopped.WaitAsync(token);
        await Transfers.FlushAsync(token);
    }
    private void RunWorker(Func<Task> operation)
    {
        long id = Interlocked.Increment(ref nextWorker);
        Task task = Task.Run(operation);
        workers[id] = task;
        _ = task.ContinueWith(finished => { workers.TryRemove(id, out _); if (finished.Exception != null) Diagnostic?.Invoke(finished.Exception); }, TaskScheduler.Default);
    }
    public void RefreshDiscovery()
    {
        discovery?.Query();
        lanDiscovery?.QueryNow();
        foreach (Peer peer in store.Peers.Where(p => p.Paired && !p.Blocked))
            ProbeInBackground(peer);
        PeersMaybeChanged();
    }
    public void ApplySavedPreferences()
    {
        ApplyBrowserSettings();
        discovery?.Dispose();
        discovery = null;
        if (!Running || Adapter == null || IPAddress.IsLoopback(Adapter.Address))
            return;
        try
        {
            discovery = new MdnsDiscovery(Adapter, Fingerprint, store.Preferences.DeviceName, Port, store.Preferences.Discoverable, store.Preferences.RequireConnectionCode, () => Browser.DeviceUrl);
            discovery.Found += Observe;
            discovery.Start();
            DiscoveryStatus = store.Preferences.Discoverable ? "mDNS discovery is on for this network." : "This PC is hidden from discovery. Manual pairing is available.";
        }
        catch (Exception error) when (error is SocketException or IOException)
        {
            discovery?.Dispose();
            discovery = null;
            DiscoveryStatus = "Discovery unavailable. Use manual pairing. " + error.Message;
        }
        StartLanDiscovery();
        PeersChanged?.Invoke();
    }
    /// <summary>The desktop app starts the phone page in the background, so its window never waits for the web server. Tests start it in line.</summary>
    public bool BrowserInBackground
    {
        get; set;
    }
    /// <summary>Finishes when the latest phone page start has finished, whether or not it worked.</summary>
    public Task BrowserStarting { get; private set; } = Task.CompletedTask;
    private int browserGeneration;
    private void ApplyBrowserSettings()
    {
        Browser.ApplySecurityPolicy();
        int generation = Interlocked.Increment(ref browserGeneration);
        if (!Running || Adapter == null || !store.Preferences.BrowserSharingEnabled)
        {
            Browser.Stop();
            return;
        }
        // Switching HTTPS on or off restarts the page on its new address.
        if (Browser.Running && Browser.Https == store.Preferences.BrowserHttps)
            return;
        if (Browser.Running)
            Browser.Stop();
        if (BrowserInBackground)
        {
            BrowserStarting = StartBrowserAsync(BrowserStarting, Adapter, generation);
            return;
        }
        try
        {
            Browser.StartAsync(Adapter, allowLoopback ? 0 : 80).GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is IOException or SocketException or InvalidOperationException)
        {
            Status?.Invoke("Phone/browser sharing could not start: " + error.Message);
        }
    }
    private async Task StartBrowserAsync(Task previous, NetworkAdapter network, int generation)
    {
        // One start at a time; a start that is no longer the latest, or sharing that stopped meanwhile, does nothing or stops its page again.
        await previous.ConfigureAwait(false);
        if (generation != Volatile.Read(ref browserGeneration) || !Running)
            return;
        try
        {
            await Task.Run(() => Browser.StartAsync(network, allowLoopback ? 0 : 80)).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Status?.Invoke("Phone/browser sharing could not start: " + error.Message);
            return;
        }
        if (generation != Volatile.Read(ref browserGeneration) || !Running)
            Browser.Stop();
    }
    internal void Observe(Peer peer)
    {
        if (peer.Fingerprint == Fingerprint || store.Blocked(peer.Fingerprint))
            return;
        if (peer.Fingerprint.Length != 64 || !peer.Fingerprint.All(char.IsAsciiHexDigit) || !IPAddress.TryParse(peer.Address, out IPAddress? source) || !receiveNetworks.Any(network => network.Contains(source)) || peer.Port is < 1 or > 65535)
            return;
        // One address announces at most four devices, so a single host cannot push real PCs off the nearby list.
        nearby.TryGetValue(peer.Fingerprint, out Peer? known);
        if (known == null && !(allowLoopback && IPAddress.IsLoopback(source)) && nearby.Values.Count(p => p.Address == peer.Address && p.Online) >= 4)
            return;
        // Stale announcements leave the list, so spoofed ones cannot keep real new PCs out.
        if (nearby.Count >= 128 && !nearby.ContainsKey(peer.Fingerprint))
        {
            foreach (Peer stale in nearby.Values.Where(p => !p.Online))
                nearby.TryRemove(stale.Fingerprint, out _);
            if (nearby.Count >= 128 && nearby.Values.MinBy(p => p.LastSeenUtc) is Peer oldest)
                nearby.TryRemove(oldest.Fingerprint, out _);
        }
        nearby[peer.Fingerprint] = peer;
        AutoConnectPeer(peer);
        // Repeated announcements of an unchanged device do not refresh the pages.
        PeersMaybeChanged();
        Peer? trusted = store.Trusted(peer.Fingerprint);
        if (trusted != null)
            ProbeInBackground(trusted with
            {
                Address = peer.Address,
                Port = peer.Port,
                BrowserUrl = peer.BrowserAdvertised ? peer.BrowserUrl : trusted.BrowserUrl
            });
    }
    private async Task ProbeAsync(Peer peer)
    {
        try
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(8));
            await using Channel channel = await ConnectAsync(peer.Address, peer.Port, peer.Fingerprint, timeout.Token);
            await Wire.WriteAsync(channel.Stream, new()
            {
                Kind = "ping",
                Name = store.Preferences.DeviceName
            }, timeout.Token);
            Wire.Require(await Wire.ReadAsync(channel.Stream, timeout.Token), "pong");
            // Only where and when it was seen are updated, so a slow reply cannot undo Stop trusting, a rename or a block made meanwhile.
            store.TouchPeer(peer.Fingerprint, peer.Address, peer.Port, peer.BrowserUrl);
            PeersMaybeChanged();
        }
        catch (Exception error) when (error is IOException or SocketException or AuthenticationException or OperationCanceledException) { }
    }
    private readonly object peerGate = new();
    private string shownPeers = "";
    /// <summary>Device checks and announcements arrive every few seconds; pages and the Explorer menu hear about them only when something they show changed.</summary>
    private void PeersMaybeChanged()
    {
        string now = string.Join("\n", Peers.Select(p => string.Join("\t", p.Fingerprint, p.Name, p.Address, p.Port, p.Online, p.Paired, p.Blocked, p.Trusted, p.Favorite, p.KeyVerified, p.BrowserUrl)));
        lock (peerGate)
        {
            if (now == shownPeers)
                return;
            shownPeers = now;
        }
        PeersChanged?.Invoke();
    }
    public void EditPeer(Peer peer)
    {
        store.UpsertPeer(peer);
        PeersChanged?.Invoke();
    }
    public void Forget(Peer peer, bool block)
    {
        Transfers.Revoke(peer.Fingerprint);
        foreach ((TcpClient socket, string key) in sockets)
        {
            if (key == peer.Fingerprint)
                socket.Dispose();
        }
        store.ForgetPeer(peer.Fingerprint, block);
        nearby.TryRemove(peer.Fingerprint, out _);
        PeersChanged?.Invoke();
    }
    public async Task<Peer> PairAsync(string endpoint, string code, Func<PairRequest, CancellationToken, Task<bool>> compare, CancellationToken token = default)
        => await PairCoreAsync(endpoint, code, null, compare, token, false);
    public async Task<Peer> ConnectDirectAsync(Peer peer, string code = "", CancellationToken token = default, Func<PairRequest, CancellationToken, Task<bool>>? compare = null)
    {
        if (!peer.SupportsDirectConnect)
            throw new ProtocolException("Update hopo on both PCs for direct connection.");
        return await PairCoreAsync(peer.Endpoint, code, peer.Fingerprint, compare ?? ((_, _) => Task.FromResult(false)), token, true);
    }
    public async Task<Peer> PairNearbyAsync(Peer peer, Func<PairRequest, CancellationToken, Task<bool>> compare, CancellationToken token = default)
    {
        if (!peer.SupportsQuickPair)
            throw new ProtocolException("Update hopo on both PCs to connect without typing, or use manual connection.");
        if (peer.Fingerprint.Length != 64 || !peer.Fingerprint.All(char.IsAsciiHexDigit))
            throw new ProtocolException("Refresh nearby PCs before connecting.");
        return await PairCoreAsync(peer.Endpoint, "", peer.Fingerprint, compare, token, false);
    }
    private async Task<Peer> PairCoreAsync(string endpoint, string code, string? expectedKey, Func<PairRequest, CancellationToken, Task<bool>> compare, CancellationToken token, bool direct)
    {
        (IPAddress address, int port) = NetworkAdapter.ParseEndpoint(endpoint, allowLoopback);
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        await using Channel channel = await ConnectAsync(address.ToString(), port, expectedKey, timeout.Token);
        if (channel.Fingerprint == Fingerprint)
            throw new InvalidDataException("This is this computer. Use the address shown on the other PC.");
        if (store.Blocked(channel.Fingerprint))
            throw new InvalidDataException("This device is blocked. Unblock it in Devices before pairing.");
        CheckDeviceLimit(channel.Fingerprint);
        // Pairing v2: only a commitment to this nonce is sent until the other PC has chosen its own nonce.
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await Wire.WriteAsync(channel.Stream, new()
        {
            Kind = direct ? "pair-direct" : expectedKey == null ? "pair" : "pair-nearby",
            Name = store.Preferences.DeviceName,
            Code = code,
            Commit = Identity.Commit(nonce),
            ListenPort = Running ? Port : 48585
        }, timeout.Token);
        WireMessage challenge;
        try
        {
            challenge = await Wire.ReadAsync(channel.Stream, timeout.Token, 120);
        }
        catch (ProtocolException error) when (error.Message.EndsWith("The pairing request is invalid.", StringComparison.Ordinal)) { throw new ProtocolException(OlderPeer); }
        if (challenge.Kind == "code-required")
            throw new CodeRequiredException("This PC requires an access code. Enter the code shown in its Phone & browser screen.");
        Wire.Require(challenge, "pair-challenge");
        if (challenge.Nonce.Length != 64 || !challenge.Nonce.All(char.IsAsciiHexDigit))
            throw new ProtocolException(OlderPeer);
        if (challenge.Fingerprint != channel.Fingerprint)
            throw new AuthenticationException("Pairing verification did not match the encrypted connection.");
        await Wire.WriteAsync(channel.Stream, new()
        {
            Kind = "pair-reveal",
            Nonce = nonce
        }, timeout.Token);
        string comparison = Identity.Comparison(Fingerprint, channel.Fingerprint, nonce, challenge.Nonce);
        string name = MetadataStore.ValidateName(challenge.Name);
        if (direct && !challenge.Direct)
            throw new ProtocolException("Update hopo on both PCs for direct connection.");
        // The other PC cannot waive this PC's own approval: with "Ask before a new PC connects" on, the code is always shown here.
        bool silent = direct && !challenge.Confirm && !store.Preferences.ApproveNewDevices;
        bool accepted = silent || await compare(new(name, channel.Fingerprint, comparison, false), timeout.Token);
        await Wire.WriteAsync(channel.Stream, new()
        {
            Kind = "pair-decision",
            Accepted = accepted
        }, timeout.Token);
        WireMessage final = await Wire.ReadAsync(channel.Stream, timeout.Token, 120);
        Wire.Require(final, "pair-result");
        if (!final.Accepted || !accepted)
            throw new ProtocolException("Pairing was declined. No file access was granted.");
        Peer peer = new()
        {
            Fingerprint = channel.Fingerprint,
            Name = name,
            Address = address.ToString(),
            Port = port,
            SupportsQuickPair = expectedKey != null,
            SupportsDirectConnect = direct,
            KeyVerified = !silent,
            Paired = true
        };
        store.UpsertPeer(peer);
        PeersChanged?.Invoke();
        return peer;
    }
    private async Task AcceptAsync(TcpListener current, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await current.AcceptTcpClientAsync(token);
            }
            catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException) { break; }
            IPAddress remote = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
            if (Adapter == null || !receiveNetworks.Any(network => network.Contains(remote)) || (!NetworkAdapter.Private(remote) && !(allowLoopback && IPAddress.IsLoopback(remote))) || !connections.Wait(0))
            {
                client.Dispose();
                continue;
            }
            string address = remote.ToString();
            if (inbound.AddOrUpdate(address, 1, (_, count) => count + 1) > AddressConnections && !(allowLoopback && IPAddress.IsLoopback(remote)))
            {
                ReleaseInbound(address);
                connections.Release();
                client.Dispose();
                continue;
            }
            sockets[client] = "";
            RunWorker(async () => { try { await ServeAsync(client, token); } finally { ReleaseInbound(address); } });
        }
    }
    private void ReleaseInbound(string address)
    {
        if (inbound.AddOrUpdate(address, 0, (_, count) => count - 1) <= 0)
            inbound.TryRemove(new KeyValuePair<string, int>(address, 0));
    }
    private async Task ServeAsync(TcpClient client, CancellationToken serverToken)
    {
        TransferJob? job = null;
        Stream? ssl = null;
        try
        {
            client.NoDelay = true;
            ManagedTls.Connection secure = await ManagedTls.AcceptAsync(client, identity, serverToken);
            ssl = secure.Stream;
            string fingerprint = secure.Fingerprint;
            sockets[client] = fingerprint;
            if (store.Blocked(fingerprint))
                throw new AuthenticationException("This device is blocked.");
            WireMessage hello = await Wire.ReadAsync(ssl, serverToken, 10);
            if (hello.Kind is "pair" or "pair-nearby" or "pair-direct")
            {
                await ReceivePairAsync(ssl, client, fingerprint, hello, serverToken);
                return;
            }
            Peer peer = store.Trusted(fingerprint) ?? throw new AuthenticationException("Pair this device before sending files.");
            if (hello.Kind == "ping")
            {
                await Wire.WriteAsync(ssl, new()
                {
                    Kind = "pong",
                    Name = store.Preferences.DeviceName
                }, serverToken);
                return;
            }
            if (hello.Kind == "text-post" || hello.Kind.StartsWith("space-", StringComparison.Ordinal) || hello.Kind.StartsWith("sync-", StringComparison.Ordinal) || hello.Kind.StartsWith("folder-", StringComparison.Ordinal))
                throw new ProtocolException("This PC has the free hopo. Text & links, shared folders, sync and drop folders need hopo Pro on both PCs.");
            Wire.Require(hello, "send");
            Manifest manifest = hello.Manifest ?? throw new ProtocolException("The transfer manifest is missing.");
            FileCatalog.ValidateManifest(manifest);
            job = Transfers.Add(new()
            {
                Id = manifest.Id,
                Direction = "Received",
                PeerName = peer.Name,
                PeerFingerprint = fingerprint,
                PeerAddress = ((IPEndPoint)client.Client.RemoteEndPoint!).Address.ToString(),
                State = TransferState.AwaitingApproval
            });
            job.Initialize(manifest);
            using CancellationTokenSource work = CancellationTokenSource.CreateLinkedTokenSource(serverToken, job.Cancellation.Token);
            using CancellationTokenRegistration close = work.Token.Register(client.Dispose);
            Preferences preferences = store.Preferences;
            if (ApproveReceive == null)
                throw new ProtocolException("The recipient cannot show an approval dialog.");
            using CancellationTokenSource approvalTimeout = CancellationTokenSource.CreateLinkedTokenSource(work.Token);
            approvalTimeout.CancelAfter(TimeSpan.FromMinutes(2));
            string inbox = preferences.SenderFolders ? Profiles.SenderFolder(preferences.ReceiveFolder, peer.Name) : preferences.ReceiveFolder;
            // A trusted PC skips the prompt and lands in the usual inbox.
            ReceiveDecision decision = peer.Trusted ? new(true, TrustedFolder?.Invoke(inbox, manifest) ?? inbox) : await ApproveReceive(new(peer.Name, fingerprint, manifest, inbox, FileCatalog.FreeSpace(inbox), peer.KeyVerified, Address: peer.Address), approvalTimeout.Token);
            if (!decision.Accepted)
            {
                job.State(TransferState.Declined, "Declined by the recipient.");
                await Wire.WriteAsync(ssl, new()
                {
                    Kind = "declined"
                }, work.Token);
                return;
            }
            if (store.Trusted(fingerprint) == null)
                throw new AuthenticationException("The sender is no longer paired.");
            ReceivePlan plan = new(manifest, decision.Folder, decision.Duplicates);
            if (FileCatalog.FreeSpace(plan.Root) < plan.Bytes + 64L * 1024 * 1024)
                throw new IOException("The destination does not have enough free space. Choose another receive folder.");
            if (!receiving.Wait(0))
                throw new ProtocolException("The recipient is already receiving two transfers. Retry shortly.");
            try
            {
                plan.CreateDirectories();
                job.Update(r => r with { Destination = plan.Root, TotalBytes = plan.Bytes, State = TransferState.Receiving });
                foreach (ReceiveItem skipped in plan.Items.Where(i => i.Skip))
                    job.Verified(skipped.Entry, true);
                await Wire.WriteAsync(ssl, new()
                {
                    Kind = "accepted",
                    Skipped = plan.Items.Where(i => i.Skip).Select(i => i.Index).ToArray()
                }, work.Token);
                byte[] buffer = new byte[256 * 1024];
                foreach (ReceiveItem item in plan.Items.Where(i => !i.Skip && !i.Entry.Directory))
                    await ReceiveFileAsync(ssl, client, fingerprint, job, plan, item, buffer, work.Token);
                Wire.Require(await Wire.ReadAsync(ssl, work.Token), "finish");
                work.Token.ThrowIfCancellationRequested();
                if (store.Trusted(fingerprint) == null)
                    throw new AuthenticationException("The sender's access was revoked.");
                job.State(TransferState.Verifying);
                await Wire.WriteAsync(ssl, new()
                {
                    Kind = "complete"
                }, work.Token);
                job.State(TransferState.Completed);
            }
            finally { receiving.Release(); }
        }
        catch (Exception error)
        {
            Diagnostic?.Invoke(error);
            if (job != null && !job.Snapshot.Terminal)
                job.State(job.Cancellation.IsCancellationRequested || serverToken.IsCancellationRequested ? TransferState.Cancelled : TransferState.Failed, HumanError(error));
            if (ssl != null)
            {
                try
                {
                    await Wire.WriteAsync(ssl, new()
                    {
                        Kind = "error",
                        Error = PeerError(error)
                    }, CancellationToken.None);
                }
                catch { }
            }
        }
        finally
        {
            if (ssl != null)
                await ssl.DisposeAsync();
            sockets.TryRemove(client, out _);
            client.Dispose();
            connections.Release();
        }
    }
    /// <summary>The free edition pairs with up to three devices. A device that is already paired always reconnects; phones using the browser page don't count.</summary>
    private void CheckDeviceLimit(string fingerprint)
    {
        if (store.Trusted(fingerprint) == null && store.Peers.Count(peer => peer.Paired && !peer.Blocked) >= Edition.MaxPairedDevices)
            throw new ProtocolException(OperatingSystem.IsAndroid() ? $"hopo pairs with up to {Edition.MaxPairedDevices} devices. Forget one in Devices to pair another." : $"The free hopo pairs with up to {Edition.MaxPairedDevices} devices. Forget one in Devices to pair another, or get hopo Pro for unlimited devices.");
    }
    private async Task ReceivePairAsync(Stream ssl, TcpClient client, string fingerprint, WireMessage hello, CancellationToken token)
    {
        CheckDeviceLimit(fingerprint);
        bool direct = hello.Kind == "pair-direct";
        bool nearbyPair = hello.Kind is "pair-nearby" or "pair-direct";
        if (nearbyPair && !store.Preferences.Discoverable)
            throw new ProtocolException("This PC is hidden from nearby connections. Enable discovery on that PC or use manual connection.");
        string remote = ((IPEndPoint)client.Client.RemoteEndPoint!).Address.ToString();
        lock (gate)
        {
            if (nearbyPair)
            {
                while (nearbyPairAttempts.TryPeek(out DateTime earlier) && DateTime.UtcNow - earlier >= TimeSpan.FromMinutes(1))
                    nearbyPairAttempts.Dequeue();
                // Each address also has its own limit of 5 below, so one device cannot use up pairing for everyone.
                if (nearbyPairAttempts.Count >= 20)
                    throw new ProtocolException("Too many nearby connection requests. Wait one minute and try again.");
                nearbyPairAttempts.Enqueue(DateTime.UtcNow);
            }
            if (attempts.TryGetValue(remote, out var recent) && DateTime.UtcNow - recent.Start < TimeSpan.FromMinutes(1) && recent.Count >= 5)
                throw new ProtocolException("Too many pairing attempts. Wait one minute and try again.");
            if (!attempts.TryGetValue(remote, out recent) || DateTime.UtcNow - recent.Start >= TimeSpan.FromMinutes(1))
                recent = (0, DateTime.UtcNow);
            attempts[remote] = (recent.Count + 1, recent.Start);
            foreach (string old in attempts.Where(p => DateTime.UtcNow - p.Value.Start > TimeSpan.FromMinutes(1)).Select(p => p.Key).ToArray())
                attempts.Remove(old);
            if (attempts.Count > 128)
                throw new ProtocolException("Pairing is busy. Try again shortly.");
        }
        if (hello.Commit.Length == 0 && hello.Nonce.Length == 64)
            throw new ProtocolException(OlderPeer);
        if (hello.Commit.Length != 64 || !hello.Commit.All(char.IsAsciiHexDigit) || hello.Code.Length > 32)
            throw new ProtocolException("The pairing request is invalid.");
        string name = MetadataStore.ValidateName(hello.Name);
        if (!await pairing.WaitAsync(0, token))
            throw new ProtocolException("Another pairing is in progress. Try again shortly.");
        CancellationTokenSource? pairingTimeout = null;
        try
        {
            if (direct && store.Preferences.RequireConnectionCode && !PairingCode.Consume(hello.Code))
            {
                await Wire.WriteAsync(ssl, new()
                {
                    Kind = "code-required"
                }, token);
                return;
            }
            if (nearbyPair && !direct && store.Preferences.RequireConnectionCode)
                throw new ProtocolException("This PC requires an access code. Update both apps or use Manual connection.");
            if (!direct && !nearbyPair && !PairingCode.Consume(hello.Code))
                throw new ProtocolException("That pairing code is incorrect, expired, or already used. Read the current code on the receiving PC.");
            // A relayed access code must not bind silently, and new devices are approved on this PC: direct pairing is then confirmed on both screens.
            bool confirm = direct && (store.Preferences.RequireConnectionCode || store.Preferences.ApproveNewDevices);
            if ((!direct || confirm) && ApprovePair == null)
                throw new ProtocolException("The receiving PC cannot show a pairing dialog.");
            pairingTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            pairingTimeout.CancelAfter(TimeSpan.FromMinutes(2));
            CancellationTokenSource timeout = pairingTimeout;
            string serverNonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            await Wire.WriteAsync(ssl, new()
            {
                Kind = "pair-challenge",
                Name = store.Preferences.DeviceName,
                Fingerprint = Fingerprint,
                Nonce = serverNonce,
                Direct = direct,
                Confirm = confirm
            }, timeout.Token);
            WireMessage reveal = await Wire.ReadAsync(ssl, timeout.Token, 120);
            Wire.Require(reveal, "pair-reveal");
            if (reveal.Nonce.Length != 64 || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Identity.Commit(reveal.Nonce)), Encoding.ASCII.GetBytes(hello.Commit.ToUpperInvariant())))
                throw new AuthenticationException("The pairing commitment did not match. No access was granted.");
            string comparison = Identity.Comparison(Fingerprint, fingerprint, reveal.Nonce, serverNonce);
            Task<bool> localDecision = direct && !confirm ? Task.FromResult(true) : ApprovePair!(new(name, fingerprint, comparison, true), timeout.Token);
            WireMessage decision = await Wire.ReadAsync(ssl, timeout.Token, 120);
            Wire.Require(decision, "pair-decision");
            bool accepted = decision.Accepted && await localDecision;
            if (!decision.Accepted)
                timeout.Cancel();
            if (accepted)
            {
                store.UpsertPeer(new()
                {
                    Fingerprint = fingerprint,
                    Name = name,
                    Address = remote,
                    Port = hello.ListenPort is >= 1 and <= 65535 ? hello.ListenPort : 48585,
                    Paired = true,
                    SupportsQuickPair = nearbyPair,
                    SupportsDirectConnect = direct,
                    KeyVerified = !direct || confirm
                });
                lock (gate)
                    attempts.Remove(remote);
            }
            await Wire.WriteAsync(ssl, new()
            {
                Kind = "pair-result",
                Accepted = accepted
            }, token);
            PeersChanged?.Invoke();
        }
        finally { pairingTimeout?.Cancel(); pairingTimeout?.Dispose(); pairing.Release(); }
    }
    private async Task ReceiveFileAsync(Stream ssl, TcpClient client, string fingerprint, TransferJob job, ReceivePlan plan, ReceiveItem item, byte[] buffer, CancellationToken token)
    {
        WireMessage header = await Wire.ReadAsync(ssl, token);
        Wire.Require(header, "file");
        if (header.Index != item.Index)
            throw new ProtocolException("The peer sent files in an unexpected order.");
        FileCatalog.CheckSafePath(item.Destination);
        string parent = Path.GetDirectoryName(item.Destination)!;
        FileCatalog.CheckSafeDirectory(parent);
        Directory.CreateDirectory(parent);
        // Receive into a hidden staging file; verify the hash before publishing it at the final path.
        string temporary = Path.Combine(parent, ".flowshare-" + Guid.NewGuid().ToString("N") + ".part");
        job.StartFile(item.Entry, TransferState.Receiving);
        try
        {
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (FileStream file = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                long remaining = item.Entry.Size;
                // One timeout per file, pushed back after every read, and the pairing re-checked once a second: not both for every 64 KB.
                using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                long trustCheckedAt = Environment.TickCount64;
                while (remaining > 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (Environment.TickCount64 - trustCheckedAt >= 1000)
                    {
                        trustCheckedAt = Environment.TickCount64;
                        if (store.Trusted(fingerprint) == null)
                            throw new AuthenticationException("The sender's access was revoked.");
                    }
                    timeout.CancelAfter(TimeSpan.FromMinutes(3));
                    // Gather at least 64 KB before each disk write (small TLS records otherwise mean many tiny writes), but never wait for more so progress keeps moving on slow links.
                    int read = 0, wanted = (int)Math.Min(buffer.Length, remaining);
                    do
                    {
                        int got = await ssl.ReadAsync(buffer.AsMemory(read, wanted - read), timeout.Token);
                        if (got == 0)
                            throw new EndOfStreamException("The sender disconnected before the file finished.");
                        read += got;
                    }
                    while (read < wanted && read < 65536);
                    await file.WriteAsync(buffer.AsMemory(0, read), token);
                    hash.AppendData(buffer, 0, read);
                    remaining -= read;
                    job.Advance(read);
                }
                job.State(TransferState.Verifying);
                await file.FlushAsync(token);
                file.Flush(true);
            }
            job.State(TransferState.Verifying);
            string digest = Convert.ToHexString(hash.GetHashAndReset());
            if (!string.Equals(digest, item.Entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new ProtocolException("Integrity verification failed. The file was not saved; retry from the original source.");
            token.ThrowIfCancellationRequested();
            if (store.Trusted(fingerprint) == null)
                throw new AuthenticationException("The sender's access was revoked.");
            plan.FinalizeFile(temporary, item);
            job.Verified(item.Entry);
            await Wire.WriteAsync(ssl, new()
            {
                Kind = "verified",
                Index = item.Index,
                Sha256 = digest
            }, token);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); GC.KeepAlive(client); }
    }
    public TransferRecord Send(Peer peer, IEnumerable<string> sources)
    {
        if (Transfers.Records.Count(r => r.Direction == "Sent" && !r.Terminal) >= 8)
            throw new InvalidOperationException("Eight outgoing jobs are already queued or active. Wait for one to finish or cancel it.");
        Peer trusted = store.Trusted(peer.Fingerprint) ?? throw new InvalidOperationException("Pair this PC before sending files.");
        List<string> selected = sources.Distinct(StringComparer.OrdinalIgnoreCase).Take(257).ToList();
        if (selected.Count is < 1 or > 256)
            throw new InvalidDataException("Choose between 1 and 256 top-level selections.");
        TransferJob job = Transfers.Add(new()
        {
            Id = Guid.NewGuid().ToString("N"),
            Direction = "Sent",
            PeerName = trusted.Name,
            PeerFingerprint = trusted.Fingerprint,
            PeerAddress = peer.Address,
            PeerPort = peer.Port,
            Sources = selected,
            State = TransferState.Queued
        });
        RunWorker(() => SendJobAsync(job, peer));
        return job.Snapshot;
    }
    public TransferRecord Retry(TransferRecord previous)
    {
        if (previous.Direction != "Sent" || !previous.Terminal)
            throw new InvalidOperationException("Only a finished outgoing job can be retried.");
        Peer peer = Peers.FirstOrDefault(p => p.Fingerprint == previous.PeerFingerprint && p.Paired && !p.Blocked) ?? throw new InvalidOperationException("Pair the recipient again before retrying.");
        return Send(peer, previous.Sources);
    }
    private async Task SendJobAsync(TransferJob job, Peer peer)
    {
        bool acquired = false;
        CancellationToken token = job.Cancellation.Token;
        try
        {
            await sending.WaitAsync(token);
            acquired = true;
            job.State(TransferState.Preparing);
            // Items that cannot be sent are left out and listed on the transfer; the rest still goes.
            List<string> notSent = [];
            Manifest manifest = await FileCatalog.BuildAsync(job.Snapshot.Sources, job.Snapshot.Id, true, token, name => job.Update(r => r with { CurrentFile = name }, false), notSent);
            job.Initialize(manifest);
            if (notSent.Count > 0)
                job.Update(r => r with { NotSent = [.. notSent.Take(50)] });
            FileCatalog.ValidateManifest(manifest);
            if (store.Trusted(peer.Fingerprint) == null)
                throw new AuthenticationException("The recipient is no longer paired.");
            await using Channel channel = await ConnectPeerAsync(peer, token);
            using CancellationTokenRegistration close = token.Register(channel.Client.Dispose);
            job.State(TransferState.AwaitingApproval);
            await Wire.WriteAsync(channel.Stream, new()
            {
                Kind = "send",
                Name = store.Preferences.DeviceName,
                Manifest = manifest
            }, token);
            WireMessage approval = await Wire.ReadAsync(channel.Stream, token, 125);
            if (approval.Kind == "declined")
            {
                job.State(TransferState.Declined, "The recipient declined this transfer.");
                return;
            }
            Wire.Require(approval, "accepted");
            HashSet<int> skipped = [.. approval.Skipped];
            if (skipped.Any(i => i < 0 || i >= manifest.Entries.Count || manifest.Entries[i].Directory))
                throw new ProtocolException("The recipient sent invalid duplicate-file choices.");
            job.Update(r => r with { TotalBytes = manifest.Entries.Where((_, i) => !skipped.Contains(i)).Sum(e => e.Size) });
            // Files sent but not yet confirmed. The next file goes out while the receiver still checks and saves the last ones, so a slow or
            // distant network doesn't add a round trip and a disk flush per file. Every hopo receiver handles files one by one, so older ones work too.
            Queue<(int Index, ManifestEntry Entry)> unconfirmed = new();
            byte[] buffer = new byte[256 * 1024];
            async Task ConfirmAsync()
            {
                (int sentIndex, ManifestEntry sent) = unconfirmed.Dequeue();
                WireMessage result = await Wire.ReadAsync(channel.Stream, token, 300);
                Wire.Require(result, "verified");
                if (result.Index != sentIndex || !string.Equals(result.Sha256, sent.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new ProtocolException("The recipient did not verify the original file bytes.");
                job.Verified(sent);
            }
            foreach ((ManifestEntry entry, int index) in manifest.Entries.Select((e, i) => (e, i)))
            {
                token.ThrowIfCancellationRequested();
                if (entry.Directory)
                    continue;
                if (skipped.Contains(index))
                {
                    job.Verified(entry, true);
                    continue;
                }
                if (store.Trusted(peer.Fingerprint) == null)
                    throw new AuthenticationException("The recipient's access was revoked.");
                FileCatalog.CheckSafePath(entry.SourcePath);
                FileInfo info = new(entry.SourcePath);
                if (info.Length != entry.Size || info.LastWriteTimeUtc != entry.SourceModifiedUtc)
                    throw new IOException("A source file changed after preparation. Retry to build a new manifest.");
                job.StartFile(entry, TransferState.Sending);
                await Wire.WriteAsync(channel.Stream, new()
                {
                    Kind = "file",
                    Index = index
                }, token);
                await using (FileStream file = new(entry.SourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    long remaining = entry.Size;
                    using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    while (remaining > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        int read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), token);
                        if (read == 0)
                            throw new IOException("A source file became shorter during transfer.");
                        timeout.CancelAfter(TimeSpan.FromMinutes(3));
                        await channel.Stream.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
                        remaining -= read;
                        job.Advance(read);
                    }
                }
                unconfirmed.Enqueue((index, entry));
                if (unconfirmed.Count >= MaxUnconfirmedFiles)
                    await ConfirmAsync();
            }
            if (unconfirmed.Count > 0)
                job.State(TransferState.Verifying);
            while (unconfirmed.Count > 0)
                await ConfirmAsync();
            await Wire.WriteAsync(channel.Stream, new()
            {
                Kind = "finish"
            }, token);
            Wire.Require(await Wire.ReadAsync(channel.Stream, token), "complete");
            token.ThrowIfCancellationRequested();
            job.State(TransferState.Completed);
        }
        catch (Exception error) when (error is IOException or SocketException or AuthenticationException or OperationCanceledException or InvalidDataException or UnauthorizedAccessException or ObjectDisposedException or OverflowException)
        {
            if (!job.Snapshot.Terminal)
                job.State(token.IsCancellationRequested ? TransferState.Cancelled : TransferState.Failed, HumanError(error));
        }
        finally { if (acquired) sending.Release(); }
    }
    private sealed class Channel(TcpClient client, Stream stream, string fingerprint, Action<TcpClient> release) : IAsyncDisposable
    {
        public TcpClient Client { get; } = client; public Stream Stream { get; } = stream; public string Fingerprint { get; } = fingerprint;
        public Action? Closed
        {
            get; set;
        }
        public async ValueTask DisposeAsync()
        {
            try
            {
                await Stream.DisposeAsync();
            }
            finally { release(Client); Client.Dispose(); Closed?.Invoke(); }
        }
    }
    private async Task<Channel> ConnectAsync(string address, int port, string? expected, CancellationToken token)
    {
        (IPAddress ip, int validatedPort) = NetworkAdapter.ParseEndpoint($"{address}:{port}", allowLoopback);
        TcpClient client = new(AddressFamily.InterNetwork)
        {
            NoDelay = true
        };
        Stream? ssl = null;
        try
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(ip, validatedPort, timeout.Token);
            ManagedTls.Connection secure = await ManagedTls.ConnectAsync(client, identity, expected, timeout.Token);
            ssl = secure.Stream;
            string fingerprint = secure.Fingerprint;
            sockets[client] = fingerprint;
            return new(client, ssl, fingerprint, c => sockets.TryRemove(c, out _));
        }
        catch { if (ssl != null) await ssl.DisposeAsync(); client.Dispose(); throw; }
    }
    public static string HumanError(Exception error) => error switch
    {
        OperationCanceledException => "The request was cancelled or timed out. Check the other PC and retry.",
        SocketException => "The other PC could not be reached. Check its receiving address, Wi-Fi, firewall Private-network permission, guest isolation, and VPN routing.",
        AuthenticationException => "The peer identity or encrypted connection could not be verified. Pair again and compare the codes on both PCs.",
        UnauthorizedAccessException => "Windows denied access to a file or folder. Choose a local folder you can read or write.",
        EndOfStreamException => "The transfer stopped: the other PC cancelled it or the connection was lost. Verified files already received are kept; retry when it is available.",
        ObjectDisposedException => "The connection closed. Receiving may have stopped or access may have been revoked.",
        // Raw socket text ("Unable to write data to the transport connection: An existing connection was forcibly closed…") is replaced by a plain sentence.
        IOException { InnerException: SocketException } => "The connection to the other PC was lost: it stopped receiving, went to sleep or left the Wi-Fi. Retry when it is available.",
        _ => error.Message.Length <= 300 ? error.Message : "The transfer could not finish. Check the files and retry."
    };
    private const string OlderPeer = "Update hopo on the other PC to 2.0.2 or later to pair. PCs that are already paired keep working.";
    private static string PeerError(Exception error) => error switch
    {
        ProtocolException => BrowserPortal.PublicError(error),
        InvalidDataException => "The incoming filenames, folder paths, or manifest are not valid for Windows.",
        IOException when error.Message.Contains("enough free space", StringComparison.OrdinalIgnoreCase) => "The destination does not have enough free disk space. Choose another receive folder.",
        IOException => "The recipient could not finish the file operation. Check its disk, permissions, and available files.",
        _ => BrowserPortal.PublicError(error)
    };
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            Browser.Dispose();
            Stop();
            lifetime?.Dispose();
            // Saves are written in the background; everything changed so far reaches the disk before hopo closes.
            try
            {
                // Run off the caller's thread: waiting on the UI thread for work that continues on the UI thread would freeze closing.
                Task.Run(() => Transfers.FlushAsync()).Wait(TimeSpan.FromSeconds(10));
            }
            catch (AggregateException) { }
        }
    }
}
