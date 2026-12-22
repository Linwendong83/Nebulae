#region

using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using NebulaeModel.Logger;
using NebulaeModel.Networking.Serialization;
using NebulaeModel.Packets.Session;
using WebSocketSharp;

#endregion

namespace NebulaeModel.Networking;

internal class NebulaeConnection : INebulaeConnection
{
    private readonly NebulaeNetPacketProcessor packetProcessor;
    [ThreadStatic] private static NebulaeNetPacketProcessor deferredWriter;
    private readonly BackgroundPacketEncoder encoder = new();
    private readonly ConnectionCompressionContext compression = new();

    private readonly EndPoint peerEndpoint;

    // Temporarily public until refactor finished
    public WebSocket peerSocket { get; private set; }

    private readonly OrderedSendQueue sender;
    private readonly StateDeltaChannel deltas;
    private EConnectionStatus connectionStatus = EConnectionStatus.Undefined;
    private static int nextConnectionId;
    private long nextTransferId;
    private int stopped;
    private byte[] receiveChunkBuffer;
    private int receiveChunkReceived;
    private int receiveChunkReceivedSnapshot;
    internal int ReceiveChunkReceived => Volatile.Read(ref receiveChunkReceivedSnapshot);

    public bool IsStopped => Volatile.Read(ref stopped) != 0;
    public bool HandshakeCompleted { get; private set; }

    internal void CompleteHandshake() => HandshakeCompleted = true;

    public bool IsAlive => !IsStopped && peerSocket?.ReadyState == WebSocketState.Open;

    public int Id { get; }
    private readonly DiagnosticWatchdog sendWatchdog = new();
    private double nextDiagnosticCheck;
    private long txRawBytes;
    private long txWireBytes;
    private long txFrames;
    private long rxRawBytes;
    private long rxWireBytes;
    private long rxFrames;
    internal long TxRawBytes => Interlocked.Read(ref txRawBytes);
    internal long TxWireBytes => Interlocked.Read(ref txWireBytes);
    internal long TxFrames => Interlocked.Read(ref txFrames);
    internal long RxRawBytes => Interlocked.Read(ref rxRawBytes);
    internal long RxWireBytes => Interlocked.Read(ref rxWireBytes);
    internal long RxFrames => Interlocked.Read(ref rxFrames);
    internal void RecordRxWireBytes(int wireBytes)
    {
        if (wireBytes > 0) Interlocked.Add(ref rxWireBytes, wireBytes);
    }
    public string SendDiagnostics => $"{sender.DiagnosticState} txRaw={TxRawBytes} txWire={TxWireBytes} txFrames={TxFrames} rxRaw={RxRawBytes} rxWire={RxWireBytes} rxFrames={RxFrames}";
    internal void CheckSendDiagnostics()
    {
        if (Diagnostics.Now < nextDiagnosticCheck) return;
        nextDiagnosticCheck = Diagnostics.Now + 1;
        sendWatchdog.Observe("send:" + Id, sender.DiagnosticBacklogged,
            () => $"[network] send backlog connection={Id} status={ConnectionStatus} {sender.DiagnosticState}", 10);
        deltas.CheckDiagnostics(Id);
    }

    public EConnectionStatus ConnectionStatus
    {
        get => connectionStatus;
        set
        {
            if (value < connectionStatus)
                throw new InvalidOperationException("Connection Status cannot be rolled back to a lower state.");

            connectionStatus = value;
            // Frame-end corking is only safe once the join phase is over and FlushFrame() is
            // driven every frame; Pending/Syncing keep every realtime packet immediately sendable.
            sender.CorkEnabled = value == EConnectionStatus.Connected;
        }
    }

    public NebulaeConnection(WebSocket peerSocket, EndPoint peerEndpoint, NebulaeNetPacketProcessor packetProcessor, bool hostSide = false)
    {
        _ = hostSide;
        this.peerEndpoint = peerEndpoint;
        this.peerSocket = peerSocket;
        this.packetProcessor = packetProcessor;
        // Endpoint reuse must not make a reconnect equal to a socket awaiting cleanup.
        Id = Interlocked.Increment(ref nextConnectionId);
        deltas = new StateDeltaChannel(bytes => sender.Enqueue(bytes), factory => sender.Enqueue(factory));
        sender = new OrderedSendQueue(
            prepareDeltaOnly: bytes => deltas.Prepare(bytes),
            wrapSingle: (state, favorLatency, bypass) =>
            {
                var framed = PacketCompression.WrapForSend(state, favorLatency, compression, bypass);
                Interlocked.Add(ref txRawBytes, state.Length);
                Interlocked.Add(ref txWireBytes, framed.Length);
                Interlocked.Increment(ref txFrames);
                return framed;
            },
            wrapBatch: (list, favorLatency) =>
            {
                var rawSum = 0;
                for (var i = 0; i < list.Count; i++) rawSum += list[i].Length;
                var framed = PacketCompression.WrapBatch(list, compression, favorLatency);
                Interlocked.Add(ref txRawBytes, rawSum);
                Interlocked.Add(ref txWireBytes, framed.Length);
                Interlocked.Increment(ref txFrames);
                return framed;
            },
            send: (bytes, done) =>
            {
                if (!IsStopped && peerSocket.ReadyState == WebSocketState.Open)
                {
                    var success = BlockingWebSocketSender.Send(peerSocket, bytes, out var elapsedMs);
                    done(success, elapsedMs);
                }
                else
                {
                    StopSending();
                    done(false, 0);
                }
            },
            onFailure: error =>
            {
                if (IsStopped) return;
                Func<string> detail = () => $"[network] send queue failed connection={Id} addressFamily={this.peerEndpoint?.AddressFamily} status={ConnectionStatus} stage={error.Data["Nebulae.SendStage"]} packet={error.Data["Nebulae.PacketType"]} beforeFailure=({sender.FailureDiagnostics})";
                if (IsTransportSendFailure(error)) Diagnostics.Warn("send:failure:" + Id, detail, error);
                else Diagnostics.Error("send:failure:" + Id, detail, error);
                StopSending();
                NebulaeModel.Utils.UnityDispatchQueue.RunOnMainThread(() =>
                    peerSocket.Close((ushort)DisconnectionReason.InvalidData, "Packet send failed"));
            });
    }


