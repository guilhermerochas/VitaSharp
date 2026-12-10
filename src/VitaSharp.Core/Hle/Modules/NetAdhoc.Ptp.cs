using System.Buffers.Binary;
using VitaSharp.Core.Host;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// ScePspnetAdhoc PTP (stream) sockets, socket polling, the socket statistics and the control library's peer queries
/// (pspnet_adhoc.suprx FW 3.74). FW 3.74 runs PTP in the library over its raw socket of EtherType 0x88C8, as PDP; here
/// over the host's ad hoc medium (<see cref="AdhocMediumFrames"/>): a connect sends SYN to the peer's port (resent every
/// rexmt_int until the timeout, so the peer may start listening later), the listener queues it up to its backlog and
/// sceNetAdhocPtpAccept makes the connected socket and answers SYN-ACK; then the data is a byte stream with a window
/// the size of the peer's receive buffer (a send takes what fits, *len says how much), every data frame is acknowledged
/// on arrival (sceNetAdhocPtpFlush waits for that) and every read frees window; data not acknowledged goes again every
/// rexmt_int, up to rexmt_cnt times, then the connection drops (<see cref="RetransmitPtp"/>). Closing sends FIN: the
/// peer's receive drains what is left, then DISCONNECTED. With no medium (ad hoc off) no peer ever answers: a connect
/// or an accept times out (WOULD_BLOCK when non-blocking), a socket that never connected cannot send or receive (NOT_CONNECTED).
/// The PSP's own on-air PTP header is not reproduced (it matters only to talk with a real PSP or Vita).
/// </summary>
public sealed partial class NetAdhoc
{
    const int ERR_NOT_ENOUGH_SPACE = unchecked((int)0x80410706), ERR_NOT_CONNECTED = unchecked((int)0x8041070B),
        ERR_DISCONNECTED = unchecked((int)0x8041070C), ERR_NOT_OPENED = unchecked((int)0x8041070D),
        ERR_NOT_LISTENED = unchecked((int)0x8041070E), ERR_NO_ENTRY = unchecked((int)0x80410716),
        ERR_MISALIGNED = unchecked((int)0x8041071D);
    const int PtpStateClosed = 0, PtpStateListen = 1, PtpStateSynSent = 2, PtpStateEstablished = 4;

    /// <summary>sceNetAdhocPollSocket events (pspnet_adhoc): the requested ones and the error ones always reported.</summary>
    const int PollSend = 0x1, PollRecv = 0x2, PollConnect = 0x4, PollAccept = 0x8, PollFlush = 0x10,
        PollDelete = 0x200, PollAlert = 0x400, PollDisconnect = 0x800, PollErrors = 0xF00;

    /// <summary>A connection request heard by a listening socket and not accepted yet.</summary>
    sealed record PtpRequest(byte[] Peer, ushort PeerPort, uint PeerBufferSize);

    [GenerateSnapshot]
    sealed partial class PtpSocket
    {
        public ushort Port, PeerPort;
        public byte[] Peer = new byte[6];
        public uint BufferSize;
        public int State;
        public uint AlertFlags;
        public bool Deleted;
        [SnapshotMissing(int.MaxValue)] // states of builds before it: the listener took every request (no backlog)
        public int Backlog;

        [SnapshotMissing(0u)] // states of builds before it: 0 = the module's default interval (DefaultRetransmitUs)
        public uint RetransmitUs;

        [SnapshotMissing(0)] // states of builds before it: 0 = the module's default count (DefaultRetransmitCount)
        public int RetransmitCount;

        // the connection (in flight on the network: not kept in save states, as the PDP inboxes)

        /// <summary>The peer's receive buffer: the send window.</summary>
        [SnapshotIgnore]
        public uint PeerBufferSize;

        /// <summary>Bytes sent, bytes the peer acknowledged receiving, bytes the peer's game read.</summary>
        [SnapshotIgnore]
        public uint Sent, Delivered, PeerRead;

        /// <summary>Bytes received in order and not read yet.</summary>
        [SnapshotIgnore]
        public List<byte> Received = new();

        /// <summary>Bytes received in order since the connection began (the next data frame's expected offset).</summary>
        [SnapshotIgnore]
        public uint ReceivedTotal;

        /// <summary>The peer closed the connection (FIN) and everything it sent before has arrived.</summary>
        [SnapshotIgnore]
        public bool PeerClosed;

        /// <summary>The stream offset the peer's FIN ends at (-1: no FIN yet).</summary>
        [SnapshotIgnore]
        public long PeerFinAt = -1;

        /// <summary>The listening socket's connection requests.</summary>
        [SnapshotIgnore]
        public Queue<PtpRequest> Pending = new();

        /// <summary>The bytes sent and not acknowledged yet (stream offsets Delivered to Sent): what a resend sends.</summary>
        [SnapshotIgnore]
        public List<byte> Unconfirmed = new();

        /// <summary>When (<see cref="PtpClockUs"/>) the unacknowledged data was last sent or last acknowledged in part.</summary>
        [SnapshotIgnore]
        public long LastSendUs;

        /// <summary>Resends since the peer last acknowledged new data (the connection drops past rexmt_cnt).</summary>
        [SnapshotIgnore]
        public int Retries;

        /// <summary>Data frames sent again, for the F8 capture.</summary>
        [SnapshotIgnore]
        public long ResentFrames;

