using System.Buffers.Binary;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// SceNet socket, epoll, resolver, dump and emulation objects in the offline profile: objects are real (ids, options,
/// registrations), nothing ever arrives from the network, and blocking calls wait for their timeout or until they are
/// aborted/closed instead of spinning. Every failure also writes errno (code &amp; 0xFF) to the sceNetErrnoLoc slot.
/// With real internet (<c>--net=real</c>) sockets and the resolver use the host's network: NetSockets.Real.cs.
/// </summary>
public sealed partial class Net
{
    internal const int EINTR = unchecked((int)0x80410104), EBADF = unchecked((int)0x80410109), EAGAIN = unchecked((int)0x80410123),
        EINVAL = unchecked((int)0x80410116), EBUSY = unchecked((int)0x80410110), EEXIST = unchecked((int)0x80410111),
        ENOENT = unchecked((int)0x80410102), ENOTINIT = unchecked((int)0x804101C8), RESOLVER_ENODNS = unchecked((int)0x804101E1);

    const int SOL_SOCKET = 0xFFFF, SO_SNDTIMEO = 0x1005, SO_RCVTIMEO = 0x1006, SO_TYPE = 0x1008, SO_NBIO = 0x1100;
    const int SOCK_STREAM = 1, SOCK_STREAM_P2P = 10, MSG_DONTWAIT = 0x80;

    sealed class NetSocket
    {
        public int Id, Domain, Type, Protocol;
        public string Name = "";
        public bool Nbio, Closed;
        public uint RcvTimeoUs, SndTimeoUs;
        public byte[]? Local;
        public int AbortGen;
        public bool AbortRecvSticky, AbortSendSticky;
        public readonly Dictionary<(int Level, int Opt), byte[]> Options = new();
        /// <summary>Real internet only (NetSockets.Real.cs): the host socket, always host non-blocking.</summary>
        public System.Net.Sockets.Socket? Host;
        public bool Connecting, StreamConnected;
        /// <summary>Guest threads waiting for this socket to become readable / writable (the poller selects on them).</summary>
        public int ReadWaiters, WriteWaiters;
    }

    sealed class NetEpoll
    {
        public int Id;
        public string Name = "";
        public readonly Dictionary<int, (uint Events, ulong Data)> Entries = new();
        public int AbortGen;
        public bool AbortSticky, Destroyed;
    }

    sealed class NetDump
    {
        public int Id, AbortGen;
        public bool AbortSticky, Destroyed;
    }

    readonly object _netLock = new();
    bool _netInited;
    /// <summary>sceNetInit was called (and not sceNetTerm).</summary>
    internal bool Initialized { get { lock (_netLock) return _netInited; } }
    /// <summary>Each guest thread's errno word (by thread id; 0 for host callers). States of builds before it had one
    /// shared word: the threads make theirs again.</summary>
    [VitaSharp.Core.SaveState.SnapshotMissing]
    readonly Dictionary<int, uint> _errnoSlots = new();
    int _nextSock = 1, _nextEpoll = 1, _nextResolver = 1, _nextDump = 1;
    readonly Dictionary<int, NetSocket> _sockets = new();
    readonly Dictionary<int, NetEpoll> _epolls = new();
    readonly Dictionary<int, Resolver> _resolvers = new();
    readonly Dictionary<int, NetDump> _dumps = new();
    readonly byte[][] _emulation = [new byte[0x200], new byte[0x200]];
    uint _dns0, _dns1;
    int _blockedWaits;

    /// <summary>The lock every wait sleeps on, for the tests that order what a blocked thread sees.</summary>
    internal object WaitGate => _netLock;

    /// <summary>Threads blocked in a recv, epoll or dump wait. A non-preserving abort only interrupts the waits already
    /// in progress (vita-headers SCE_NET_*_ABORT_FLAG_*_PRESERVATION), so callers that abort another thread's wait -
    /// tests, debug tooling - need to know when it really started.</summary>
    internal int BlockedWaits { get { lock (_netLock) return _blockedWaits; } }

    /// <summary><see cref="Kernel.Wait.Until(object, Func{bool}, long?, Func{int}?, string)"/> on the net lock (held by
    /// the caller), counted in <see cref="BlockedWaits"/>.</summary>
    int Block(Func<bool> ready, long? timeoutUs, string what)
    {
        _blockedWaits++;
        try { return Kernel.Wait.Until(_netLock, ready, timeoutUs, what: what); }
        finally { _blockedWaits--; }
    }

    /// <summary>Records errno for a failed call and returns the code (Vita3K ret_net_errno behaviour). The calling thread's
    /// errno is written even before it ever asked for sceNetErrnoLoc: libnet's errno is per thread and always there, and
    /// ScePsp2Compat's connect() reads it only after a non-blocking sceNetConnect failed (EINPROGRESS); with the slot made
    /// on that first read, WebKit's first connection of a process saw errno 0 and gave up (Browser: C2-14919-4).</summary>
    int NetErr(int code)
    {
        uint slot = ErrnoSlot();
        if (slot != 0)
        {
            GuestMemory.W32(slot, (uint)(code & 0xFF));
        }

        return code;
    }

    /// <summary>int *sceNetErrnoLoc(void): the calling thread's errno (each guest thread has its own, as in libnet).</summary>
    [Hle]
    uint sceNetErrnoLoc() => ErrnoSlot();

