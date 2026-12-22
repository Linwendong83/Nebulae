using System;
using System.IO;
using System.Linq;
using NebulaeModel.Networking;

namespace NebulaeModel.DataStructures;

// Configuration and identity only. Inventory and simulation outcomes are separate streams.
internal sealed class FacilityDirectoryEntry
{
    public int PlanetId, EntityId, Id, GId, ProtoId;
    public EControlPanelEntryType Type;
    public string Name = "", Tags = "", Comment = "";
    public int[] Items = Array.Empty<int>(), LocalModes = Array.Empty<int>(), RemoteModes = Array.Empty<int>();
    public int PlayerMode, StorageMode;

    public bool Matches(in ControlPanelFilter filter)
    {
        if (((int)filter.typeFilter & (1 << (int)Type)) == 0) return false;
        var search = filter.searchFilter;
        if (!string.IsNullOrWhiteSpace(search))
        {
            var byId = int.TryParse(search, out var id) && id == Id;
            if (Type == EControlPanelEntryType.Dispenser)
            { if (int.TryParse(search, out _) && !byId) return false; }
            else if (!byId && !Contains(Name, search) && !(Type == EControlPanelEntryType.Marker && Contains(Comment, search))) return false;
        }
        if (Type == EControlPanelEntryType.Marker)
            return string.IsNullOrWhiteSpace(filter.tagFilter) || Tags.Split(';').Intersect(filter.tagFilter.Split(';')).Any();
        if (Type == EControlPanelEntryType.Dispenser)
        {
            var item = Items.Length == 0 ? 0 : Items[0];
            return (!filter.hasItemFilter || filter.ItemFilterPass(item) || (item < 0 && PlayerMode == (int)EPlayerDeliveryMode.Recycle)) &&
                (filter.stateFilter == -1 || (StorageMode > 0 && (filter.stateFilter == 0 || filter.stateFilter == StorageMode)) ||
                 (PlayerMode > 0 && (uint)(filter.stateFilter - PlayerMode - 9) <= 2u));
        }
        if (!filter.hasItemFilter && filter.stateFilter == -1) return true;
        var local = (filter.typeFilter & (ControlPanelFilter.EEntryFilter.LocalStation | ControlPanelFilter.EEntryFilter.VeinCollector)) != 0;
        var modes = local ? LocalModes : RemoteModes;
        for (var i = 0; i < Items.Length; i++)
            if ((!filter.hasItemFilter || filter.ItemFilterPass(Items[i])) &&
                (filter.stateFilter == -1 || (Items[i] > 0 && modes[i] == filter.stateFilter))) return true;
        return false;
    }

    private static bool Contains(string value, string search) => value?.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0;

    public void Write(BinaryWriter w) => WriteCompact(w, includePlanetId: true);

    public void WriteCompact(BinaryWriter w, bool includePlanetId)
    {
        if (includePlanetId) VarInt.WriteVarUInt(w, (ulong)PlanetId);
        VarInt.WriteVarUInt(w, (ulong)EntityId);
        VarInt.WriteVarUInt(w, (ulong)Id);
        VarInt.WriteVarUInt(w, (ulong)Math.Max(0, GId));
        w.Write(unchecked((ushort)ProtoId));
        w.Write((byte)Type);
        w.Write(Name ?? "");
        if (Type == EControlPanelEntryType.Marker)
        {
            w.Write(Tags ?? "");
            w.Write(Comment ?? "");
            return;
        }
        if (Type == EControlPanelEntryType.Dispenser)
        {
            w.Write((byte)PlayerMode);
            w.Write((byte)StorageMode);
            // Dispenser.filter is signed: -1 means Recycle-All. ZigZag keeps that distinct from
            // an item id (old unchecked ushort turned -1 into +65535).
            VarInt.WriteZigZagVarInt(w, Items.Length > 0 ? Items[0] : 0);
            return;
        }
        var count = Math.Min(Items.Length, 255);
        w.Write((byte)count);
        for (var i = 0; i < count; i++)
        {
            w.Write(unchecked((ushort)Items[i]));
            var modes = (byte)(((LocalModes[i] & 0x0F) << 4) | (RemoteModes[i] & 0x0F));
            w.Write(modes);
        }
    }

    public static FacilityDirectoryEntry Read(BinaryReader r) => ReadCompact(r, 0);

    public static FacilityDirectoryEntry ReadCompact(BinaryReader r, int knownPlanetId)
    {
        var planetId = knownPlanetId > 0 ? knownPlanetId : checked((int)VarInt.ReadVarUInt(r));
        var entityId = checked((int)VarInt.ReadVarUInt(r));
        var id = checked((int)VarInt.ReadVarUInt(r));
        var gid = checked((int)VarInt.ReadVarUInt(r));
        var protoId = r.ReadUInt16();
        var type = (EControlPanelEntryType)r.ReadByte();
        if (planetId <= 0 || entityId <= 0 || type <= 0 || (int)type >= 7)
            throw new InvalidDataException("Invalid facility directory entry");
        var entry = new FacilityDirectoryEntry
        {
            PlanetId = planetId,
            EntityId = entityId,
            Id = id,
            GId = gid,
            ProtoId = protoId,
            Type = type,
            Name = r.ReadString()
        };
        if (type == EControlPanelEntryType.Marker)
        {
            entry.Tags = r.ReadString();
            entry.Comment = r.ReadString();
            return entry;
        }
        if (type == EControlPanelEntryType.Dispenser)
        {
            entry.PlayerMode = r.ReadByte();
            entry.StorageMode = r.ReadByte();
            var filter = VarInt.ReadZigZagVarInt(r);
            if (filter < int.MinValue || filter > int.MaxValue)
                throw new InvalidDataException("Invalid dispenser filter");
            entry.Items = new[] { (int)filter };
            entry.LocalModes = new[] { 0 };
            entry.RemoteModes = new[] { 0 };
            return entry;
        }
        var count = r.ReadByte();
        entry.Items = new int[count];
        entry.LocalModes = new int[count];
        entry.RemoteModes = new int[count];
        for (var i = 0; i < count; i++)
        {
            entry.Items[i] = r.ReadUInt16();
            var modes = r.ReadByte();
            entry.LocalModes[i] = (modes >> 4) & 0x0F;
            entry.RemoteModes[i] = modes & 0x0F;
        }
        return entry;
    }
}