        public uint Unacknowledged => Sent - Delivered;

        public uint Window => PeerBufferSize > Sent - PeerRead ? PeerBufferSize - (Sent - PeerRead) : 0;
    }

    [SnapshotMissing] // states of builds before it: no PTP sockets
    readonly Dictionary<int, PtpSocket> _ptp = new();

    int NewSocketId()
    {
        int id = 1;
        while (_pdp.ContainsKey(id) || _ptp.ContainsKey(id))
        {
            id++;
        }

        return id;
    }

    ushort FreePort(ushort port)
    {
        if (port != 0)
        {
            return port;
        }

        port = 0x8000;
        while (_pdp.Values.Any(s => s.Port == port) || _ptp.Values.Any(s => s.Port == port))
        {
            port++;
        }

        return port;
    }

    /// <summary>(const SceNetEtherAddr *saddr, SceUShort16 sport, const SceNetEtherAddr *daddr, SceUShort16 dport,
    /// unsigned int bufsize, unsigned int rexmt_int, int rexmt_cnt, int flag): a socket that will connect to the peer.</summary>
    [Hle]
    int sceNetAdhocPtpOpen(uint saddr, uint sport, uint daddr, uint dport, uint bufsize, uint rexmtInt, int rexmtCnt, int flag)
    {
        if (saddr == 0 || flag != 0)
        {
            return ERR_INVALID_ARG;
        }

        lock (_lock)
        {
            if (!_inited)
            {
                return ERR_NOT_INITIALIZED;
            }

            if (daddr == 0)
            {
                return ERR_INVALID_ADDR;
            }

            if ((ushort)dport == 0)
            {
                return ERR_INVALID_PORT;
            }

            if (bufsize == 0)
            {
                return ERR_NOT_ENOUGH_SPACE;
            }

            ushort port = FreePort((ushort)sport);
            if (_ptp.Values.Any(s => s.Port == port && s.State == PtpStateListen))
            {
                return ERR_PORT_IN_USE;
            }

            int id = NewSocketId();
            if (id > MaxSockets)
            {
                return ERR_SOCKET_ID_NOT_AVAIL;
            }

            var socket = new PtpSocket
            {
                Port = port,
                PeerPort = (ushort)dport,
                BufferSize = bufsize,
                State = PtpStateClosed,
                RetransmitUs = rexmtInt,
                RetransmitCount = rexmtCnt,
            };
            GuestMemory.ReadSpan(daddr, 6).CopyTo(socket.Peer);
            _ptp[id] = socket;
            ListenToMedium();
            return id;
        }
    }

    /// <summary>(const SceNetEtherAddr *saddr, SceUShort16 sport, unsigned int bufsize, unsigned int rexmt_int, int
    /// rexmt_cnt, int backlog, int flag): a listening socket; up to backlog requests wait for an accept.</summary>
    [Hle]
    int sceNetAdhocPtpListen(uint saddr, uint sport, uint bufsize, uint rexmtInt, int rexmtCnt, int backlog, int flag)
    {
        if (saddr == 0 || flag != 0)
        {
            return ERR_INVALID_ARG;
        }

        lock (_lock)
        {
            if (!_inited)
            {
                return ERR_NOT_INITIALIZED;
            }

            if (bufsize == 0)
            {
                return ERR_NOT_ENOUGH_SPACE;
            }

            ushort port = FreePort((ushort)sport);
            if (_ptp.Values.Any(s => s.Port == port) || _pdp.Values.Any(s => s.Port == port))
            {
                return ERR_PORT_IN_USE;
            }

            int id = NewSocketId();
            if (id > MaxSockets)
            {
                return ERR_SOCKET_ID_NOT_AVAIL;
            }

            _ptp[id] = new PtpSocket
            {
                Port = port,
                BufferSize = bufsize,
                State = PtpStateListen,
                Backlog = Math.Max(backlog, 1),
                RetransmitUs = rexmtInt,
                RetransmitCount = rexmtCnt,
            };
            ListenToMedium();
            return id;
        }
    }

    /// <summary>The error of a wait that ended without its condition: the timeout, the socket closed, or the operation
    /// alerted.</summary>
    static int WaitError(int waitResult, PtpSocket socket)
    {
        if (waitResult == SceError.WAIT_TIMEOUT)
        {
            return ERR_TIMEOUT;
        }

        return socket.Deleted ? ERR_SOCKET_DELETED : ERR_SOCKET_ALERTED;
    }