    internal static bool IsTransportSendFailure(Exception error)
    {
        if (!Equals(error.Data["Nebulae.SendStage"], "socket-send")) return false;
        while (error is TargetInvocationException { InnerException: not null }) error = error.InnerException;
        return error is IOException or SocketException or ObjectDisposedException;
    }

    public void FlushFrame() => sender.FlushFrame();

    internal void EnqueueBulkBarrier() => sender.EnqueueBulkBarrier();
    internal void BeginBulkBarrier() => sender.BeginBulkBarrier();
    internal void CommitBulkBarrier() => sender.CommitBulkBarrier();
    internal void CancelBulkBarrier() => sender.CancelBulkBarrier();

    /// <summary>
    /// Client-side connections do not flow through the server's <see cref="EConnectionStatus"/>
    /// collection upgrades; the client drives frame-end corking from its join-sync state instead.
    /// </summary>
    internal void SetCorkEnabled(bool enabled) => sender.CorkEnabled = enabled;

    public void SendPacket<T>(T packet) where T : class, new()
    {
        sender.Enqueue(packetProcessor.Write(packet));
    }

    /// <summary>Queues a control frame ahead of the replication backlog; see
    /// <see cref="OrderedSendQueue.EnqueueUrgent"/>.</summary>
    internal void SendUrgentPacket<T>(T packet) where T : class, new()
    {
        sender.EnqueueUrgent(packetProcessor.Write(packet));
    }

    public byte[] SerializePacket<T>(T packet) where T : class, new() => packetProcessor.Write(packet);

    // Encode independently of compression/socket progress. The sender admits the future
    // now and consumes its bytes in connection order. Factories own immutable inputs only.
    internal void SendDeferredPacket<T>(Func<T> factory) where T : class, new() => sender.Enqueue(encoder.Prepare(() =>
    {
        T packet;
        try { packet = factory(); }
        catch (Exception error) { error.Data["Nebulae.PacketType"] = typeof(T).Name; throw; }
        // Isolated from the main-thread reader/writer; the ordered worker owns this serializer.
        if (deferredWriter == null)
        {
            deferredWriter = new NebulaeNetPacketProcessor();
            PacketUtils.RegisterNestedTypes(deferredWriter);
        }
        var bytes = deferredWriter.Write(packet);
        return bytes;
    }), ConnectionStatus == EConnectionStatus.Connected);

    public void SendRawPacket(byte[] rawData) => sender.Enqueue(rawData);

    public void SendJoinTransfer(JoinDataStage stage, int planetId, byte[][] messages)
    {
        var transferId = Interlocked.Increment(ref nextTransferId);
        sender.EnqueueBatch(messages, prepared => JoinDataTransfer.Encode(Id, transferId, stage, planetId, prepared));
    }
    public void ReceiveFrame(byte[] wireFrame, System.Collections.Generic.List<byte[]> decoded)
    {
        if (IsStopped || wireFrame == null) return;
        RecordRxWireBytes(wireFrame.Length);
        if (PacketCompression.IsChunkFrame(wireFrame))
        {
            var complete = PacketCompression.AppendChunk(wireFrame, ref receiveChunkBuffer, ref receiveChunkReceived);
            Volatile.Write(ref receiveChunkReceivedSnapshot, complete == null ? receiveChunkReceived : 0);
            if (complete == null) return;
            wireFrame = complete;
        }
        var temp = new System.Collections.Generic.List<byte[]>(4);
        PacketCompression.UnwrapFrame(wireFrame, compression, temp);
        for (var i = 0; i < temp.Count; i++)
        {
            var pkt = ReceivePacket(temp[i]);
            if (pkt != null) decoded.Add(pkt);
        }
    }

    public byte[] ReceivePacket(byte[] rawData)
    {
        if (IsStopped) return null;
        if (rawData != null)
        {
            Interlocked.Add(ref rxRawBytes, rawData.Length);
            Interlocked.Increment(ref rxFrames);
        }
        return deltas.Receive(rawData);
    }
    public void StopSending()
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0) return;
        Volatile.Write(ref receiveChunkReceivedSnapshot, 0);
        sender.Stop();
        deltas.Clear();
        compression.Dispose();
        sendWatchdog.Clear();
    }
    public bool Equals(INebulaeConnection connection)
    {
        return ReferenceEquals(this, connection);
    }

    public bool FlushSendQueue(int timeoutMilliseconds = 1000) => sender.Flush(timeoutMilliseconds);

    public static bool operator ==(NebulaeConnection left, NebulaeConnection right)
    {
        return Equals(left, right);
    }

    public static bool operator !=(NebulaeConnection left, NebulaeConnection right)
    {
        return !Equals(left, right);
    }

    public override bool Equals(object obj)
    {
        return ReferenceEquals(this, obj);
    }

    public override int GetHashCode()
    {
        return Id;
    }
}
