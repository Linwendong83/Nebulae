#region

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using BepInEx;
using NebulaeModel.DataStructures;
using NebulaeModel.Networking;
using NebulaeModel.Packets.Warning;

#endregion

namespace NebulaeWorld.Warning;

internal partial class WarningManager : IDisposable
{
    public readonly ToggleSwitch IsIncomingMonitorPacket = new();
    public readonly ToggleSwitch IsIncomingBroadcast = new();
    public readonly ToggleSwitch IsIncomingMarkerPacket = new();
    private int idleCycle;
    private int lastContentHash;

    private ConcurrentBag<NebulaeConnection> requesters = [];
    private WarningDataPacket warningDataPacket = new();
    private WarningSignalPacket warningSignalPacket = new() { Signals = new int[8], Counts = new int[8] };
    private WarningSystem ws;

    public int TickSignal { get; set; }
    public int TickData { get; set; }
    public long LastRequestTime { get; set; }

    public void Dispose()
    {
        requesters = null;
        warningSignalPacket = null;
        warningDataPacket = null;
        GC.SuppressFinalize(this);
    }

    public void HandleRequest(WarningDataRequest packet, NebulaeConnection conn)
    {
        if (packet.Event == WarningRequestEvent.Signal)
        {
            conn.SendPacket(CaptureGreenPrebuildWarningPreferences());
            conn.SendPacket(warningSignalPacket);
        }
        else
        {
            if (warningSignalPacket.Tick == warningDataPacket.Tick)
            {
                // warningDataPacket is latest, no need to update
                conn.SendPacket(warningDataPacket);
            }
            else
            {
                // Send warningDataPacket after updating is done
                requesters.Add(conn);
            }
        }
    }

    public void SendBroadcastIfNeeded()
    {
        ws = GameMain.data.warningSystem;
        var hasChanged = CheckAndUpdateSignal();
        var contentHash = ComputeActiveContentHash();
        if (contentHash != lastContentHash)
        {
            lastContentHash = contentHash;
            hasChanged = true;
        }
        if (hasChanged)
        {
            warningSignalPacket.Tick = unchecked((int)GameMain.gameTick);
            Multiplayer.Session.Network.SendPacket(warningSignalPacket);
            idleCycle = 0;
        }
        else if (ws.warningSignalCount > 0 && ++idleCycle > 60)
        {
            // Keep periodic refresh only while warnings are active; skip completely when signal count is 0.
            warningSignalPacket.Tick = unchecked((int)GameMain.gameTick);
            Multiplayer.Session.Network.SendPacket(warningSignalPacket);
            idleCycle = 0;
        }
        if (requesters.IsEmpty)
        {
            return;
        }
        using (var writer = new BinaryUtils.Writer())
        {
            warningDataPacket.ActiveWarningCount = ExportBinaryData(writer.BinaryWriter);
            warningDataPacket.BinaryData = writer.CloseAndGetBytes();
            warningDataPacket.Tick = warningSignalPacket.Tick;
        }
        byte[] raw = null;
        while (requesters.TryTake(out var conn))
        {
            raw ??= Multiplayer.Session.Server.WriteOnce(warningDataPacket);
            conn.SendRawPacket(raw);
        }
    }

    private int ComputeActiveContentHash()
    {
        if (ws == null || ws.warningSignalCount == 0) return 0;
        unchecked
        {
            var hash = 17;
            var pool = ws.warningPool;
            for (var i = 1; i < ws.warningCursor; i++)
            {
                var data = pool[i];
                if (data.id != i || data.state <= 0) continue;
                hash = hash * 31 + data.signalId;
                hash = hash * 31 + data.detailId1;
                hash = hash * 31 + data.astroId;
                // ExportBinaryData also carries the local position and (for trash) the object id;
                // a moved warning or a changed trash target must refresh clients immediately.
                hash = hash * 31 + WireBits.FromSingle(data.localPos.x);
                hash = hash * 31 + WireBits.FromSingle(data.localPos.y);
                hash = hash * 31 + WireBits.FromSingle(data.localPos.z);
                hash = hash * 31 + (data.factoryId == WarningData.TRASH_SYSTEM ? data.objectId : -1);
            }
            return hash;
        }
    }

