using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using NebulaeModel.DataStructures;
using NebulaeModel.Networking.Serialization;

namespace NebulaeModel.Networking;

internal enum PacketSyncKind { State, Operation, Snapshot, Control, Authority, Router }

/// <summary>Allocation-free value-type cache key for StateDeltaChannel.</summary>
internal readonly struct StateCacheKey : IEquatable<StateCacheKey>
{
    public readonly ushort Id;
    public readonly byte[] Key;
    private readonly int hash;

    public StateCacheKey(ushort id, byte[] key)
    {
        Id = id;
        Key = key ?? Array.Empty<byte>();
        unchecked
        {
            var h = 2166136261U;
            h = (h ^ id) * 16777619U;
            for (var i = 0; i < Key.Length; i++) h = (h ^ Key[i]) * 16777619U;
            hash = (int)h;
        }
    }

    public bool Equals(StateCacheKey other) =>
        Id == other.Id && hash == other.hash && FieldDeltaCodec.Equal(Key, other.Key);

    public override bool Equals(object obj) => obj is StateCacheKey other && Equals(other);
    public override int GetHashCode() => hash;
}

internal sealed class SerializedState
{
    public byte[] Bytes { get; set; }
    public WireField[] Fields { get; set; }
    public byte[] Key { get; set; }
    public StateCacheKey CacheKey { get; set; }
}

/// <summary>Explicit policies use wire orders, not type or property names, after registration.</summary>
internal static partial class PacketStateRegistry
{
    private const int PacketIdBytes = sizeof(ushort);
    // deltaId(2) + origId(2) + keyLen(1 minimum) + hash32(4) + from(1 minimum for from < 128)
    internal const int MinDeltaHeaderBytes = 10;

    private sealed class Policy
    {
        public PacketSyncKind Kind;
        public ConditionalWeakTable<byte[], SerializedState>.CreateValueCallback Describe;
    }
    private static readonly Policy[] policies = new Policy[1024];
    private static readonly ConditionalWeakTable<byte[], SerializedState> descriptions = new();
    private static readonly NebulaeNetPacketProcessor decoder = new();
    private static readonly SerializedState ignored = new();

    static PacketStateRegistry()
    {
        PacketUtils.RegisterNestedTypes(decoder);
        RegisterPolicies();
    }

    public static bool Contains(Type type)
    {
        var id = WireContract.PacketId(type);
        return id < policies.Length && policies[id] != null;
    }
    public static PacketSyncKind Kind(Type type) => policies[WireContract.PacketId(type)].Kind;
    public static bool IsState(ushort id) => id < policies.Length && policies[id]?.Describe != null;
    public static StateCacheKey CacheKey(ushort id, byte[] key) => new(id, key);

    public static SerializedState Describe(byte[] bytes)
    {
        if (bytes == null || bytes.Length < PacketIdBytes) return null;
        var id = BitConverter.ToUInt16(bytes, 0);
        if (id >= policies.Length) return null;
        var policy = policies[id];
        if (policy?.Describe == null) return null;
        if (descriptions.TryGetValue(bytes, out var cached)) return ReferenceEquals(cached, ignored) ? null : cached;
        var state = descriptions.GetValue(bytes, policy.Describe);
        return ReferenceEquals(state, ignored) ? null : state;
    }

    private static void Add<T>(PacketSyncKind kind) where T : class, new() =>
        policies[WireContract.PacketId(typeof(T))] = new Policy { Kind = kind };

