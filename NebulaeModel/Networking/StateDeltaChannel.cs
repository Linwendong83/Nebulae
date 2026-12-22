using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using NebulaeModel.Networking.Serialization;
using NebulaeModel.Packets.Routers;
using NebulaeModel.Packets.Authority;
using NebulaeModel.Packets.Session;
using NebulaeModel.Logger;

namespace NebulaeModel.Networking;

/// <summary>Field baselines belong to the final recipient, after routing and join capture.</summary>
internal sealed class StateDeltaChannel : IDisposable
{
    private static readonly ushort deltaId = WireContract.PacketId(typeof(StateDeltaPacket));
    private static readonly ushort requestId = WireContract.PacketId(typeof(StateResyncPacket));
    private static readonly ushort planetId = WireContract.PacketId(typeof(PlanetBroadcastPacket));
    private static readonly ushort starId = WireContract.PacketId(typeof(StarBroadcastPacket));
    private readonly object sendGate = new(), receiveGate = new();
    private readonly Cache outgoing, incoming;
    private readonly HashSet<StateCacheKey> pending = new();
    private readonly Action<byte[]> sendControl;
    private readonly Action<Func<byte[]>> sendLatest;
    private readonly NebulaeNetPacketProcessor routerWriter = new(), routerReader = new();
    private bool stopped;
    private readonly DiagnosticWatchdog diagnosticWaits = new();
    private long repairsCompleted;

    // Global budget across all active channels (governed in M6). Every channel registers on
    // construction and releases on Dispose/Clear/finalization; outgoing AND incoming caches are
    // accounted against the same budget, and each channel gets an equal share of it.
    private static long globalBudgetBytes = 512L * 1024 * 1024;
    private static long globalUsedBytes;
    private static int activeChannelCount;
    private static readonly object registryGate = new();
    private static readonly List<WeakReference<StateDeltaChannel>> activeChannels = new();
    private long accountedBytes;
    private int registered;
    private int disposed;

    public static void SetGlobalBudgetBytes(long bytes)
    {
        Interlocked.Exchange(ref globalBudgetBytes, Math.Max(4L * 1024 * 1024, bytes));
        // A smaller budget or more active channels must shrink existing caches too, not only
        // future Put calls, otherwise globalUsedBytes could stay above the hard cap.
        TrimActiveChannels(null);
    }

    /// <summary>Alias for host/server configuration wiring.</summary>
    public static void ConfigureGlobalBudget(long bytes) => SetGlobalBudgetBytes(bytes);

    public static long GlobalUsedBytes => Interlocked.Read(ref globalUsedBytes);

    public static int ActiveChannels => Volatile.Read(ref activeChannelCount);

    private static void RegisterActive(StateDeltaChannel channel)
    {
        Interlocked.Increment(ref activeChannelCount);
        lock (registryGate)
        {
            for (var i = activeChannels.Count - 1; i >= 0; i--)
                if (!activeChannels[i].TryGetTarget(out _)) activeChannels.RemoveAt(i);
            activeChannels.Add(new WeakReference<StateDeltaChannel>(channel));
        }
        // A new channel lowers every existing channel's share; trim them right away.
        TrimActiveChannels(channel);
    }

    private static void TrimActiveChannels(StateDeltaChannel exclude)
    {
        StateDeltaChannel[] snapshot;
        lock (registryGate)
        {
            var alive = new List<StateDeltaChannel>(activeChannels.Count);
            for (var i = activeChannels.Count - 1; i >= 0; i--)
            {
                if (!activeChannels[i].TryGetTarget(out var channel))
                {
                    activeChannels.RemoveAt(i);
                    continue;
                }
                if (exclude == null || !ReferenceEquals(channel, exclude)) alive.Add(channel);
            }
            snapshot = alive.ToArray();
        }
        for (var i = 0; i < snapshot.Length; i++) snapshot[i].TrimToShare();
    }

    private void TrimToShare()
    {
        lock (sendGate) outgoing.TrimToLimit();
        lock (receiveGate) incoming.TrimToLimit();
    }