    /// <summary>The current guest thread's errno word (made on first use; host callers without a thread share one).</summary>
    uint ErrnoSlot()
    {
        int threadId = Kernel.GuestThread.Current?.Uid ?? 0;
        lock (_errnoSlots)
        {
            if (_errnoSlots.TryGetValue(threadId, out uint slot))
            {
                return slot;
            }

            if (Emu?.Memory is not { } memory)
            {
                return 0;
            }

            slot = memory.Alloc(16, "net errno", MemoryRegion.User, 16);
            _errnoSlots[threadId] = slot;
            return slot;
        }
    }

    /// <summary>SceNetInitParam (0xC): +0 memory, +4 size, +8 flags.</summary>
    [Hle]
    int sceNetInit(uint param)
    {
        lock (_netLock)
        {
            if (_netInited) { Log.Warn("sceNetInit: already initialised"); return NetErr(EBUSY); }
            if (param == 0 || GuestMemory.R32(param) == 0 || (int)GuestMemory.R32(param + 4) < 0x4000 || GuestMemory.R32(param + 8) != 0)
                return NetErr(EINVAL);
            _netInited = true;
            return 0;
        }
    }

    [Hle]
    int sceNetTerm()
    {
        lock (_netLock)
        {
            if (!_netInited) return NetErr(ENOTINIT);
            _netInited = false;
            foreach (var s in _sockets.Values) { s.Closed = true; CloseHost(s); }
            foreach (var e in _epolls.Values) e.Destroyed = true;
            foreach (var d in _dumps.Values) d.Destroyed = true;
            _sockets.Clear(); _epolls.Clear(); _dumps.Clear(); _resolvers.Clear();
            Monitor.PulseAll(_netLock);
            return 0;
        }
    }

    // ------------------------------------------------------------------ sockets

    NetSocket? Sock(int s) => _sockets.GetValueOrDefault(s);

    [Hle]
    int sceNetSocket(string name, int domain, int type, int protocol)
    {
        lock (_netLock)
        {
            var s = new NetSocket { Id = _nextSock, Name = name, Domain = domain, Type = type, Protocol = protocol };
            if (Cfg.Real)
            {
                int r = RealCreate(s);
                if (r < 0) return r;
            }
            _nextSock++;
            _sockets[s.Id] = s;
            return s.Id;
        }
    }

    [Hle]
    int sceNetSocketClose(int s)
    {
        lock (_netLock)
        {
            if (!_sockets.Remove(s, out var so)) return NetErr(EBADF);
            so.Closed = true;
            CloseHost(so);
            foreach (var e in _epolls.Values) e.Entries.Remove(s);
            Monitor.PulseAll(_netLock);
            return 0;
        }
    }

    /// <summary>ksceNetClose(int s) (SceNetPsForDriver 0x21F4428D): SceNetPs 3.74 closes the socket as the syscall
    /// does (its close with the kernel flag).</summary>
    [Hle(Nid = 0x21F4428D, Library = "SceNetPsForDriver")]
    int ksceNetClose(int s)
    {
        return sceNetSocketCloseThroughEntry(s);
    }

    [Hle]
    int sceNetSocketAbort(int s, int flags)
    {
        lock (_netLock)
        {
            if (s < 0 || flags is < 0 or > 3) return NetErr(EINVAL);
            var so = Sock(s);
            if (so == null) return NetErr(EBADF);
            so.AbortGen++;
            if ((flags & 1) != 0) so.AbortRecvSticky = true;
            if ((flags & 2) != 0) so.AbortSendSticky = true;
            Monitor.PulseAll(_netLock);
            return 0;
        }
    }

    int CheckSock(int s) { lock (_netLock) return Sock(s) == null ? NetErr(EBADF) : 0; }

    /// <summary>Runs <paramref name="real"/> under the net lock for a socket with a host socket (real internet), else
    /// <paramref name="offline"/>; EBADF for an unknown socket.</summary>
    int OnSock(int s, Func<NetSocket, int> real, Func<NetSocket, int> offline)
    {
        lock (_netLock)
        {
            var so = Sock(s);
            if (so == null) return NetErr(EBADF);
            return so.Host != null ? real(so) : offline(so);
        }
    }

    [Hle]
    int sceNetShutdown(int s, int how) => OnSock(s, so =>
    {
        if (how is < 0 or > 2) return NetErr(EINVAL);
        try { so.Host!.Shutdown((System.Net.Sockets.SocketShutdown)how); return 0; }
        catch (System.Net.Sockets.SocketException e) { return SockErr(e.SocketErrorCode); }
    }, _ => 0);

    [Hle] int sceNetListen(int s, int backlog) => OnSock(s, so => RealListen(so, backlog), _ => 0);

    [Hle]
    int sceNetBind(int s, uint addr, uint len)
    {
        lock (_netLock)
        {
            var so = Sock(s);
            if (so == null) return NetErr(EBADF);
            if (addr == 0) return NetErr(EINVAL);
            if (so.Host != null) return RealBind(so, addr, len);
            so.Local = GuestMemory.Span(addr, (int)Math.Min(Math.Max(len, 16u), 16u)).ToArray();
            return 0;
        }
    }