    private bool CheckAndUpdateSignal()
    {
        var hasChanged = warningSignalPacket.SignalCount != ws.warningSignalCount;
        warningSignalPacket.SignalCount = ws.warningSignalCount;
        if (hasChanged)
        {
            warningSignalPacket.SignalCount = ws.warningSignalCount;
            warningSignalPacket.Signals = new int[warningSignalPacket.SignalCount];
            warningSignalPacket.Counts = new int[warningSignalPacket.SignalCount];
        }
        for (var i = 0; i < ws.warningSignalCount; i++)
        {
            var signalId = ws.warningSignals[i];
            if (warningSignalPacket.Signals[i] == signalId && warningSignalPacket.Counts[i] == ws.warningCounts[signalId])
            {
                continue;
            }
            warningSignalPacket.Signals[i] = signalId;
            warningSignalPacket.Counts[i] = ws.warningCounts[signalId];
            hasChanged = true;
        }

        return hasChanged;
    }

    private int ExportBinaryData(BinaryWriter bw)
    {
        var activeWarningCount = 0;
        var warningPool = ws.warningPool;
        //index start from 1 in warningPool
        for (var i = 1; i < ws.warningCursor; i++)
        {
            var data = warningPool[i];
            if (data.id != i || data.state <= 0)
            {
                continue;
            }
            bw.Write(data.signalId);
            bw.Write(data.detailId1);
            bw.Write(data.astroId);
            bw.Write(data.localPos.x);
            bw.Write(data.localPos.y);
            bw.Write(data.localPos.z);

            var trashId = data.factoryId == WarningData.TRASH_SYSTEM ? data.objectId : -1;
            bw.Write(trashId);

            activeWarningCount++;
        }
        return activeWarningCount;
    }

    public void ImportBinaryData(BinaryReader br, int activeWarningCount)
    {
        ws = GameMain.data.warningSystem;
        // Snapshots repack warning indices. Clear the old line order before shrinking the cursor,
        // since native line synchronization only visits indices below the new cursor.
        ws.ClearWarningLineOrder();
        // Also discard removed entries and metadata that the snapshot does not transmit.
        Array.Clear(ws.warningPool, 0, ws.warningCursor);
        var newCapacity = ws.warningCapacity;
        while (activeWarningCount + 1 > newCapacity)
        {
            newCapacity *= 2;
        }
        if (newCapacity > ws.warningCapacity)
        {
            ws.SetWarningCapacity(newCapacity);
        }
        ws.warningCursor = activeWarningCount + 1;

        var warningPool = GameMain.data.warningSystem.warningPool;
        var container = GameMain.data.trashSystem.container;

        //index start from 1 in warningPool
        for (var i = 1; i <= activeWarningCount; i++)
        {
            // factoryId is not synced to skip WarningLogic update in client
            warningPool[i].id = i;
            warningPool[i].state = 1;
            warningPool[i].signalId = br.ReadInt32();
            warningPool[i].detailId1 = br.ReadInt32();
            // localPos is base on astroId
            warningPool[i].astroId = br.ReadInt32();
            warningPool[i].localPos.x = br.ReadSingle();
            warningPool[i].localPos.y = br.ReadSingle();
            warningPool[i].localPos.z = br.ReadSingle();

            // reassign warningId for trash
            var trashId = br.ReadInt32();
            if (trashId < 0 || trashId >= container.trashCursor
                || container.trashObjPool[trashId].item <= 0) continue;

            // assign warningId in trashData only if the trash item exist
            container.trashDataPool[trashId].warningId = i;
        }
    }

    public static void DisplayTemporaryWarning(string warningText, int millisecond)
    {
        DisplayCriticalWarning(warningText);
        ThreadingHelper.Instance.StartAsyncInvoke(() =>
        {
            Thread.Sleep(millisecond);
            return RemoveCriticalWarning;
        });
    }

    public static void DisplayCriticalWarning(string warningText)
    {
        var warningSystem = GameMain.data.warningSystem;
        const ECriticalWarning id = ECriticalWarning.Null;

        if (warningSystem.criticalWarnings.TryGetValue(id, out var value))
        {
            if (value.warningParam == 0)
            {
                return;
            }

            value.warningParam = 0;
            value.Update();
            warningSystem.UpdateCriticalWarningText();
        }
        else
        {
            var data = new CriticalWarningData(id, 0) { warningText = warningText };
            warningSystem.criticalWarnings.Add(id, data);
            warningSystem.UpdateCriticalWarningText();
        }
    }

    private static void RemoveCriticalWarning()
    {
        GameMain.data.warningSystem.UnsetCriticalWarning(ECriticalWarning.Null);
    }
}