    private int EffectiveCacheLimit(int maxBytes)
    {
        var active = Math.Max(1, Volatile.Read(ref activeChannelCount));
        var share = Interlocked.Read(ref globalBudgetBytes) / active;
        // Outgoing and incoming each get at most half of the channel's share (or the configured
        // per-cache ceiling if that is smaller), so the two caches together stay inside the share.
        var perCache = Math.Min((long)maxBytes, Math.Max(1L, share / 2));
        return (int)Math.Min(int.MaxValue, perCache);
    }

    private bool TryReserveGlobal(int cost)
    {
        while (true)
        {
            var used = Interlocked.Read(ref globalUsedBytes);
            var budget = Interlocked.Read(ref globalBudgetBytes);
            if (cost > budget - used) return false;
            if (Interlocked.CompareExchange(ref globalUsedBytes, used + cost, used) == used)
            {
                Interlocked.Add(ref accountedBytes, cost);
                return true;
            }
        }
    }

    private void ReleaseGlobal(long cost)
    {
        if (cost == 0) return;
        Interlocked.Add(ref globalUsedBytes, -cost);
        Interlocked.Add(ref accountedBytes, -cost);
    }

    private void ReleaseRegistration()
    {
        var remaining = Interlocked.Exchange(ref accountedBytes, 0);
        if (remaining != 0) Interlocked.Add(ref globalUsedBytes, -remaining);
        if (Interlocked.Exchange(ref registered, 0) != 0)
            Interlocked.Decrement(ref activeChannelCount);
    }

    public void CheckDiagnostics(int connectionId)
    {
        lock (receiveGate)
            diagnosticWaits.Observe("delta-repair:" + connectionId, pending.Count > 0,
                () => $"[network] field state repair pending connection={connectionId} pending={pending.Count} incomingCacheBytes={incoming.Bytes}", progress: repairsCompleted);
    }

    public StateDeltaChannel(Action<byte[]> sendControl = null, Action<Func<byte[]>> sendLatest = null,
        int maxCacheBytes = 16 * 1024 * 1024)
    {
        this.sendControl = sendControl; this.sendLatest = sendLatest;
        outgoing = new Cache(this, maxCacheBytes);
        incoming = new Cache(this, maxCacheBytes);
        registered = 1;
        RegisterActive(this);
        foreach (var codec in new[] { routerWriter, routerReader })
        {
            PacketUtils.RegisterNestedTypes(codec);
            codec.SubscribeReusable<PlanetBroadcastPacket>(_ => { });
            codec.SubscribeReusable<StarBroadcastPacket>(_ => { });
        }
    }

    public long OutgoingCacheBytes { get { lock (sendGate) return outgoing.Bytes; } }
    public long IncomingCacheBytes { get { lock (receiveGate) return incoming.Bytes; } }
    public int PendingRepairs { get { lock (receiveGate) return pending.Count; } }

    public byte[] Prepare(byte[] bytes)
    {
        lock (sendGate) return stopped ? null : Encode(bytes, 0);
    }

    public byte[] Receive(byte[] bytes)
    {
        try { lock (receiveGate) return stopped ? null : Decode(bytes, 0); }
        catch (Exception error) when (error is IOException or ParseException or ArgumentException or OverflowException or IndexOutOfRangeException)
        { throw new InvalidDataException("Malformed state encoding.", error); }
    }

    public void Clear()
    {
        lock (sendGate) { stopped = true; outgoing.Clear(); }
        lock (receiveGate) { incoming.Clear(); pending.Clear(); diagnosticWaits.Clear(); }
        ReleaseRegistration();
        GC.SuppressFinalize(this);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        Clear();
        GC.SuppressFinalize(this);
    }

    ~StateDeltaChannel()
    {
        // A channel that is collected without Clear/Dispose must not leave its bytes charged to
        // the global budget forever. No locks are taken here; only atomic counters are released.
        ReleaseRegistration();
    }

    private static uint ComputeBaselineHash32(byte[] bytes)
    {
        unchecked
        {
            var h = 2166136261U;
            for (var i = 0; i < bytes.Length; i++)
                h = (h ^ bytes[i]) * 16777619U;
            return h == 0 ? 1U : h;
        }
    }