    [Hle] int sceNetAccept(int s, uint addr, uint len) => OnSock(s, so => RealAccept(so, addr, len), _ => NetErr(ERR_NET_ENOTCONN));
    [Hle] int sceNetConnect(int s, uint addr, uint len) => OnSock(s, so => addr == 0 ? NetErr(EINVAL) : RealConnect(so, addr, len), _ => NetErr(ERR_NET_ENETUNREACH));

    [Hle]
    int sceNetSend(int s, uint buf, uint len, int flags) => OnSock(s,
        so => buf == 0 && len != 0 ? NetErr(EINVAL) : RealSend(so, GuestMemory.Span(buf, (int)Math.Min(len, 1u << 24)), flags, null),
        _ => NetErr(ERR_NET_ENOTCONN));

    [Hle]
    int sceNetSendto(int s, uint buf, uint len, int flags, uint to, uint tolen) => OnSock(s,
        so => buf == 0 && len != 0 ? NetErr(EINVAL) : RealSend(so, GuestMemory.Span(buf, (int)Math.Min(len, 1u << 24)), flags, ReadSockaddr(to, tolen)),
        _ => NetErr(ERR_NET_ENETUNREACH));

    /// <summary>SceNetMsghdr (0x1C): +0 name, +4 namelen, +8 iov, +C iovlen, +10 control, +14 controllen, +18 flags.</summary>
    [Hle]
    int sceNetSendmsg(int s, uint msg, int flags)
    {
        if (msg == 0 || (int)GuestMemory.R32(msg + 0xC) < 0) return NetErr(EINVAL);
        return OnSock(s, so => RealSendmsg(so, msg, flags), _ => NetErr(ERR_NET_ENETUNREACH));
    }

    /// <summary>Offline nothing ever arrives: non-blocking → EAGAIN; blocking → waits for SO_RCVTIMEO (EAGAIN), an abort
    /// (EINTR) or close (EBADF); a stream socket is never connected (ENOTCONN).</summary>
    /// <summary>The offline receive (caller holds the net lock).</summary>
    int ReceiveOffline(NetSocket so, int flags)
    {
        if (so.Type is SOCK_STREAM or SOCK_STREAM_P2P) return NetErr(ERR_NET_ENOTCONN);
        if (so.AbortRecvSticky) return NetErr(EINTR);
        if (so.Nbio || (flags & MSG_DONTWAIT) != 0) return NetErr(EAGAIN);
        int gen = so.AbortGen;
        int w = Block(() => so.Closed || so.AbortGen != gen, so.RcvTimeoUs == 0 ? null : so.RcvTimeoUs, "net recv");
        if (so.AbortGen != gen) return NetErr(EINTR); // before the close: see WaitSocket
        if (so.Closed) return NetErr(EBADF);
        return NetErr(w == SceError.WAIT_TIMEOUT ? EAGAIN : EINTR);
    }

    [Hle(Cost = HleCost.SchedulerWait)]
    int sceNetRecv(int s, uint buf, uint len, int flags) => OnSock(s,
        so => buf == 0 && len != 0 ? NetErr(EINVAL) : RealReceive(so, buf, len, flags, 0, 0), so => ReceiveOffline(so, flags));

    [Hle(Cost = HleCost.SchedulerWait)]
    int sceNetRecvfrom(int s, uint buf, uint len, int flags, uint from, uint fromlen) => OnSock(s,
        so => buf == 0 && len != 0 ? NetErr(EINVAL) : RealReceive(so, buf, len, flags, from, fromlen), so => ReceiveOffline(so, flags));

    [Hle(Cost = HleCost.SchedulerWait)]
    int sceNetRecvmsg(int s, uint msg, int flags)
    {
        if (msg == 0) return NetErr(EINVAL);
        return OnSock(s, so => RealRecvmsg(so, msg, flags), so =>
        {
            int r = ReceiveOffline(so, flags);
            GuestMemory.W32(msg + 0x18, 0);
            return r;
        });
    }

    [Hle]
    int sceNetSetsockopt(int s, int level, int optname, uint optval, uint optlen)
    {
        lock (_netLock)
        {
            if (Sock(s) == null)
            {
                return NetErr(EBADF);
            }

            if (optval == 0 || optlen < 4)
            {
                return NetErr(EINVAL);
            }

            return SetSocketOption(s, level, optname, GuestMemory.ReadSpan(optval, (int)Math.Min(optlen, 256u)).ToArray());
        }
    }

    /// <summary>Sets an option of socket <paramref name="s"/> from <paramref name="bytes"/> (at least 4 bytes; also the
    /// kernel's own sockets, whose option values are not in guest memory).</summary>
    int SetSocketOption(int s, int level, int optname, byte[] bytes)
    {
        lock (_netLock)
        {
            var so = Sock(s);
            if (so == null)
            {
                return NetErr(EBADF);
            }

            if (level == SOL_SOCKET)
            {
                uint v = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
                switch (optname)
                {
                    case SO_NBIO: so.Nbio = v != 0; break;
                    case SO_RCVTIMEO: so.RcvTimeoUs = v; break;
                    case SO_SNDTIMEO: so.SndTimeoUs = v; break;
                }
            }
            if (so.Host != null) RealSetsockopt(so, level, optname, bytes);
            so.Options[(level, optname)] = bytes;
            return 0;
        }
    }