    /// <summary>(int id, unsigned int timeout, int flag): sends SYN to the peer and waits for its SYN-ACK, resending SYN
    /// every rexmt_int; non-blocking sends it once and gives WOULD_BLOCK (the poll's CONNECT event says when it is
    /// done). No answer before the timeout (0: forever): TIMEOUT.</summary>
    [Hle]
    int sceNetAdhocPtpConnect(int id, uint timeout, int flag)
    {
        lock (_lock)
        {
            if (!_inited)
            {
                return ERR_NOT_INITIALIZED;
            }

            if (!_ptp.TryGetValue(id, out PtpSocket? socket))
            {
                return ERR_INVALID_SOCKET_ID;
            }

            if (socket.State == PtpStateListen)
            {
                return ERR_NOT_OPENED;
            }

            if (socket.State == PtpStateEstablished)
            {
                return 0;
            }

            if ((socket.AlertFlags & AlertConnect) != 0)
            {
                return ERR_SOCKET_ALERTED;
            }

            socket.State = PtpStateSynSent;
            SendPtp(socket, PtpSyn, socket.BufferSize, 0, []);
            if ((flag & FlagNonBlock) != 0)
            {
                return ERR_WOULD_BLOCK;
            }

            long? remaining = timeout == 0 ? null : timeout;
            long step = socket.RetransmitUs > 0 ? socket.RetransmitUs : DefaultRetransmitUs;
            while (true)
            {
                long wait = remaining is { } left ? Math.Min(left, step) : step;
                int result = Wait.Until(_lock, () => socket.Deleted || (socket.AlertFlags & AlertConnect) != 0
                    || socket.State == PtpStateEstablished, wait, null, "adhoc ptp connect");
                if (socket.State == PtpStateEstablished)
                {
                    return 0;
                }

                if (result != SceError.WAIT_TIMEOUT)
                {
                    socket.State = PtpStateClosed;
                    return WaitError(result, socket);
                }

                if (remaining != null)
                {
                    remaining -= wait;
                    if (remaining <= 0)
                    {
                        socket.State = PtpStateClosed;
                        return ERR_TIMEOUT;
                    }
                }

                SendPtp(socket, PtpSyn, socket.BufferSize, 0, []);
            }
        }
    }

    /// <summary>The SYN resend interval when the game gives no rexmt_int.</summary>
    const long DefaultRetransmitUs = 200_000;

    /// <summary>The clock of the PTP data resends, in microseconds (a test gives a controlled one).</summary>
    [SnapshotIgnore]
    internal Func<long> PtpClockUs = static () => Environment.TickCount64 * 1000;

    /// <summary>The resend tries when the game gives no rexmt_cnt.</summary>
    const int DefaultRetransmitCount = 10;

    /// <summary>How often the resend timer looks at the connections with unacknowledged data.</summary>
    const int RetransmitTickMs = 20;

    /// <summary>Runs <see cref="RetransmitPtp"/> while some connection has unacknowledged data; null otherwise.</summary>
    [SnapshotIgnore]
    Timer? _ptpResendTimer;

    /// <summary>Starts the resend timer (the caller holds the lock).</summary>
    void StartPtpResends()
    {
        _ptpResendTimer ??= new Timer(_ => RetransmitPtp(), null, RetransmitTickMs, RetransmitTickMs);
    }

    /// <summary>
    /// Resends the data of every connection whose unacknowledged bytes waited past its rexmt_int, as pspnet_adhoc's
    /// TCP-like PTP: everything from the oldest unacknowledged byte goes again (the receiver drops what comes out of
    /// order), up to rexmt_cnt times without progress; one more timeout drops the connection (send, receive and flush
    /// give DISCONNECTED). Stops its timer once no connection waits for an acknowledgement.
    /// </summary>
    internal void RetransmitPtp()
    {
        lock (_lock)
        {
            long now = PtpClockUs();
            bool waiting = false;
            bool dropped = false;
            foreach (PtpSocket socket in _ptp.Values)
            {
                if (socket.State != PtpStateEstablished || socket.PeerClosed || socket.Deleted || socket.Unacknowledged == 0)
                {
                    continue;
                }

                waiting = true;
                long interval = socket.RetransmitUs > 0 ? socket.RetransmitUs : DefaultRetransmitUs;
                if (now - socket.LastSendUs < interval)
                {
                    continue;
                }

                if (socket.Retries >= RetransmitLimit(socket))
                {
                    socket.PeerClosed = true; // the peer is gone: the connection drops
                    dropped = true;
                    continue;
                }

                socket.Retries++;
                socket.LastSendUs = now;
                ResendUnconfirmed(socket);
            }

            if (dropped)
            {
                Monitor.PulseAll(_lock);
            }

            if (!waiting && _ptpResendTimer != null)
            {
                _ptpResendTimer.Dispose();
                _ptpResendTimer = null;
            }
        }
    }

    static int RetransmitLimit(PtpSocket socket) => socket.RetransmitCount > 0 ? socket.RetransmitCount : DefaultRetransmitCount;

    /// <summary>Sends again the unacknowledged bytes of <paramref name="socket"/>, in data frames from the oldest.</summary>
    void ResendUnconfirmed(PtpSocket socket)
    {
        ReadOnlySpan<byte> bytes = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(socket.Unconfirmed);
        for (int at = 0; at < bytes.Length; at += PtpChunkMax)
        {
            ReadOnlySpan<byte> chunk = bytes.Slice(at, Math.Min(PtpChunkMax, bytes.Length - at));
            SendPtp(socket, PtpData, socket.Delivered + (uint)at, 0, chunk);
            socket.ResentFrames++;
        }
    }