    private byte[] Encode(byte[] bytes, int depth, RouteScope[] routes = null)
    {
        if (bytes == null) return null;
        if (bytes.Length < sizeof(ushort)) throw new InvalidDataException("Missing packet identity.");
        var id = BitConverter.ToUInt16(bytes, 0);
        if (id == planetId || id == starId) return Route(bytes, true, depth, routes);
        var state = PacketStateRegistry.Describe(bytes);
        if (state == null) return bytes;
        var previous = outgoing.Get(state.CacheKey);
        var headerEstimate = 8 + VarInt.SizeOfVarUInt((ulong)state.Key.Length) + state.Key.Length +
                             (previous != null ? VarInt.SizeOfVarUInt((ulong)previous.Revision) : 1);
        if (previous != null && previous.Revision < long.MaxValue &&
            FieldDeltaCodec.TryEncode(previous.State.Bytes, previous.State.Fields, bytes, state.Fields,
                bytes.Length - headerEstimate, out var patch))
        {
            var encoded = WriteDelta(id, state.Key, previous.Baseline, previous.Revision, patch);
            if (encoded.Length < bytes.Length)
            {
                outgoing.Put(state, previous.Baseline, previous.Revision + 1, routes);
                return encoded;
            }
        }
        outgoing.Put(state, ComputeBaselineHash32(bytes), 1, routes);
        return bytes;
    }

    private byte[] Decode(byte[] bytes, int depth)
    {
        if (bytes == null || bytes.Length < sizeof(ushort)) throw new InvalidDataException("Missing packet identity.");
        var id = BitConverter.ToUInt16(bytes, 0);
        if (id == planetId || id == starId) return Route(bytes, false, depth);
        if (id != deltaId && id != requestId)
        {
            var full = PacketStateRegistry.Describe(bytes);
            if (full != null)
            {
                incoming.Put(full, ComputeBaselineHash32(bytes), 1);
                if (pending.Remove(full.CacheKey)) { repairsCompleted++; Log.Debug($"[network] field state repaired packet={WireContract.PacketName(id)} id={id} bytes={bytes.Length} pending={pending.Count}"); }
            }
            return bytes;
        }

        // Direct buffer parsing (no MemoryStream / BinaryReader allocations).
        var offset = sizeof(ushort);
        var end = bytes.Length;
        if (offset + sizeof(ushort) > end) throw new InvalidDataException("Truncated state header.");
        var original = BitConverter.ToUInt16(bytes, offset);
        offset += sizeof(ushort);
        if (!PacketStateRegistry.IsState(original)) throw new InvalidDataException("Field encoding targets an operation or unknown packet.");
        var keyLenU = VarInt.ReadVarUInt(bytes, ref offset, end);
        if (keyLenU > 4096UL) throw new InvalidDataException("Invalid state identity size.");
        var keyLength = (int)keyLenU;
        if (keyLength > end - offset) throw new InvalidDataException("Truncated state identity.");
        var key = keyLength == 0 ? Array.Empty<byte>() : new byte[keyLength];
        if (keyLength > 0)
        {
            Buffer.BlockCopy(bytes, offset, key, 0, keyLength);
            offset += keyLength;
        }
        var cacheKey = PacketStateRegistry.CacheKey(original, key);
        if (id == requestId)
        {
            if (offset != end) throw new InvalidDataException("Trailing state repair bytes.");
            sendLatest?.Invoke(() =>
            {
                lock (sendGate)
                {
                    var latest = outgoing.Get(cacheKey);
                    if (latest == null)
                    {
                        Diagnostics.Warn("delta:repair-unavailable:" + original, () => $"[network] field repair unavailable packet={WireContract.PacketName(original)} id={original} keyBytes={keyLength} outgoingCacheBytes={outgoing.Bytes}");
                        return null;
                    }
                    outgoing.Remove(cacheKey);
                    var full = latest.State.Bytes;
                    if (latest.Routes != null)
                        for (var i = latest.Routes.Length - 1; i >= 0; i--)
                        {
                            var route = latest.Routes[i];
                            full = route.Planet ? routerWriter.Write(new PlanetBroadcastPacket(new[] { full }, route.Scope)) :
                                routerWriter.Write(new StarBroadcastPacket(new[] { full }, route.Scope));
                        }
                    return full;
                }
            });
            return null;
        }
        if (offset + 4 > end) throw new InvalidDataException("Truncated state baseline.");
        var baseline = BitConverter.ToUInt32(bytes, offset);
        offset += 4;
        var fromU = VarInt.ReadVarUInt(bytes, ref offset, end);
        if (baseline == 0 || fromU == 0 || fromU >= (ulong)long.MaxValue) throw new InvalidDataException("Invalid field revision.");
        var from = (long)fromU;
        var to = from + 1;
        var length = end - offset;
        if (length < 0 || length > FieldDeltaCodec.MaxBytes) throw new InvalidDataException("Invalid field payload size.");
        var data = new byte[length];
        if (length > 0) Buffer.BlockCopy(bytes, offset, data, 0, length);

        var previous = incoming.Get(cacheKey);
        if (previous == null || previous.Baseline != baseline || previous.Revision != from || pending.Contains(cacheKey))
        {
            if (pending.Count >= 4096 && !pending.Contains(cacheKey)) throw new InvalidDataException("Too many pending state repairs.");
            if (pending.Add(cacheKey))
            {
                Log.Debug($"[network] field repair requested packet={WireContract.PacketName(original)} id={original} keyBytes={keyLength} baseline={baseline} localBaseline={previous?.Baseline} expectedRevision={from} localRevision={previous?.Revision} pending={pending.Count}");
                sendControl?.Invoke(WriteRequest(original, key));
            }
            return null;
        }
        var restored = FieldDeltaCodec.Apply(previous.State.Bytes, previous.State.Fields, data);
        var current = PacketStateRegistry.Describe(restored);
        if (current == null || !current.CacheKey.Equals(cacheKey) || BitConverter.ToUInt16(restored, 0) != original)
            throw new InvalidDataException("Field patch changed its identity.");
        incoming.Put(current, baseline, to);
        return restored;
    }