    [Hle]
    int sceNetGetsockopt(int s, int level, int optname, uint optval, uint optlen)
    {
        lock (_netLock)
        {
            var so = Sock(s);
            if (so == null) return NetErr(EBADF);
            if (optval == 0 || optlen == 0) return NetErr(EINVAL);
            uint cap = GuestMemory.R32(optlen);
            byte[] v;
            if (level == SOL_SOCKET && optname == SO_TYPE) v = BitConverter.GetBytes(so.Type);
            else if (level == SOL_SOCKET && optname == SO_NBIO) v = BitConverter.GetBytes(so.Nbio ? 1 : 0);
            else if (so.Host != null && RealGetsockopt(so, level, optname) is { } live) v = live;
            else if (!so.Options.TryGetValue((level, optname), out v!)) v = new byte[4];
            int n = (int)Math.Min(cap, (uint)v.Length);
            v.AsSpan(0, n).CopyTo(GuestMemory.Span(optval, n));
            GuestMemory.W32(optlen, (uint)n);
            return 0;
        }
    }

    [Hle]
    int sceNetGetsockname(int s, uint addr, uint len)
    {
        lock (_netLock)
        {
            var so = Sock(s);
            if (so == null) return NetErr(EBADF);
            if (addr == 0) return NetErr(EINVAL);
            if (so.Host != null) { WriteSockaddr(addr, len, LocalOf(so.Host)); return 0; }
            GuestMemory.Fill(addr, 0, 16);
            if (so.Local != null) so.Local.CopyTo(GuestMemory.Span(addr, so.Local.Length));
            else { GuestMemory.Write<byte>(addr, 16); GuestMemory.Write<byte>(addr + 1, 2); } // AF_INET, any address
            if (len != 0) GuestMemory.W32(len, 16);
            return 0;
        }
    }

    [Hle]
    int sceNetGetpeername(int s, uint name, uint namelen)
    {
        lock (_netLock)
        {
            var so = Sock(s);
            if (so == null) return NetErr(EBADF);
            if (name == 0 || namelen == 0) return NetErr(EINVAL);
            if (so.Host != null && (so.StreamConnected || so.Host.SocketType != System.Net.Sockets.SocketType.Stream) && RemoteOf(so.Host) is { } peer)
            {
                WriteSockaddr(name, namelen, peer);
                return 0;
            }
            return NetErr(ERR_NET_ENOTCONN);
        }
    }

    [Hle] int sceNetGetSockInfo(int s, uint info, int n, int flags) => 0;

    /// <summary>SceNetFdSet (0x80): bit id set for every open socket id &lt; 1024. Returns the number of sockets.</summary>
    [Hle]
    int sceNetGetSockIdInfo(uint fds, int sockinfoflags, int flags)
    {
        if (fds == 0) return NetErr(EINVAL);
        lock (_netLock)
        {
            GuestMemory.Fill(fds, 0, 0x80);
            int n = 0;
            foreach (int id in _sockets.Keys)
            {
                if (id >= 1024) continue;
                uint w = fds + (uint)(id >> 5) * 4;
                GuestMemory.W32(w, GuestMemory.R32(w) | 1u << (id & 31));
                n++;
            }
            return n;
        }
    }

    // ------------------------------------------------------------------ epoll

    [Hle]
    int sceNetEpollCreate(string name, int flags)
    {
        lock (_netLock)
        {
            var e = new NetEpoll { Id = _nextEpoll++, Name = name };
            _epolls[e.Id] = e;
            return e.Id;
        }
    }

    [Hle]
    int sceNetEpollDestroy(int eid)
    {
        lock (_netLock)
        {
            if (!_epolls.Remove(eid, out var e)) return NetErr(EBADF);
            e.Destroyed = true;
            Monitor.PulseAll(_netLock);
            return 0;
        }
    }

    /// <summary>SceNetEpollEvent (0x20): +0 events, +4 reserved, +8 system[4], +0x18 data (8 bytes).</summary>
    [Hle]
    int sceNetEpollControl(int eid, int op, int id, uint ev)
    {
        lock (_netLock)
        {
            if (!_epolls.TryGetValue(eid, out var e)) return NetErr(EBADF);
            switch (op)
            {
                case 1: // ADD
                    if (ev == 0) return NetErr(EINVAL);
                    if (!_sockets.ContainsKey(id) && !_resolvers.ContainsKey(id)) return NetErr(EBADF);
                    if (e.Entries.ContainsKey(id)) return NetErr(EEXIST);
                    e.Entries[id] = (GuestMemory.R32(ev), GuestMemory.Read<ulong>(ev + 0x18));
                    return 0;
                case 2: // MOD
                    if (ev == 0) return NetErr(EINVAL);
                    if (!e.Entries.ContainsKey(id)) return NetErr(ENOENT);
                    e.Entries[id] = (GuestMemory.R32(ev), GuestMemory.Read<ulong>(ev + 0x18));
                    return 0;
                case 3: // DEL
                    return e.Entries.Remove(id) ? 0 : NetErr(ENOENT);
                default:
                    return NetErr(EINVAL);
            }
        }
    }