    private static void State<T>(int[] keyOrders, Func<T, bool> eligible = null) where T : class, new()
    {
        var id = WireContract.PacketId(typeof(T));
        var properties = WireContract.Properties(typeof(T));
        var orders = properties.Select(p => p.GetCustomAttributes(typeof(WireOrderAttribute), true).Cast<WireOrderAttribute>().Single().Order).ToArray();
        var keys = keyOrders.Select(order => Array.IndexOf(orders, order)).ToArray();
        if (keys.Any(index => index < 0)) throw new InvalidTypeException("Invalid state identity for " + typeof(T));
        var types = properties.Select(p => p.PropertyType).ToArray();
        var widths = types.Select(FixedWidth).ToArray();
        // Updated admission formula reflecting 2B PacketId, 10-11B delta header, and scalar mode-byte removal.
        // A packet with no serialized properties has no changed field to encode; admitting it
        // through the delta formula would leave minFieldWidth at int.MaxValue and overflow.
        if (types.Length > 0 && widths.All(width => width > 0))
        {
            var fieldCount = 0;
            var minFieldWidth = int.MaxValue;
            for (var i = 0; i < types.Length; i++)
            {
                var unit = types[i] == typeof(Float3) || types[i] == typeof(Float4) ? 4 : types[i] == typeof(Double3) ? 8 : widths[i];
                fieldCount += widths[i] / unit;
                if (unit < minFieldWidth) minFieldWidth = unit;
            }
            var keySizeCheck = keys.Sum(index => widths[index]);
            var payloadSize = widths.Sum();
            // The leading PacketId WireField is part of the field table and its change mask.
            var wireFieldCount = fieldCount + 1;
            var minDeltaSize = MinDeltaHeaderBytes + keySizeCheck + 1 + (wireFieldCount + 7) / 8 + minFieldWidth;
            if (payloadSize + PacketIdBytes <= minDeltaSize)
            {
                policies[id] = new Policy { Kind = PacketSyncKind.State };
                return;
            }
        }
        if (eligible == null && widths.All(width => width > 0))
        {
            var fields = new List<WireField> { new(0, PacketIdBytes, fixedSize: true) };
            var keyFields = new List<WireField>();
            var offset = PacketIdBytes;
            for (var i = 0; i < types.Length; i++)
            {
                if (keys.Contains(i)) keyFields.Add(new WireField(offset, widths[i], fixedSize: true));
                var unit = types[i] == typeof(Float3) || types[i] == typeof(Float4) ? 4 : types[i] == typeof(Double3) ? 8 : widths[i];
                for (var part = 0; part < widths[i]; part += unit) fields.Add(new WireField(offset + part, unit, fixedSize: true));
                offset += widths[i];
            }
            var layout = fields.ToArray(); var identityFields = keyFields.ToArray();
            var size = offset; var keySize = identityFields.Sum(field => field.Length);
            policies[id] = new Policy
            {
                Kind = PacketSyncKind.State,
                Describe = bytes =>
                {
                    if (bytes.Length != size) throw new InvalidDataException("Invalid fixed state size.");
                    var identity = keySize == 0 ? Array.Empty<byte>() : new byte[keySize];
                    var position = 0;
                    foreach (var field in identityFields)
                    { Buffer.BlockCopy(bytes, field.Offset, identity, position, field.Length); position += field.Length; }
                    return new SerializedState { Bytes = bytes, Fields = layout, Key = identity, CacheKey = new StateCacheKey(id, identity) };
                }
            };
            return;
        }
        policies[id] = new Policy
        {
            Kind = PacketSyncKind.State,
            Describe = bytes =>
            {
                T packet; int[] ends;
                lock (decoder) packet = decoder.ReadFieldLayout<T>(bytes, out ends);
                if (eligible != null && !eligible(packet)) return ignored;
                if (ends.Length != types.Length) throw new InvalidDataException("Invalid state fields.");
                var fields = new List<WireField> { new(0, PacketIdBytes, fixedSize: true) };
                var keyBytes = new List<byte>();
                var offset = PacketIdBytes;
                for (var i = 0; i < ends.Length; i++)
                {
                    var length = ends[i] - offset;
                    if (keys.Contains(i))
                        for (var k = 0; k < length; k++) keyBytes.Add(bytes[offset + k]);
                    var type = types[i];
                    var unit = type == typeof(Float3) || type == typeof(Float4) ? 4 : type == typeof(Double3) ? 8 : 0;
                    if (unit > 0)
                    {
                        for (var part = 0; part < length; part += unit) fields.Add(new WireField(offset + part, unit, fixedSize: true));
                    }
                    else
                    {
                        var isFixedScalar = widths[i] > 0;
                        var element = type.IsArray ? PrimitiveSize(type.GetElementType()) : 0;
                        // Primitive arrays use a 4-byte int length prefix, except char[]: it is
                        // written by NetSerializer's auto array path, which uses a 2-byte ushort.
                        var prefix = element == 0 ? 0 : (type.GetElementType() == typeof(char) ? 2 : 4);
                        fields.Add(new WireField(offset, length, element, prefix, fixedSize: isFixedScalar));
                    }
                    offset = ends[i];
                }
                var identity = keyBytes.Count == 0 ? Array.Empty<byte>() : keyBytes.ToArray();
                if (identity.Length > 4096 || !FieldDeltaCodec.ValidLayout(bytes, fields)) throw new InvalidDataException("Invalid state layout.");
                return new SerializedState { Bytes = bytes, Fields = fields.ToArray(), Key = identity, CacheKey = new StateCacheKey(id, identity) };
            }
        };
    }

    private static int PrimitiveSize(Type type) => type == typeof(byte) || type == typeof(sbyte) || type == typeof(bool) ? 1 :
        type == typeof(short) || type == typeof(ushort) || type == typeof(char) ? 2 :
        type == typeof(int) || type == typeof(uint) || type == typeof(float) ? 4 :
        type == typeof(long) || type == typeof(ulong) || type == typeof(double) ? 8 : 0;

    private static int FixedWidth(Type type) => type.IsEnum ? PrimitiveSize(Enum.GetUnderlyingType(type)) :
        type == typeof(Float3) ? 12 : type == typeof(Float4) ? 16 : type == typeof(Double3) ? 24 : PrimitiveSize(type);

    static partial void RegisterPolicies();
}