    private byte[] Route(byte[] bytes, bool sending, int depth, RouteScope[] routes = null)
    {
        if (depth >= 8) throw new InvalidDataException("State envelope nesting limit exceeded.");
        var codec = sending ? routerWriter : routerReader;
        var planet = BitConverter.ToUInt16(bytes, 0) == planetId;
        var scope = 0;
        byte[][] children;
        if (planet)
        { var packet = codec.ReadFieldLayout<PlanetBroadcastPacket>(bytes, out _); scope = packet.PlanetId; children = packet.PacketObjects; }
        else
        { var packet = codec.ReadFieldLayout<StarBroadcastPacket>(bytes, out _); scope = packet.StarId; children = packet.PacketObjects; }
        if (children == null || children.Length > PlanetBroadcastPacket.MaxPacketObjects) throw new InvalidDataException("Invalid state envelope.");
        RouteScope[] path = null;
        if (sending)
        {
            path = new RouteScope[(routes?.Length ?? 0) + 1];
            if (routes != null) Array.Copy(routes, path, routes.Length);
            path[path.Length - 1] = new RouteScope(planet, scope);
        }
        List<byte[]> result = null;
        for (var i = 0; i < children.Length; i++)
        {
            var child = children[i];
            var transformed = child == null || child.Length == 0 ? child :
                sending ? Encode(child, depth + 1, path) : Decode(child, depth + 1);
            if (result == null && !ReferenceEquals(child, transformed))
            {
                result = new List<byte[]>(children.Length);
                for (var j = 0; j < i; j++) result.Add(children[j]);
            }
            if (result != null && (transformed != null || child == null)) result.Add(transformed);
        }
        if (result == null) return bytes;
        return planet ? codec.Write(new PlanetBroadcastPacket(result.ToArray(), scope)) : codec.Write(new StarBroadcastPacket(result.ToArray(), scope));
    }

    // Slim 10-11B header + key: [deltaId:2][origId:2][keyLen:VarUInt][key][hash32:4][from:VarUInt][patch...]
    private static byte[] WriteDelta(ushort id, byte[] key, uint baseline, long from, byte[] patch)
    {
        var keyLenSize = VarInt.SizeOfVarUInt((ulong)key.Length);
        var fromSize = VarInt.SizeOfVarUInt((ulong)from);
        var total = 2 + 2 + keyLenSize + key.Length + 4 + fromSize + patch.Length;
        var buffer = new byte[total];
        var pos = 0;
        buffer[pos++] = (byte)deltaId;
        buffer[pos++] = (byte)(deltaId >> 8);
        buffer[pos++] = (byte)id;
        buffer[pos++] = (byte)(id >> 8);
        pos = VarInt.WriteVarUInt(buffer, pos, (ulong)key.Length);
        if (key.Length > 0)
        {
            Buffer.BlockCopy(key, 0, buffer, pos, key.Length);
            pos += key.Length;
        }
        buffer[pos++] = (byte)baseline;
        buffer[pos++] = (byte)(baseline >> 8);
        buffer[pos++] = (byte)(baseline >> 16);
        buffer[pos++] = (byte)(baseline >> 24);
        pos = VarInt.WriteVarUInt(buffer, pos, (ulong)from);
        Buffer.BlockCopy(patch, 0, buffer, pos, patch.Length);
        return buffer;
    }

