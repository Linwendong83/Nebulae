#region

using System;
using System.Text.RegularExpressions;
using WebSocketSharp;

#endregion

namespace NebulaeModel.Logger;

internal static class Log
{
    private static ILogger logger;
    public static string LastErrorMsg { get; set; }
    public static int PatchDiagnosticCount { get; private set; }
    private static bool recordingPatchDiagnostics;

    public static void BeginPatchAudit()
    {
        PatchDiagnosticCount = 0;
        recordingPatchDiagnostics = true;
    }

    public static void EndPatchAudit() => recordingPatchDiagnostics = false;

    public static void Init(ILogger logger)
    {
        Log.logger = logger;
    }

    public static void Debug(string message)
    {
        logger?.LogDebug(message);
    }

    public static void Debug(object message)
    {
        Debug(message?.ToString());
    }

    public static void Info(string message)
    {
        logger?.LogInfo(message);
    }

    public static void Warn(string message)
    {
        if (recordingPatchDiagnostics) PatchDiagnosticCount++;
        logger?.LogWarning(message);
    }

    public static void Warn(object message)
    {
        Warn(message?.ToString());
    }

    public static void Error(string message)
    {
        ErrorWithoutPopup(message);
        if (UIFatalErrorTip.instance != null)
        {
            // Test if current code is executing on the main unity thread
            if (BepInEx.ThreadingHelper.Instance.InvokeRequired)
            {
                // ShowError has Unity API and needs to call on the main thread
                BepInEx.ThreadingHelper.Instance.StartSyncInvoke(() =>
                {
                    // We just want to use the window to show the error message, so leave GameMain.errored as the original value
                    var tmp = GameMain.errored;
                    UIFatalErrorTip.instance.ShowError("[Nebulae Error] " + message, "");
                    GameMain.errored = tmp;
                });
                return;
            }
            // Same contract as the threaded branch: the window displays the message, the game's own
            // error state is not ours to set. Leaving it raised made the exit autosave treat a
            // mod-side error as a game crash and write to the errored slot.
            var tmp = GameMain.errored;
            UIFatalErrorTip.instance.ShowError("[Nebulae Error] " + message, "");
            GameMain.errored = tmp;
        }
    }

    public static void Error(Exception ex)
    {
        Error(ex?.ToString());
    }

    public static void Error(string message, Exception ex)
    {
        Error(message + (ex == null ? "" : "\n" + ex));
    }

    // Background failures must not open Unity UI or produce a popup for every failed tick.
    public static void ErrorWithoutPopup(string message, Exception ex = null)
    {
        if (recordingPatchDiagnostics) PatchDiagnosticCount++;
        var detail = message + (ex == null ? "" : "\n" + ex);
        logger?.LogError(detail);
        LastErrorMsg = detail;
    }

    public static void SocketOutput(LogData data, string _)
    {
        // Mono exception messages from failed socket writes can carry embedded/trailing NUL padding
        // (for instance before a trailing period in IOException messages).
        var log = data.ToString().Replace("\0", "").TrimEnd();
        var keyMessage = data.Message?.Replace("\0", "").TrimEnd() ?? "";
        const string Ipv4Regex = @"\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}";
        const string Ipv6Regex = "([0-9a-fA-F]{1,4}:){7,7}[0-9a-fA-F]{1,4}";
        log = Regex.Replace(log, Ipv4Regex, "(IPv4 Address)");
        log = Regex.Replace(log, Ipv6Regex, "(IPv6 Address)");

        if (data.Level >= LogLevel.Error && !SocketLogPolicy.IsTransportFailure(data.Caller?.GetMethod()))
        {
            Diagnostics.Error("socket:error:" + data.Level + ":" + keyMessage, () => log);
        }
        else if (data.Level >= LogLevel.Warn)
        {
            // A transport warning must not throttle a callback error with the same text.
            Diagnostics.Warn("socket:warning:" + data.Level + ":" + keyMessage, () => log);
        }
        else Debug(log);
    }
}