    /// <summary>(int id, SceNetEtherAddr *addr, SceUShort16 *port, unsigned int timeout, int flag): the oldest
    /// connection request becomes a connected socket (its id is the result; the peer's MAC and port are written) and
    /// the peer gets SYN-ACK. None yet: WOULD_BLOCK non-blocking, else waits up to the timeout.</summary>
    [Hle]
    int sceNetAdhocPtpAccept(int id, uint addr, uint port, uint timeout, int flag)
    {
        lock (_lock)
        {
            if (!_inited)
            {
                return ERR_NOT_INITIALIZED;
            }

            if (!_ptp.TryGetValue(id, out PtpSocket? listener))
            {
                return ERR_INVALID_SOCKET_ID;
            }

            if (listener.State != PtpStateListen)
            {
                return ERR_NOT_LISTENED;
            }

            if ((listener.AlertFlags & AlertAccept) != 0)
            {
                return ERR_SOCKET_ALERTED;
            }

            if (listener.Pending.Count == 0)
            {
                if ((flag & FlagNonBlock) != 0)
                {
                    return ERR_WOULD_BLOCK;
                }

                int result = Wait.Until(_lock, () => listener.Deleted || (listener.AlertFlags & AlertAccept) != 0
                    || listener.Pending.Count > 0, timeout == 0 ? null : (long)timeout, null, "adhoc ptp accept");
                if (listener.Pending.Count == 0 || listener.Deleted)
                {
                    return WaitError(result, listener);
                }
            }

            int connectionId = NewSocketId();
            if (connectionId > MaxSockets)
            {
                return ERR_SOCKET_ID_NOT_AVAIL;
            }

            PtpRequest request = listener.Pending.Dequeue();
            var connection = new PtpSocket
            {
                Port = listener.Port,
                PeerPort = request.PeerPort,
                Peer = request.Peer,
                BufferSize = listener.BufferSize,
                PeerBufferSize = request.PeerBufferSize,
                State = PtpStateEstablished,
                RetransmitUs = listener.RetransmitUs,
                RetransmitCount = listener.RetransmitCount,
            };
            _ptp[connectionId] = connection;
            SendPtp(connection, PtpSynAck, connection.BufferSize, 0, []);
            if (addr != 0)
            {
                request.Peer.CopyTo(GuestMemory.Span(addr, 6));
            }

            if (port != 0)
            {
                GuestMemory.Write(port, request.PeerPort);
            }

            return connectionId;
        }
    }

    /// <summary>The connected socket <paramref name="id"/>, or the error of using it for data.</summary>
    PtpSocket? Connected(int id, out int error)
    {
        error = 0;
        if (!_inited)
        {
            error = ERR_NOT_INITIALIZED;
            return null;
        }

        if (!_ptp.TryGetValue(id, out PtpSocket? socket))
        {
            error = ERR_INVALID_SOCKET_ID;
            return null;
        }

        if (socket.State != PtpStateEstablished)
        {
            error = ERR_NOT_CONNECTED;
            return null;
        }

        return socket;
    }

    /// <summary>(int id, const void *data, int *len, unsigned int timeout, int flag): sends what fits in the peer's
    /// free window (at least one byte: waits for room up to the timeout; WOULD_BLOCK non-blocking); *len becomes the
    /// bytes sent. The peer closed: DISCONNECTED.</summary>
    [Hle]
    int sceNetAdhocPtpSend(int id, uint data, Ptr<int> len, uint timeout, int flag)
    {
        if (len.IsNull || flag != 0 && (flag & ~FlagNonBlock) != 0)
        {
            return ERR_INVALID_ARG;
        }

        lock (_lock)
        {
            PtpSocket? socket = Connected(id, out int error);
            if (socket == null)
            {
                return error;
            }

            int length = len.Value;
            if (length <= 0 || data == 0)
            {
                return ERR_INVALID_DATALEN;
            }

            if ((socket.AlertFlags & AlertSend) != 0)
            {
                return ERR_SOCKET_ALERTED;
            }

            if (!socket.PeerClosed && socket.Window == 0)
            {
                if ((flag & FlagNonBlock) != 0)
                {
                    return ERR_WOULD_BLOCK;
                }

                int result = Wait.Until(_lock, () => socket.Deleted || socket.PeerClosed || (socket.AlertFlags & AlertSend) != 0
                    || socket.Window > 0, timeout == 0 ? null : (long)timeout, null, "adhoc ptp send");
                if (socket.Window == 0 && !socket.PeerClosed)
                {
                    return WaitError(result, socket);
                }
            }

            if (socket.PeerClosed)
            {
                return ERR_DISCONNECTED;
            }

            int count = (int)Math.Min((uint)length, socket.Window);
            ReadOnlySpan<byte> bytes = GuestMemory.ReadSpan(data, count);
            if (socket.Unacknowledged == 0)
            {
                socket.LastSendUs = PtpClockUs();
                socket.Retries = 0;
            }

            for (int at = 0; at < count; at += PtpChunkMax)
            {
                ReadOnlySpan<byte> chunk = bytes.Slice(at, Math.Min(PtpChunkMax, count - at));
                SendPtp(socket, PtpData, socket.Sent, 0, chunk);
                socket.Sent += (uint)chunk.Length;
            }

            socket.Unconfirmed.AddRange(bytes); // kept until acknowledged: a lost frame goes again (RetransmitPtp)
            StartPtpResends();

            len.Value = count;
            return 0;
        }
    }