    /// <summary>Timeout in microseconds; negative = forever, 0 = poll. Offline no registered socket ever becomes ready,
    /// so the wait ends on timeout (0 events) or on abort/destroy (EINTR).</summary>
    [Hle("sceNetEpollWait", Cost = HleCost.SchedulerWait)]
    [Hle("sceNetEpollWaitCB", Cost = HleCost.SchedulerWait, CallbackWait = true)]
    int sceNetEpollWait(int eid, uint events, int maxevents, int timeout)
    {
        lock (_netLock)
        {
            if (!_epolls.TryGetValue(eid, out var e)) return NetErr(EBADF);
            if (maxevents <= 0 || events == 0) return NetErr(EINVAL);
            if (e.AbortSticky) return NetErr(EINTR);
            if (e.Entries.Keys.Any(id => _sockets.TryGetValue(id, out var s) && s.Host != null)) return RealEpollWait(e, events, maxevents, timeout);
            if (timeout == 0) return 0;
            int gen = e.AbortGen;
            int w = Block(() => e.Destroyed || e.AbortGen != gen, timeout < 0 ? null : timeout, "net epoll");
            if (e.Destroyed || e.AbortGen != gen) return NetErr(EINTR);
            return w == SceError.WAIT_TIMEOUT ? 0 : NetErr(EINTR);
        }
    }

    [Hle]
    int sceNetEpollAbort(int eid, int flags)
    {
        lock (_netLock)
        {
            if (!_epolls.TryGetValue(eid, out var e)) return NetErr(EBADF);
            if (flags is < 0 or > 1) return NetErr(EINVAL);
            e.AbortGen++;
            if (flags == 1) e.AbortSticky = true;
            Monitor.PulseAll(_netLock);
            return 0;
        }
    }

    // ------------------------------------------------------------------ resolver (no DNS offline; the host's with real internet)

    [Hle]
    int sceNetResolverCreate(string name, uint param, int flags)
    {
        lock (_netLock)
        {
            int id = _nextResolver++ | 0x10000;
            _resolvers[id] = new Resolver { Id = id };
            return id;
        }
    }

    [Hle]
    int sceNetResolverDestroy(int rid)
    {
        lock (_netLock)
        {
            if (!_resolvers.Remove(rid)) return NetErr(EBADF);
            Monitor.PulseAll(_netLock); // a lookup in progress ends with EBADF
            return 0;
        }
    }

    /// <summary>int sceNetResolverStartNtoa(int rid, const char *hostname, SceNetInAddr *addr, int timeout, int retry,
    /// int flags). Offline: RESOLVER_ENODNS. Real internet: the host's DNS (IPv4), blocked hosts fail with
    /// RESOLVER_ENOHOST; the timeout is taken as microseconds per try (clamped to 1-30 s, 10 s when 0).</summary>
    [Hle]
    int sceNetResolverStartNtoa(int rid, string host, uint addr, int timeout, int retry, int flags)
    {
        lock (_netLock)
        {
            if (!_resolvers.TryGetValue(rid, out var r)) return NetErr(EBADF);
            if (!Cfg.Real) { r.LastError = RESOLVER_ENODNS; return NetErr(RESOLVER_ENODNS); }
            return RealResolveName(r, host, addr, timeout, retry);
        }
    }

    [Hle]
    int sceNetResolverStartAton(int rid, uint addr, uint host, int len, int timeout, int retry, int flags)
    {
        lock (_netLock)
        {
            if (!_resolvers.TryGetValue(rid, out var r)) return NetErr(EBADF);
            if (!Cfg.Real) { r.LastError = RESOLVER_ENODNS; return NetErr(RESOLVER_ENODNS); }
            return RealResolveAddr(r, addr, host, len, timeout, retry);
        }
    }

    [Hle]
    int sceNetResolverGetError(int rid, Ptr<int> err)
    {
        lock (_netLock)
        {
            if (!_resolvers.TryGetValue(rid, out var r)) return NetErr(EBADF);
            err.TrySet(Cfg.Real ? r.LastError : RESOLVER_ENODNS);
            return 0;
        }
    }

    [Hle]
    int sceNetResolverAbort(int rid, int flags)
    {
        if (flags is < 0 or > 3) return NetErr(EINVAL);
        lock (_netLock)
        {
            if (!_resolvers.TryGetValue(rid, out var r)) return NetErr(EBADF);
            r.AbortGen++;
            Monitor.PulseAll(_netLock);
            return 0;
        }
    }

    // ------------------------------------------------------------------ DNS / misc

    /// <summary>SceNetDnsInfo (8): dns_addr[2], the process's own DNS servers over the stack's (libnet.suprx 3.74: needs
    /// sceNetInit; flags 0; NULL clears them, a first address 0 is EINVAL). Offline the resolver fails anyway.</summary>
    [Hle]
    int sceNetSetDnsInfo(uint info, int flags)
    {
        if (!Initialized)
        {
            return NetErr(ENOTINIT);
        }

        if (flags != 0 || (info != 0 && GuestMemory.R32(info) == 0))
        {
            return NetErr(EINVAL);
        }

        lock (_netLock)
        {
            _dns0 = info == 0 ? 0 : GuestMemory.R32(info);
            _dns1 = info == 0 ? 0 : GuestMemory.R32(info + 4);
        }

        return 0;
    }

    [Hle] int sceNetClearDnsCache(int flags) => flags != 0 ? NetErr(EINVAL) : 0;
    [Hle] ulong sceNetHtonll(ulong v) => BinaryPrimitives.ReverseEndianness(v);
    [Hle] ulong sceNetNtohll(ulong v) => BinaryPrimitives.ReverseEndianness(v);

