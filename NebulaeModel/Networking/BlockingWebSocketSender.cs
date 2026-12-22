using System.Diagnostics;
using WebSocketSharp;

namespace NebulaeModel.Networking;

/// <summary>
/// Zero-reflection direct binary send over WebSocketSharp, eliminating MethodInfo.Invoke,
/// MemoryStream boxing, and redundant payload copies. Records write duration for HoL backpressure.
/// </summary>
internal static class BlockingWebSocketSender
{
    internal static bool Send(WebSocket socket, byte[] bytes) => Send(socket, bytes, out _);

    internal static bool Send(WebSocket socket, byte[] bytes, out double elapsedMs)
    {
        if (socket == null || bytes == null)
        {
            elapsedMs = 0;
            return false;
        }
        var start = Stopwatch.GetTimestamp();
        var ok = socket.SendBinary(bytes, 0, bytes.Length);
        elapsedMs = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
        return ok;
    }
}