    /// <summary>(int id, void *buf, int *len, unsigned int timeout, int flag): up to *len bytes of the stream, *len
    /// becomes the count; reading frees the peer's window. Nothing yet: WOULD_BLOCK non-blocking, else waits up to the
    /// timeout; the peer closed and everything read: DISCONNECTED.</summary>
    [Hle]
    int sceNetAdhocPtpRecv(int id, uint buf, Ptr<int> len, uint timeout, int flag)
    {
        if (buf == 0 || len.IsNull)
        {
            return ERR_INVALID_ARG;
        }

        lock (_lock)
        {
            PtpSocket? socket = Connected(id, out int error);
            if (socket == null)
            {
                return error;
            }

            if (len.Value <= 0)
            {
                return ERR_INVALID_BUFLEN;
            }

            if ((socket.AlertFlags & AlertRecv) != 0)
            {
                return ERR_SOCKET_ALERTED;
            }

            if (socket.Received.Count == 0)
            {
                if (socket.PeerClosed)
                {
                    return ERR_DISCONNECTED;
                }

                if ((flag & FlagNonBlock) != 0)
                {
                    return ERR_WOULD_BLOCK;
                }

                int result = Wait.Until(_lock, () => socket.Deleted || socket.PeerClosed || (socket.AlertFlags & AlertRecv) != 0
                    || socket.Received.Count > 0, timeout == 0 ? null : (long)timeout, null, "adhoc ptp recv");
                if (socket.Received.Count == 0)
                {
                    return socket.PeerClosed && !socket.Deleted ? ERR_DISCONNECTED : WaitError(result, socket);
                }
            }

            int count = Math.Min(len.Value, socket.Received.Count);
            Span<byte> target = GuestMemory.Span(buf, count);
            for (int i = 0; i < count; i++)
            {
                target[i] = socket.Received[i];
            }

            socket.Received.RemoveRange(0, count);
            len.Value = count;
            SendPtp(socket, PtpAck, socket.ReceivedTotal, socket.ReceivedTotal - (uint)socket.Received.Count, []);
            return 0;
        }
    }

    /// <summary>(int id, unsigned int timeout, int flag): waits until the peer acknowledged everything sent
    /// (WOULD_BLOCK non-blocking while it has not; TIMEOUT after the timeout).</summary>
    [Hle]
    int sceNetAdhocPtpFlush(int id, uint timeout, int flag)
    {
        lock (_lock)
        {
            PtpSocket? socket = Connected(id, out int error);
            if (socket == null)
            {
                return error;
            }

            if (socket.Unacknowledged == 0)
            {
                return 0;
            }

            if (socket.PeerClosed)
            {
                return ERR_DISCONNECTED;
            }

            if ((flag & FlagNonBlock) != 0)
            {
                return ERR_WOULD_BLOCK;
            }

            int result = Wait.Until(_lock, () => socket.Deleted || socket.PeerClosed || socket.Unacknowledged == 0,
                timeout == 0 ? null : (long)timeout, null, "adhoc ptp flush");
            if (socket.Unacknowledged == 0)
            {
                return 0;
            }

            return socket.PeerClosed && !socket.Deleted ? ERR_DISCONNECTED : WaitError(result, socket);
        }
    }

    /// <summary>(int id, int flag): closes the socket (a connection sends FIN to the peer); waiters wake with
    /// SOCKET_DELETED.</summary>
    [Hle]
    int sceNetAdhocPtpClose(int id, int flag)
    {
        if (flag != 0)
        {
            return ERR_INVALID_ARG;
        }

        lock (_lock)
        {
            if (!_inited)
            {
                return ERR_NOT_INITIALIZED;
            }

            if (!_ptp.Remove(id, out PtpSocket? socket))
            {
                return ERR_INVALID_SOCKET_ID;
            }

            if (socket.State == PtpStateEstablished || socket.State == PtpStateSynSent)
            {
                SendPtp(socket, PtpFin, socket.Sent, 0, []);
            }

            socket.Deleted = true;
            Monitor.PulseAll(_lock);
            return 0;
        }
    }

    /// <summary>The poll events socket <paramref name="id"/> has now (all of them; the caller masks), INVALID-free:
    /// -1 when the id is no socket.</summary>
    int PollEvents(int id)
    {
        if (_pdp.TryGetValue(id, out PdpSocket? datagrams))
        {
            int ready = PollSend;
            if (datagrams.Inbox.Count > 0)
            {
                ready |= PollRecv;
            }

            if (datagrams.AlertFlags != 0)
            {
                ready |= PollAlert;
            }

            return ready;
        }

        if (!_ptp.TryGetValue(id, out PtpSocket? stream))
        {
            return -1;
        }

        int events = 0;
        if (stream.State == PtpStateListen && stream.Pending.Count > 0)
        {
            events |= PollAccept;
        }

        if (stream.State == PtpStateEstablished)
        {
            events |= PollConnect;
            if (stream.Window > 0)
            {
                events |= PollSend;
            }

            if (stream.Received.Count > 0)
            {
                events |= PollRecv;
            }

            if (stream.Unacknowledged == 0)
            {
                events |= PollFlush;
            }

            if (stream.PeerClosed)
            {
                events |= PollDisconnect;
            }
        }

        if (stream.AlertFlags != 0)
        {
            events |= PollAlert;
        }

        return events;
    }