    [Hle]
    int sceNetShowIfconfig(uint p, int b)
    {
        Log.Info("net: wlan0 inet 192.168.0.10 netmask 255.255.255.0 mtu 1500 (offline)");
        return 0;
    }

    [Hle] int sceNetShowRoute() { Log.Info("net: default via 192.168.0.1 dev wlan0 (offline)"); return 0; }

    /// <summary>"xx:xx:xx:xx:xx:xx" (lower-case hex) + NUL.</summary>
    [Hle]
    int sceNetEtherNtostr(uint n, uint str, uint len)
    {
        if (!_netInited) return NetErr(ENOTINIT);
        if (n == 0 || str == 0 || len < 18) return NetErr(EINVAL);
        var b = GuestMemory.Span(n, 6);
        GuestMemory.WriteCString(str, $"{b[0]:x2}:{b[1]:x2}:{b[2]:x2}:{b[3]:x2}:{b[4]:x2}:{b[5]:x2}", 18);
        return 0;
    }

    [Hle]
    int sceNetEtherStrton(uint str, uint n)
    {
        if (!_netInited) return NetErr(ENOTINIT);
        if (str == 0 || n == 0) return NetErr(EINVAL);
        var parts = GuestMemory.ReadCString(str, 64).Split(':');
        if (parts.Length != 6) return NetErr(EINVAL);
        Span<byte> mac = stackalloc byte[6];
        for (int i = 0; i < 6; i++)
            if (parts[i].Length is < 1 or > 2 || !byte.TryParse(parts[i], System.Globalization.NumberStyles.AllowHexSpecifier, null, out mac[i]))
                return NetErr(EINVAL);
        mac.CopyTo(GuestMemory.Span(n, 6));
        return 0;
    }

    // ------------------------------------------------------------------ packet dump (no traffic offline)

    const int DUMP_DONTWAIT = 0x20;

    [Hle]
    int sceNetDumpCreate(string name, int len, int flags)
    {
        if (len <= 0) return NetErr(EINVAL);
        lock (_netLock)
        {
            var d = new NetDump { Id = _nextDump++ };
            _dumps[d.Id] = d;
            return d.Id;
        }
    }

    [Hle]
    int sceNetDumpRead(int id, uint buf, int len, uint pflags)
    {
        lock (_netLock)
        {
            if (!_dumps.TryGetValue(id, out var d)) return NetErr(EBADF);
            if (buf == 0 || len <= 0) return NetErr(EINVAL);
            int f = pflags != 0 ? (int)GuestMemory.R32(pflags) : 0;
            if (d.AbortSticky) return NetErr(EINTR);
            if ((f & DUMP_DONTWAIT) != 0) return NetErr(EAGAIN);
            int gen = d.AbortGen;
            Block(() => d.Destroyed || d.AbortGen != gen, null, "net dump");
            return NetErr(d.Destroyed ? EBADF : EINTR);
        }
    }

    [Hle]
    int sceNetDumpAbort(int id, int flags)
    {
        lock (_netLock)
        {
            if (!_dumps.TryGetValue(id, out var d)) return NetErr(EBADF);
            d.AbortGen++;
            if ((flags & 1) != 0) d.AbortSticky = true;
            Monitor.PulseAll(_netLock);
            return 0;
        }
    }

    [Hle]
    int sceNetDumpDestroy(int id)
    {
        lock (_netLock)
        {
            if (!_dumps.Remove(id, out var d)) return NetErr(EBADF);
            d.Destroyed = true;
            Monitor.PulseAll(_netLock);
            return 0;
        }
    }

    // ------------------------------------------------------------------ network emulation (stored per interface)

    /// <summary>SceNetEmulationParam is 0x200 bytes; flags 1 = eth0, 2 = wlan0.</summary>
    [Hle]
    [Hle("NID_DF815D48", Nid = 0xDF815D48, Library = "SceNetInternal")] // same entry as sceNetEmulationSet in libnet.suprx 3.74
    int sceNetEmulationSet(uint param, int flags)
    {
        if (param == 0 || flags is not (1 or 2)) return NetErr(EINVAL);
        GuestMemory.Span(param, 0x200).CopyTo(_emulation[flags - 1]);
        return 0;
    }

    [Hle]
    [Hle("NID_6273AF23", Nid = 0x6273AF23, Library = "SceNetInternal")] // same entry as sceNetEmulationGet in libnet.suprx 3.74
    int sceNetEmulationGet(uint param, int flags)
    {
        if (param == 0 || flags is not (1 or 2)) return NetErr(EINVAL);
        _emulation[flags - 1].CopyTo(GuestMemory.Span(param, 0x200));
        return 0;
    }

    // ------------------------------------------------------------------ SceNetCtl additions

    const int NETCTL_NOT_INITIALIZED = unchecked((int)0x80412101), NETCTL_NOT_TERMINATED = unchecked((int)0x80412102),
        NETCTL_INVALID_SIZE = unchecked((int)0x80412111), NETCTL_UNKNOWN_DEVICE = unchecked((int)0x80412188);
    bool _netctlInited;
    readonly long _netctlResetTick = DateTime.UtcNow.Ticks / 10 + 62135596800000000L; // SceRtcTick (µs since 0001-01-01)

    [Hle]
    int sceNetCtlInit()
    {
        if (_netctlInited) { Log.Warn("sceNetCtlInit: already initialised"); return NETCTL_NOT_TERMINATED; }
        _netctlInited = true;
        return 0;
    }

