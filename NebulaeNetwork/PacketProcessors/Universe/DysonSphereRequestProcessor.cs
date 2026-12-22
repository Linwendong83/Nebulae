#region

using System;
using System.Collections.Generic;
using NebulaeModel.Networking;
using NebulaeModel.Packets;
using NebulaeModel.Packets.GameStates;
using NebulaeModel.Packets.Universe;
using NebulaeWorld;

#endregion

namespace NebulaeNetwork.PacketProcessors.Universe;
internal class DysonSphereRequestProcessor : PacketProcessor<DysonSphereLoadRequest>
{
    protected override void ProcessPacket(DysonSphereLoadRequest packet, NebulaeConnection conn)
    {
        if (IsClient)
        {
            return;
        }
        var spheres = GameMain.data?.dysonSpheres;
        if (spheres == null || (packet.Event != DysonSphereRequestEvent.List &&
            (packet.StarIndex < 0 || packet.StarIndex >= spheres.Length))) return;
        switch (packet.Event)
        {
            case DysonSphereRequestEvent.List:
                using (var writer = new BinaryUtils.Writer())
                {
                    var list = new List<int>();
                    for (var i = 0; i < GameMain.data.dysonSpheres.Length; ++i)
                    {
                        if (GameMain.data.dysonSpheres[i] != null)
                        {
                            list.Add(i);
                        }
                    }
                    writer.BinaryWriter.Write(list.Count);
                    foreach (var starIndex in list)
                    {
                        writer.BinaryWriter.Write(starIndex);
                    }
                    conn.SendPacket(new DysonSphereData(packet.StarIndex, writer.CloseAndGetBytes(),
                        DysonSphereRespondEvent.List));
                }
                break;
            case DysonSphereRequestEvent.Load:
                var dysonSphere = GameMain.data.CreateDysonSphere(packet.StarIndex);
                SendDysonSphere(conn, packet.StarIndex, dysonSphere, packet.RequestId);
                break;
            case DysonSphereRequestEvent.Unload:
                Multiplayer.Session.DysonSpheres.UnRegisterPlayer(conn, packet.StarIndex);
                break;

            case DysonSphereRequestEvent.Query:
                // Ignore query if dyson sphere doesn't exist on host
                if (packet.StarIndex < 0 || packet.StarIndex >= GameMain.data.galaxy.starCount)
                {
                    return;
                }
                dysonSphere = GameMain.data.dysonSpheres[packet.StarIndex];
                if (dysonSphere == null)
                {
                    conn.SendPacket(new DysonSphereData(packet.StarIndex, Array.Empty<byte>(),
                        DysonSphereRespondEvent.Missing, packet.RequestId));
                    return;
                }
                SendDysonSphere(conn, packet.StarIndex, dysonSphere, packet.RequestId);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(packet), "Unknown DysonSphereRequestEvent: " + packet.Event);
        }
    }

    /// <summary>
    /// Exports the sphere on the main thread, Zstd Level 3 compresses it on a background thread and
    /// resumes sending on the main thread. A causal barrier keeps later realtime game updates from
    /// overtaking the snapshot while compression / its 32 KiB bulk chunks are in flight.
    /// </summary>
    private static void SendDysonSphere(NebulaeConnection conn, int starIndex, DysonSphere dysonSphere, int requestId)
    {
        var session = Multiplayer.Session;
        var snapshotTick = GameMain.gameTick;
        byte[] raw;
        using (var writer = new BinaryUtils.RawWriter())
        {
            dysonSphere.Export(writer.BinaryWriter);
            raw = writer.CloseAndGetBytes();
        }
        conn.BeginBulkBarrier();
        BinaryUtils.CompressZstdInBackground(new[] { raw },
            compressed =>
            {
                if (conn.IsStopped || !ReferenceEquals(Multiplayer.Session, session) || session.Server == null)
                {
                    conn.CancelBulkBarrier();
                    return;
                }
                try
                {
                    var data = compressed[0];
                    conn.SendPacket(new FragmentInfo(data.Length));
                    conn.SendPacket(new DysonSphereData(starIndex, data, DysonSphereRespondEvent.Load,
                        requestId, snapshotTick));
                    session.DysonSpheres.RegisterPlayer(conn, starIndex);
                    conn.CommitBulkBarrier();
                }
                catch (Exception error)
                {
                    conn.CancelBulkBarrier();
                    FailSnapshot(conn, error);
                }
            },
            error =>
            {
                conn.CancelBulkBarrier();
                FailSnapshot(conn, error);
            });
    }

    private static void FailSnapshot(NebulaeConnection conn, Exception error)
    {
        if (conn.IsStopped) return;
        NebulaeModel.Logger.Diagnostics.Error("dyson-snapshot:" + conn.Id, () => $"[network] dyson snapshot failed connection={conn.Id} status={conn.ConnectionStatus}", error);
        try { conn.StopSending(); } catch { }
        try { conn.peerSocket?.Close((ushort)DisconnectionReason.InvalidData, "Dyson sphere snapshot failed"); }
        catch { }
    }
}