    /// <summary>(SceNetAdhocPollSd *sds {int id, int events, int revents}, int nsds, unsigned int timeout, int flag):
    /// each entry's revents gets the requested events that are ready (and the error events DELETE/ALERT/DISCONNECT
    /// always); the result is the count of entries with any. None ready: WOULD_BLOCK non-blocking or with a zero
    /// timeout, else waits for one up to the timeout (TIMEOUT).</summary>
    [Hle]
    int sceNetAdhocPollSocket(uint sds, int nsds, uint timeout, int flag)
    {
        if (sds == 0 || nsds <= 0)
        {
            return ERR_INVALID_ARG;
        }

        lock (_lock)
        {
            if (!_inited)
            {
                return ERR_NOT_INITIALIZED;
            }

            int[] ids = new int[nsds];
            int[] wanted = new int[nsds];
            for (int i = 0; i < nsds; i++)
            {
                uint entry = sds + (uint)i * 12;
                ids[i] = (int)GuestMemory.R32(entry);
                wanted[i] = (int)GuestMemory.R32(entry + 4) | PollErrors;
                if (PollEvents(ids[i]) < 0)
                {
                    return ERR_INVALID_SOCKET_ID;
                }
            }

            int ready = WritePollResults(sds, ids, wanted);
            if (ready > 0)
            {
                return ready;
            }

            if ((flag & FlagNonBlock) != 0 || timeout == 0)
            {
                return ERR_WOULD_BLOCK;
            }

            Wait.Until(_lock, () => CountReady(ids, wanted) > 0, timeout, null, "adhoc poll");
            ready = WritePollResults(sds, ids, wanted);
            return ready > 0 ? ready : ERR_TIMEOUT;
        }
    }

    int CountReady(int[] ids, int[] wanted)
    {
        int ready = 0;
        for (int i = 0; i < ids.Length; i++)
        {
            int events = PollEvents(ids[i]);
            if (events < 0)
            {
                events = PollDelete;
            }

            if ((events & wanted[i]) != 0)
            {
                ready++;
            }
        }

        return ready;
    }

    int WritePollResults(uint sds, int[] ids, int[] wanted)
    {
        int ready = 0;
        for (int i = 0; i < ids.Length; i++)
        {
            int events = PollEvents(ids[i]);
            if (events < 0)
            {
                events = PollDelete;
            }

            int revents = events & wanted[i];
            GuestMemory.W32(sds + (uint)i * 12 + 8, (uint)revents);
            if (revents != 0)
            {
                ready++;
            }
        }

        return ready;
    }

    /// <summary>(int *size, SceNetAdhocPdpStat *stat): one 0x14-byte record per PDP socket {next, id, laddr[6], lport,
    /// rcv_sb_cc}; NULL stat gives the size needed.</summary>
    [Hle]
    int sceNetAdhocGetPdpStat(Ptr<int> size, uint stat)
    {
        if (size.IsNull)
        {
            return ERR_INVALID_ARG;
        }

        if ((stat & 3) != 0)
        {
            return ERR_MISALIGNED;
        }

        lock (_lock)
        {
            if (!_inited)
            {
                return ERR_NOT_INITIALIZED;
            }

            int used = 0;
            uint previous = 0;
            foreach ((int id, PdpSocket socket) in _pdp.OrderBy(e => e.Key))
            {
                if (stat != 0)
                {
                    if (size.Value < used + 0x14)
                    {
                        break;
                    }

                    uint record = stat + (uint)used;
                    GuestMemory.Fill(record, 0, 0x14);
                    GuestMemory.W32(record + 4, (uint)id);
                    UnitMac.CopyTo(GuestMemory.Span(record + 8, 6));
                    GuestMemory.Write(record + 0xE, socket.Port);
                    GuestMemory.W32(record + 0x10, (uint)socket.QueuedBytes);
                    if (previous != 0)
                    {
                        GuestMemory.W32(previous, record);
                    }

                    previous = record;
                }

                used += 0x14;
            }

            size.Value = used;
            return 0;
        }
    }

    /// <summary>(int *size, SceNetAdhocPtpStat *stat): one 0x24-byte record per PTP socket {next, id, laddr[6],
    /// paddr[6], lport, pport, snd_sb_cc (sent, not acknowledged), rcv_sb_cc (received, not read), state}.</summary>
    [Hle]
    int sceNetAdhocGetPtpStat(Ptr<int> size, uint stat)
    {
        if (size.IsNull)
        {
            return ERR_INVALID_ARG;
        }

        if ((stat & 3) != 0)
        {
            return ERR_MISALIGNED;
        }

        lock (_lock)
        {
            if (!_inited)
            {
                return ERR_NOT_INITIALIZED;
            }

            int used = 0;
            uint previous = 0;
            foreach ((int id, PtpSocket socket) in _ptp.OrderBy(e => e.Key))
            {
                if (stat != 0)
                {
                    if (size.Value < used + 0x24)
                    {
                        break;
                    }

                    uint record = stat + (uint)used;
                    GuestMemory.Fill(record, 0, 0x24);
                    GuestMemory.W32(record + 4, (uint)id);
                    UnitMac.CopyTo(GuestMemory.Span(record + 8, 6));
                    socket.Peer.CopyTo(GuestMemory.Span(record + 0xE, 6));
                    GuestMemory.Write(record + 0x14, socket.Port);
                    GuestMemory.Write(record + 0x16, socket.PeerPort);
                    GuestMemory.W32(record + 0x18, socket.Unacknowledged);
                    GuestMemory.W32(record + 0x1C, (uint)socket.Received.Count);
                    GuestMemory.W32(record + 0x20, (uint)socket.State);
                    if (previous != 0)
                    {
                        GuestMemory.W32(previous, record);
                    }

                    previous = record;
                }

                used += 0x24;
            }

            size.Value = used;
            return 0;
        }
    }