    private static byte[] WriteRequest(ushort id, byte[] key)
    {
        var keyLenSize = VarInt.SizeOfVarUInt((ulong)key.Length);
        var total = 2 + 2 + keyLenSize + key.Length;
        var buffer = new byte[total];
        var pos = 0;
        buffer[pos++] = (byte)requestId;
        buffer[pos++] = (byte)(requestId >> 8);
        buffer[pos++] = (byte)id;
        buffer[pos++] = (byte)(id >> 8);
        pos = VarInt.WriteVarUInt(buffer, pos, (ulong)key.Length);
        if (key.Length > 0) Buffer.BlockCopy(key, 0, buffer, pos, key.Length);
        return buffer;
    }

    private readonly struct RouteScope(bool planet, int scope)
    {
        public bool Planet { get; } = planet;
        public int Scope { get; } = scope;
    }

    private sealed class Entry
    {
        public SerializedState State;
        public uint Baseline;
        public long Revision;
        public LinkedListNode<StateCacheKey> Node;
        public RouteScope[] Routes;
        public int Cost => State.Bytes.Length + State.Key.Length + State.Fields.Length * 16 + (Routes?.Length ?? 0) * 8 + 128;
    }

    private sealed class Cache(StateDeltaChannel owner, int maxBytes)
    {
        private readonly Dictionary<StateCacheKey, Entry> entries = new();
        private readonly LinkedList<StateCacheKey> lru = new();
        public long Bytes { get; private set; }

        public Entry Get(StateCacheKey key)
        {
            if (!entries.TryGetValue(key, out var entry)) return null;
            lru.Remove(entry.Node); lru.AddLast(entry.Node); return entry;
        }

        public void Remove(StateCacheKey key)
        {
            if (!entries.TryGetValue(key, out var entry)) return;
            entries.Remove(key); lru.Remove(entry.Node); Bytes -= entry.Cost;
            owner.ReleaseGlobal(entry.Cost);
        }

        public void Put(SerializedState state, uint baseline, long revision, RouteScope[] routes = null)
        {
            if (entries.TryGetValue(state.CacheKey, out var entry))
            {
                lru.Remove(entry.Node); entries.Remove(state.CacheKey); Bytes -= entry.Cost;
                owner.ReleaseGlobal(entry.Cost);
            }
            else entry = new Entry();
            entry.State = state; entry.Baseline = baseline; entry.Revision = revision; entry.Routes = routes;
            var effectiveMax = owner.EffectiveCacheLimit(maxBytes);
            if (entry.Cost > effectiveMax) return;
            while (lru.Count > 0 && (lru.Count >= 65536 || Bytes + entry.Cost > effectiveMax)) Remove(lru.First.Value);
            // Hard global cap: reserve atomically so concurrent channels cannot overshoot the
            // configured budget. A refused reservation drops only this new entry.
            if (!owner.TryReserveGlobal(entry.Cost)) return;
            if (entry.Node == null) entry.Node = new LinkedListNode<StateCacheKey>(state.CacheKey);
            lru.AddLast(entry.Node); entries.Add(state.CacheKey, entry); Bytes += entry.Cost;
        }

        public void TrimToLimit()
        {
            var limit = owner.EffectiveCacheLimit(maxBytes);
            while (lru.Count > 0 && (lru.Count >= 65536 || Bytes > limit)) Remove(lru.First.Value);
        }

        public void Clear()
        {
            if (Bytes > 0) owner.ReleaseGlobal(Bytes);
            entries.Clear(); lru.Clear(); Bytes = 0;
        }
    }
}