    [Hle]
    void sceNetCtlTerm()
    {
        _netctlInited = false;
        lock (_inetCallbacks) { _inetCallbacks.Clear(); _adhocCallbacks.Clear(); _sysCallbacks1.Clear(); _sysCallbacks2.Clear(); _sysCallbacks3.Clear(); _sysCallbacks4.Clear(); }
    }

    [Hle]
    int sceNetCtlAdhocGetResult(int eventType, Ptr<int> errorCode)
    {
        if (!_netctlInited) return NETCTL_NOT_INITIALIZED;
        if (errorCode.IsNull) return ERR_NETCTL_INVALID_ADDR;
        errorCode.Value = 0; // disconnected without a specific error
        return 0;
    }

    /// <summary>Offline no ad hoc peer is ever visible: *buflen = 0.</summary>
    [Hle]
    int sceNetCtlAdhocGetPeerList(uint buflen, uint buf)
    {
        if (!_netctlInited) return NETCTL_NOT_INITIALIZED;
        if (buflen == 0) return ERR_NETCTL_INVALID_ADDR;
        GuestMemory.W32(buflen, 0);
        return 0;
    }

    /// <summary>SceNetCtlIfStat (0x40): +0 size (caller), +4 totalSec, +8 txBytes, +10 rxBytes, +18 resetTick, +20 reserved.</summary>
    [Hle]
    int sceNetCtlGetIfStat(int device, uint ifstat)
    {
        if (!_netctlInited) return NETCTL_NOT_INITIALIZED;
        if (ifstat == 0) return ERR_NETCTL_INVALID_ADDR;
        if (GuestMemory.R32(ifstat) != 0x40) return NETCTL_INVALID_SIZE;
        if (device is < 0 or > 1) return NETCTL_UNKNOWN_DEVICE;
        GuestMemory.Fill(ifstat + 4, 0, 0x3C);
        GuestMemory.Write(ifstat + 0x18, _netctlResetTick);
        return 0;
    }

    // The system-software side of libnetctl (vs0:sys/external/libnetctl.suprx, FW 3.74), NIDs without public names.
    // The library checks its own initialisation and the pointers, then asks the shell's netctl service over IPC; the
    // answers below follow the HLE connection model above (a LAN with an IP address, no ad hoc network).

    const int NETCTL_INVALID_ARG = unchecked((int)0x80412186), NETCTL_SSID_TOO_LONG = unchecked((int)0x80412190),
        NETCTL_TOO_MANY_SSIDS = unchecked((int)0x80412191);
    uint _netctlServiceTable;
    readonly Dictionary<int, NetCallback> _sysCallbacks1 = new(), _sysCallbacks2 = new();

    /// <summary>(const void *handlers): the shell, which hosts the netctl service, gives libnetctl its own handler
    /// table so that its calls skip the IPC. HLE answers those calls itself: the table is only kept.</summary>
    [Hle("sceNetCtl_C61F3E96", Nid = 0xC61F3E96, Library = "SceNetCtl")]
    int sceNetCtlSetServiceHandlers(uint table)
    {
        if (table == 0) return ERR_NETCTL_INVALID_ADDR;
        _netctlServiceTable = table;
        return 0;
    }

    /// <summary>(int code, SceNetCtlInfo *info): the same IPC request (0x2000B) as sceNetCtlInetGetInfo.</summary>
    [Hle("sceNetCtl_C33D7374", Nid = 0xC33D7374, Library = "SceNetCtl")]
    int sceNetCtlInetGetInfoSys(int code, uint info)
    {
        if (!_netctlInited) return NETCTL_NOT_INITIALIZED;
        if (info == 0) return ERR_NETCTL_INVALID_ADDR;
        return sceNetCtlInetGetInfoThroughEntry(code, info);
    }

    /// <summary>libnetctl keeps six callback lists (8 slots each, the slot index is the id). The infrastructure and ad
    /// hoc ones are above; NID_AC326DB7 and NID_713394C0 register into two more that only the system software uses, for
    /// events of the shell's service that never happen here (the connection state does not change).</summary>
    int RegisterSysCallback(int list, uint func, uint arg, uint cid)
    {
        if (!_netctlInited) return NETCTL_NOT_INITIALIZED;
        if (func == 0 || cid == 0) return ERR_NETCTL_INVALID_ADDR;
        lock (_inetCallbacks)
        {
            var t = SysList(list);
            for (int i = 0; i < 8; i++)
                if (!t.ContainsKey(i))
                {
                    t[i] = new NetCallback { Func = func, Arg = arg, Notified = true };
                    GuestMemory.W32(cid, (uint)i);
                    return 0;
                }
            return ERR_NETCTL_CALLBACK_MAX;
        }
    }

    [Hle("sceNetCtl_AC326DB7", Nid = 0xAC326DB7, Library = "SceNetCtl")]
    int sceNetCtlRegisterCallbackSys1(uint func, uint arg, uint cid) => RegisterSysCallback(0, func, arg, cid);
    [Hle("sceNetCtl_713394C0", Nid = 0x713394C0, Library = "SceNetCtl")]
    int sceNetCtlRegisterCallbackSys2(uint func, uint arg, uint cid) => RegisterSysCallback(1, func, arg, cid);