    // ---- PTP frames on the medium

    /// <summary>The PTP frame kinds after the PDP one (<see cref="FramePdp"/>): SYN and SYN-ACK carry the sender's
    /// receive buffer size, DATA its stream offset, ACK the bytes received and the bytes read, FIN nothing.</summary>
    const byte PtpSyn = 1, PtpSynAck = 2, PtpData = 3, PtpAck = 4, PtpFin = 5;

    /// <summary>Kind, ports, two words: the PTP header in a frame.</summary>
    const int PtpHeaderSize = FrameHeaderSize + 8;

    /// <summary>The most stream bytes in one data frame.</summary>
    const int PtpChunkMax = 1024;

    /// <summary>Sends a PTP frame of <paramref name="socket"/>'s connection (to its peer and port); nothing when ad
    /// hoc is off.</summary>
    void SendPtp(PtpSocket socket, byte kind, uint first, uint second, ReadOnlySpan<byte> data)
    {
        Span<byte> words = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(words, first);
        BinaryPrimitives.WriteUInt32BigEndian(words[4..], second);
        byte[] payload = new byte[8 + data.Length];
        words.CopyTo(payload);
        data.CopyTo(payload.AsSpan(8));
        SendFrame(kind, socket.Peer, socket.PeerPort, socket.Port, payload);
    }

    /// <summary>A PTP frame from <paramref name="source"/>:<paramref name="sourcePort"/> to the local
    /// <paramref name="port"/> (the caller holds the lock).</summary>
    void OnPtpFrame(byte kind, byte[] source, ushort port, ushort sourcePort, ReadOnlySpan<byte> body)
    {
        if (body.Length < 8)
        {
            return;
        }

        uint first = BinaryPrimitives.ReadUInt32BigEndian(body);
        uint second = BinaryPrimitives.ReadUInt32BigEndian(body[4..]);
        ReadOnlySpan<byte> data = body[8..];
        PtpSocket? connection = _ptp.Values.FirstOrDefault(s => !s.Deleted && s.Port == port && s.PeerPort == sourcePort
            && s.State != PtpStateListen && s.Peer.AsSpan().SequenceEqual(source));
        switch (kind)
        {
            case PtpSyn:
                if (connection is { State: PtpStateEstablished })
                {
                    SendPtp(connection, PtpSynAck, connection.BufferSize, 0, []); // the SYN-ACK was lost: again
                    return;
                }

                PtpSocket? listener = _ptp.Values.FirstOrDefault(s => !s.Deleted && s.Port == port && s.State == PtpStateListen);
                if (listener == null || listener.Pending.Count >= listener.Backlog
                    || listener.Pending.Any(r => r.PeerPort == sourcePort && r.Peer.AsSpan().SequenceEqual(source)))
                {
                    return; // no listener yet: the connecting side resends
                }

                listener.Pending.Enqueue(new PtpRequest(source, sourcePort, first));
                break;
            case PtpSynAck:
                if (connection is not { State: PtpStateSynSent })
                {
                    return;
                }

                connection.PeerBufferSize = first;
                connection.State = PtpStateEstablished;
                break;
            case PtpData:
                if (connection is not { State: PtpStateEstablished })
                {
                    return;
                }

                // the frame at the next expected offset, or a resent one that starts before it and goes past it (a
                // resend cuts the stream from the oldest unacknowledged byte, maybe not where the first send did)
                uint known = connection.ReceivedTotal - first;
                if (known < (uint)data.Length && connection.Received.Count + data.Length - (int)known <= connection.BufferSize)
                {
                    connection.Received.AddRange(data[(int)known..]);
                    connection.ReceivedTotal += (uint)data.Length - known;
                    connection.PeerClosed |= connection.PeerFinAt >= 0 && connection.ReceivedTotal >= connection.PeerFinAt;
                }

                SendPtp(connection, PtpAck, connection.ReceivedTotal, connection.ReceivedTotal - (uint)connection.Received.Count, []);
                break;
            case PtpAck:
                if (connection is not { State: PtpStateEstablished })
                {
                    return;
                }

                uint delivered = Math.Max(connection.Delivered, Math.Min(first, connection.Sent));
                if (delivered != connection.Delivered)
                {
                    connection.Unconfirmed.RemoveRange(0, (int)(delivered - connection.Delivered));
                    connection.Delivered = delivered;
                    connection.Retries = 0;
                    connection.LastSendUs = PtpClockUs();
                }

                connection.PeerRead = Math.Max(connection.PeerRead, Math.Min(second, connection.Sent));
                break;
            case PtpFin:
                if (connection == null)
                {
                    return;
                }

                connection.PeerFinAt = first; // where the stream ends: data still on the way is read first
                connection.PeerClosed = connection.ReceivedTotal >= first;
                break;
            default:
                return;
        }

        PtpFramesReceived++;
        Monitor.PulseAll(_lock);
    }

    // ---- control library queries (no group: no peers)

    /// <summary>(SceNetAdhocctlAdhocId *id): the id sceNetAdhocctlInit kept.</summary>
    [Hle]
    int sceNetAdhocctlGetAdhocId(uint id)
    {
        lock (_lock)
        {
            if (!_ctlInited)
            {
                return CTL_ERR_NOT_INITIALIZED;
            }

            if (id == 0)
            {
                return CTL_ERR_INVALID_ARG;
            }

            _adhocId.CopyTo(GuestMemory.Span(id, 16));
            return 0;
        }
    }

    /// <summary>(int *buflen, SceNetAdhocctlPeerInfo *buf): the other stations of the joined group (0x98 bytes each,
    /// linked by next); a NULL buf gives the size they need; none when no group is joined.</summary>
    [Hle]
    int sceNetAdhocctlGetPeerList(Ptr<int> buflen, uint buf)
    {
        if (buflen.IsNull)
        {
            return CTL_ERR_INVALID_ARG;
        }

        lock (_lock)
        {
            if (!_ctlInited)
            {
                return CTL_ERR_NOT_INITIALIZED;
            }
        }
        buflen.Value = WritePeers(Medium?.Peers() ?? [], buf, buflen.Value);
        return 0;
    }

    /// <summary>(const SceNetEtherAddr *addr, int size, SceNetAdhocctlPeerInfo *info): the peer with that MAC; NO_ENTRY
    /// when it is not in the group.</summary>
    [Hle]
    int sceNetAdhocctlGetPeerInfo(uint addr, int size, uint info)
    {
        if (addr == 0 || info == 0)
        {
            return CTL_ERR_INVALID_ARG;
        }

        lock (_lock)
        {
            if (!_ctlInited)
            {
                return CTL_ERR_NOT_INITIALIZED;
            }
        }
        AdhocPeer? peer = PeerAt(addr);
        if (peer == null)
        {
            return ERR_NO_ENTRY;
        }

        if (size < PeerInfoSize)
        {
            return CTL_ERR_INVALID_ARG;
        }

        WritePeers([peer], info, PeerInfoSize);
        return 0;
    }

    /// <summary>(const SceNetAdhocctlNickname *nickname, int *buflen, SceNetAdhocctlPeerInfo *buf): the peers with that
    /// nickname, as GetPeerList; NO_ENTRY when none.</summary>
    [Hle]
    int sceNetAdhocctlGetAddrByName(uint nickname, Ptr<int> buflen, uint buf)
    {
        if (nickname == 0 || buflen.IsNull)
        {
            return CTL_ERR_INVALID_ARG;
        }

        lock (_lock)
        {
            if (!_ctlInited)
            {
                return CTL_ERR_NOT_INITIALIZED;
            }
        }
        string name = GuestMemory.ReadCString(nickname, 128);
        List<AdhocPeer> peers = (Medium?.Peers() ?? []).Where(p => p.Nickname == name).ToList();
        if (peers.Count == 0)
        {
            return ERR_NO_ENTRY;
        }

        buflen.Value = WritePeers(peers, buf, buflen.Value);
        return 0;
    }

    /// <summary>(const SceNetEtherAddr *addr, SceNetAdhocctlNickname *nickname): the nickname of the peer with that
    /// MAC; NO_ENTRY when it is not in the group.</summary>
    [Hle]
    int sceNetAdhocctlGetNameByAddr(uint addr, uint nickname)
    {
        if (addr == 0 || nickname == 0)
        {
            return CTL_ERR_INVALID_ARG;
        }

        lock (_lock)
        {
            if (!_ctlInited)
            {
                return CTL_ERR_NOT_INITIALIZED;
            }
        }
        AdhocPeer? peer = PeerAt(addr);
        if (peer == null)
        {
            return ERR_NO_ENTRY;
        }

        WriteNickname(nickname, peer.Nickname);
        return 0;
    }

    /// <summary>(SceNetAdhocctlParameter *param 0x94): {channel, group name[8], nickname[128], bssid[6]}: the Wi-Fi
    /// channel 1, the joined group's name and BSSID (no group: empty and the unit's MAC), the unit's nickname.</summary>
    [Hle]
    int sceNetAdhocctlGetParameter(uint param)
    {
        lock (_lock)
        {
            if (!_ctlInited)
            {
                return CTL_ERR_NOT_INITIALIZED;
            }
        }
        if (param == 0)
        {
            return CTL_ERR_INVALID_ARG;
        }

        GuestMemory.Fill(param, 0, 0x94);
        GuestMemory.W32(param, 1);
        byte[] nick = System.Text.Encoding.UTF8.GetBytes(AppUtil.UserName);
        nick.AsSpan(0, Math.Min(nick.Length, 127)).CopyTo(GuestMemory.Span(param + 0xC, 127));
        AdhocMedium? medium = Medium;
        string? ssid = medium?.Ssid;
        if (medium != null && ssid != null)
        {
            string group = GroupNameOf(ssid);
            for (int i = 0; i < Math.Min(group.Length, SsidNameMax); i++)
            {
                GuestMemory.Write(param + 4 + (uint)i, (byte)group[i]);
            }

            medium.Bssid.CopyTo(GuestMemory.Span(param + 0x8C, 6));
        }
        else
        {
            UnitMac.CopyTo(GuestMemory.Span(param + 0x8C, 6));
        }

        return 0;
    }
}