    int NetCtlOut(uint p, uint value)
    {
        if (!_netctlInited) return NETCTL_NOT_INITIALIZED;
        if (p == 0) return ERR_NETCTL_INVALID_ADDR;
        GuestMemory.W32(p, value);
        return 0;
    }

    /// <summary>(int *state): the service's raw infrastructure state (IPC 0x2000E, handler slot 2), which
    /// sceNetCtlInetGetState maps 0,1-2,3,4,5 to 0,1,2,3,2: IP obtained is raw 4.</summary>
    [Hle("sceNetCtl_E8E8DF18", Nid = 0xE8E8DF18, Library = "SceNetCtl")]
    int sceNetCtlInetGetRawState(uint state) => NetCtlOut(state, 4);

    /// <summary>(int *state): the raw ad hoc state (IPC 0x20022, handler slot 5): 0, no ad hoc network.</summary>
    [Hle("sceNetCtl_0CC36330", Nid = 0x0CC36330, Library = "SceNetCtl")]
    int sceNetCtlAdhocGetRawState(uint state) => NetCtlOut(state, 0);

    /// <summary>(int *state): IPC 0x20018 (handler slot 17): a service state the shell reports as 1..3; 1 while that
    /// part of the service is idle, which it always is here (Settings reads it before its Wi-Fi pages).</summary>
    [Hle("sceNetCtl_147B054C", Nid = 0x147B054C, Library = "SceNetCtl")]
    int sceNetCtlGetServiceState(uint state) => NetCtlOut(state, 1);

    /// <summary>(int a, int b): IPC 0x20034 with two ints and no output (Email and the Browser call it at start with
    /// two uids); the service refuses negative values.</summary>
    [Hle("sceNetCtl_777FE4C2", Nid = 0x777FE4C2, Library = "SceNetCtl")]
    int sceNetCtlNotifyApp(int a, int b)
    {
        if (!_netctlInited) return NETCTL_NOT_INITIALIZED;
        return (a | b) < 0 ? NETCTL_INVALID_ARG : 0;
    }

    /// <summary>(void): IPC 0x2002B without arguments (initial setup).</summary>
    [Hle("sceNetCtl_719DD1DA", Nid = 0x719DD1DA, Library = "SceNetCtl")]
    int sceNetCtlSysRequest2B() => _netctlInited ? 0 : NETCTL_NOT_INITIALIZED;

    /// <summary>(const char *ssids[], int count, const void *param 0x38): Settings hands the service up to 10 SSIDs
    /// (32 characters each) with an optional parameter block. The library's checks, then nothing to scan.</summary>
    [Hle("sceNetCtl_6A56FC3A", Nid = 0x6A56FC3A, Library = "SceNetCtl")]
    int sceNetCtlSetSsidList(uint ssids, int count, uint param)
    {
        if (!_netctlInited)
        {
            return NETCTL_NOT_INITIALIZED;
        }

        if (ssids == 0 && count != 0)
        {
            return ERR_NETCTL_INVALID_ADDR;
        }

        if ((uint)count > 10)
        {
            return NETCTL_TOO_MANY_SSIDS;
        }

        for (int i = 0; i < count; i++)
        {
            uint ssid = GuestMemory.R32(ssids + (uint)i * 4);
            if (ssid != 0 && GuestMemory.ReadCString(ssid, 0x22).Length >= 0x21)
            {
                return NETCTL_SSID_TOO_LONG;
            }
        }

        TryStartSyntheticScan(); // with a location source the emulated Wi-Fi sees the synthetic networks (NetCtl.WifiScan.cs)
        return 0;
    }

    /// <summary>(int kind 1..7) / (int kind 1..3): no IPC: libnetctl turns the kind into a SceShellSvc feature bit
    /// (9, 1, 3, 5, 7, 11, 13 / 19, 15, 17) and passes it to SceShellSvc NID_1FAB9A1E (the real libshellsvc, loaded
    /// for the system software); other kinds return 0 without a call.</summary>
    [Hle("sceNetCtl_AB1462C5", Nid = 0xAB1462C5, Library = "SceNetCtl")]
    int sceNetCtlShellFeature(int kind) => ShellSvcFeature(kind is >= 1 and <= 7 ? new[] { 9, 1, 3, 5, 7, 11, 13 }[kind - 1] : 0);
    [Hle("sceNetCtl_BC0563A0", Nid = 0xBC0563A0, Library = "SceNetCtl")]
    int sceNetCtlShellFeature2(int kind) => ShellSvcFeature(kind is >= 1 and <= 3 ? new[] { 19, 15, 17 }[kind - 1] : 0);

    int ShellSvcFeature(int bit)
    {
        if (bit == 0) return 0;
        if (!Emu.Linker.TryGetFunctionExport(0x1FAB9A1E, out uint fn) || Kernel.GuestThread.Current is not { } t) return 0;
        return (int)t.CallGuest(fn, (uint)bit);
    }

    /// <summary>Wi-Fi console: no cellular download limit.</summary>
    [Hle]
    int sceNetCtlGetPhoneMaxDownloadableSize(uint maxSize)
    {
        if (!_netctlInited) return NETCTL_NOT_INITIALIZED;
        if (maxSize == 0) return ERR_NETCTL_INVALID_ADDR;
        GuestMemory.Write(maxSize, long.MaxValue);
        return 0;
    }
}
