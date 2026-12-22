using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace NebulaeModel.Networking;

/// <summary>
/// Three-lane ordered send scheduler:
///   Lane 0 (urgent):   control frames (bypasses cork and bulk barriers, sent first)
///   Lane 1 (realtime): normal packets grouped into pure NBLE batch frames (max 48 KiB)
///   Lane 2 (bulk):     chunked snapshot streams (32 KiB chunks), interleaved with a write-time
///                      backpressure quota and a bounded realtime burst so neither lane starves.
/// Frame-end corking (enabled only while Connected) parks realtime packets until FlushFrame();
/// Pending/Syncing and urgent sends are never held. EnqueueBulkBarrier / BeginBulkBarrier hold
/// later realtime packets behind outstanding bulk work for causal JoinSync transitions.
/// </summary>
internal sealed class OrderedSendQueue
{
    private const int MaxBatchBytes = 48 * 1024;
    private const double BackpressureThresholdMs = 3.0;
    private const int BulkQuotaNormal = 2;
    private const int BulkQuotaThrottled = 1;
    private const int RealtimeBurstLimit = 4;

    private sealed class QueueItem
    {
        public byte[] Bytes;
        public Func<byte[]> Factory;
        public bool Groupable;
    }

    private sealed class PreparedItem
    {
        public byte[] Delta;
        public bool Groupable;
    }

    private sealed class BulkJob
    {
        public Func<IEnumerable<byte[]>> Factory;
        public IEnumerator<byte[]> Enumerator;
        public long Sequence;
    }

    private sealed class Work
    {
        public int Kind; // 0 urgent, 1 realtime, 2 bulk
        public byte[] Urgent;
        public bool FavorLatency;
    }

    private readonly object sync = new();
    private readonly Queue<byte[]> urgent = new();
    private readonly Queue<QueueItem> realtime = new();
    private readonly Queue<QueueItem> heldRealtime = new();
    private readonly Queue<QueueItem> corked = new();
    private readonly Queue<BulkJob> bulkQueue = new();

    private BulkJob activeBulk;
    private PreparedItem preparedCarry;
    private bool corkEnabled;
    private bool pumping, sending, stopped, failed;
    private bool lastWorkBulk;
    private int bulkRoundRemaining;
    private int realtimeBurst;
    private double lastSendMs;

    // Causal barrier: realtime packets enqueued after the barrier wait until all bulk jobs
    // enqueued up to that barrier have been fully sent. BeginBulkBarrier adds an async hold that
    // is later committed (after the bulk job is enqueued) or cancelled (on failure).
    private long bulkEnqueued, bulkFinished;
    private long barrierBulkTarget;
    private int pendingBarriers;

    private readonly Func<byte[], byte[]> prepareDeltaOnly;
    private readonly Func<IReadOnlyList<byte[]>, bool, byte[]> wrapBatch;
    private readonly Func<byte[], bool, bool, byte[]> wrapSingle;
    private readonly Action<byte[], Action<bool, double>> send;
    private readonly Action<Action> schedule;
    private readonly Action<Exception> onFailure;

    private double oldestQueuedAt;
    private double lastProgressAt;
    private readonly List<byte[]> batchScratch = new();

    public string FailureDiagnostics { get; private set; }
    public string DiagnosticState
    {
        get
        {
            lock (sync)
                return $"queued={realtime.Count} urgent={urgent.Count} held={heldRealtime.Count} corked={corked.Count} bulk={bulkQueue.Count} ready={(activeBulk != null ? 1 : 0)} preparing={pumping} sending={sending} batch={activeBulk != null} lastSendMs={lastSendMs:F2} quota={bulkRoundRemaining} barrier=({pendingBarriers},{bulkFinished}/{barrierBulkTarget}) stopped={stopped} failed={failed} busyFor={(oldestQueuedAt == 0 ? 0 : Logger.Diagnostics.Now - oldestQueuedAt):F1}s";
        }
    }
    public bool DiagnosticBacklogged
    {
        get
        {
            lock (sync)
                return oldestQueuedAt != 0 && (Logger.Diagnostics.Now - lastProgressAt >= 10 || realtime.Count >= 128 && Logger.Diagnostics.Now - oldestQueuedAt >= 10) &&
                       (pumping || sending || realtime.Count > 0 || urgent.Count > 0 || activeBulk != null || bulkQueue.Count > 0);
        }
    }
    internal bool PreparationBacklogged
    {
        get { lock (sync) return realtime.Count >= 8 && !pumping; }
    }
    internal bool HasQueuedWork { get { lock (sync) return HasWorkLocked() || heldRealtime.Count > 0 || corked.Count > 0; } }

    /// <summary>Frame-end corking of realtime packets; only enable while the connection is Connected.</summary>
    public bool CorkEnabled
    {
        get { lock (sync) return corkEnabled; }
        set
        {
            bool schedule;
            lock (sync)
            {
                if (corkEnabled == value) return;
                corkEnabled = value;
                if (!value) ReleaseCorkedLocked();
                schedule = ArmWorkerLocked();
            }
            if (schedule) Schedule();
        }
    }

    public OrderedSendQueue(Func<byte[], byte[]> prepare, Action<byte[], Action<bool>> send,
        Action<Action> schedule = null, Action<Exception> onFailure = null)
        : this(
            prepareDeltaOnly: prepare,
            wrapSingle: (data, favorLatency, bypass) => PacketCompression.WrapForSend(data, favorLatency, bypassStreamDictionary: bypass),
            wrapBatch: (list, favorLatency) => PacketCompression.WrapBatch(list, favorLatency: favorLatency),
            send: (bytes, done) => send(bytes, ok => done(ok, 0)),
            schedule: schedule,
            onFailure: onFailure)
    {
        // Keep legacy constructor compatible for external callers/probes.
    }

    public OrderedSendQueue(
        Func<byte[], byte[]> prepareDeltaOnly,
        Func<byte[], bool, bool, byte[]> wrapSingle,
        Func<IReadOnlyList<byte[]>, bool, byte[]> wrapBatch,
        Action<byte[], Action<bool, double>> send,
        Action<Action> schedule = null,
        Action<Exception> onFailure = null)
    {
        this.prepareDeltaOnly = prepareDeltaOnly;
        this.wrapSingle = wrapSingle;
        this.wrapBatch = wrapBatch;
        this.send = send;
        this.schedule = schedule ?? (work => ThreadPool.QueueUserWorkItem(_ => work()));
        this.onFailure = onFailure;
    }

    public void Enqueue(byte[] packet)
    {
        if (packet == null) return;
        if (PacketCompression.ShouldFragment(packet))
        {
            EnqueueFragmented(packet);
            return;
        }
        EnqueueRealtime(new QueueItem { Bytes = packet, Groupable = true }, PacketCompression.IsBarrierExempt(packet));
    }

    public void Enqueue(Func<byte[]> factory, bool groupable = false)
    {
        if (factory == null) return;
        EnqueueRealtime(new QueueItem { Factory = factory, Groupable = groupable }, false);
    }

    public void EnqueueUrgent(byte[] packet)
    {
        if (packet == null) return;
        bool schedule;
        lock (sync)
        {
            if (stopped) return;
            TouchIdleClockLocked();
            urgent.Enqueue(packet);
            Monitor.PulseAll(sync);
            schedule = ArmWorkerLocked();
        }
        if (schedule) Schedule();
    }

    public void EnqueueBatch(byte[][] originals, Func<byte[][], IEnumerable<byte[]>> wrap)
    {
        bool schedule;
        lock (sync)
        {
            if (stopped) return;
            TouchIdleClockLocked();
            var job = new BulkJob { Sequence = ++bulkEnqueued, Factory = () => PrepareBatch(originals, wrap) };
            bulkQueue.Enqueue(job);
            Monitor.PulseAll(sync);
            schedule = ArmWorkerLocked();
        }
        if (schedule) Schedule();
    }

    /// <summary>
    /// Signals a causal barrier: realtime packets enqueued after this call are held until every
    /// bulk job enqueued so far has been fully sent. Urgent frames and the FragmentInfo progress
    /// hint are never held.
    /// </summary>
    public void EnqueueBulkBarrier()
    {
        bool schedule;
        lock (sync)
        {
            if (stopped) return;
            barrierBulkTarget = Math.Max(barrierBulkTarget, bulkEnqueued);
            ReleaseBarriersLocked();
            schedule = ArmWorkerLocked();
        }
        if (schedule) Schedule();
    }

    /// <summary>Opens an asynchronous causal hold (used while a large snapshot is compressed).</summary>
    public void BeginBulkBarrier()
    {
        bool schedule;
        lock (sync)
        {
            if (stopped) return;
            // Flush any realtime packets already corked before this snapshot barrier opens so
            // FlushFrame() does not trap pre-snapshot traffic behind the snapshot.
            ReleaseCorkedLocked();
            pendingBarriers++;
            schedule = ArmWorkerLocked();
        }
        if (schedule) Schedule();
    }

    /// <summary>Converts an asynchronous hold into "wait until all bulk jobs enqueued so far are sent".</summary>
    public void CommitBulkBarrier()
    {
        bool schedule;
        lock (sync)
        {
            if (pendingBarriers > 0) pendingBarriers--;
            // Always advance the target even while another barrier is still pending, so a later
            // CancelBulkBarrier() from a sibling snapshot cannot release held packets past this one.
            barrierBulkTarget = Math.Max(barrierBulkTarget, bulkEnqueued);
            ReleaseBarriersLocked();
            schedule = ArmWorkerLocked();
        }
        if (schedule) Schedule();
    }

    /// <summary>Cancels an asynchronous hold without waiting for any bulk job (compression failed).</summary>
    public void CancelBulkBarrier()
    {
        bool schedule;
        lock (sync)
        {
            if (pendingBarriers > 0) pendingBarriers--;
            ReleaseBarriersLocked();
            schedule = ArmWorkerLocked();
        }
        if (schedule) Schedule();
    }

    /// <summary>Frame-end: releases corked realtime packets and wakes the sender.</summary>
    public void FlushFrame()
    {
        bool schedule;
        lock (sync)
        {
            if (stopped) return;
            ReleaseBarriersLocked();
            ReleaseCorkedLocked();
            schedule = ArmWorkerLocked();
        }
        if (schedule) Schedule();
    }

    private void EnqueueFragmented(byte[] packet)
    {
        bool schedule;
        lock (sync)
        {
            if (stopped) return;
            TouchIdleClockLocked();
            var job = new BulkJob
            {
                Sequence = ++bulkEnqueued,
                Factory = () => FragmentJob(packet)
            };
            bulkQueue.Enqueue(job);
            // Release any pre-snapshot corked packets before raising the barrier so they stay ahead
            // of the fragmented snapshot instead of being trapped behind it at FlushFrame().
            ReleaseCorkedLocked();
            // The sliced message is one causal unit: no later realtime packet may overtake it.
            barrierBulkTarget = Math.Max(barrierBulkTarget, job.Sequence);
            ReleaseBarriersLocked();
            Monitor.PulseAll(sync);
            schedule = ArmWorkerLocked();
        }
        if (schedule) Schedule();
    }

    private IEnumerable<byte[]> FragmentJob(byte[] packet)
    {
        var delta = prepareDeltaOnly(packet);
        if (delta == null) yield break;
        // Bulk snapshots bypass the streaming dictionary so it is never polluted by large blobs.
        var framed = wrapSingle(delta, false, true);
        if (framed == null) yield break;
        foreach (var chunk in PacketCompression.FragmentFrame(framed)) yield return chunk;
    }

    private void EnqueueRealtime(QueueItem item, bool barrierExempt)
    {
        bool schedule;
        lock (sync)
        {
            if (stopped) return;
            TouchIdleClockLocked();
            if (barrierExempt)
            {
                // Small stateless progress hints (FragmentInfo) travel ahead of the snapshot.
                realtime.Enqueue(item);
            }
            else if (corkEnabled)
            {
                corked.Enqueue(item);
                return;
            }
            else if (IsBarrierHoldingLocked())
            {
                heldRealtime.Enqueue(item);
            }
            else
            {
                realtime.Enqueue(item);
            }
            Monitor.PulseAll(sync);
            schedule = ArmWorkerLocked();
        }
        if (schedule) Schedule();
    }

    private bool IsBarrierHoldingLocked() => pendingBarriers > 0 || bulkFinished < barrierBulkTarget;

    private void ReleaseBarriersLocked()
    {
        if (pendingBarriers > 0 || bulkFinished < barrierBulkTarget) return;
        if (barrierBulkTarget < bulkFinished) barrierBulkTarget = bulkFinished;
        if (heldRealtime.Count == 0) return;
        while (heldRealtime.Count > 0) realtime.Enqueue(heldRealtime.Dequeue());
        Monitor.PulseAll(sync);
    }

    private void ReleaseCorkedLocked()
    {
        if (corked.Count == 0) return;
        var holding = IsBarrierHoldingLocked();
        while (corked.Count > 0)
        {
            var item = corked.Dequeue();
            if (holding) heldRealtime.Enqueue(item);
            else realtime.Enqueue(item);
        }
    }

    private bool HasWorkLocked() =>
        urgent.Count > 0 || realtime.Count > 0 || preparedCarry != null || activeBulk != null || bulkQueue.Count > 0;

    private bool ArmWorkerLocked()
    {
        if (stopped || pumping || !HasWorkLocked()) return false;
        pumping = true;
        return true;
    }

    private void TouchIdleClockLocked()
    {
        if (!pumping && !sending && realtime.Count == 0 && heldRealtime.Count == 0 && corked.Count == 0 &&
            urgent.Count == 0 && activeBulk == null && bulkQueue.Count == 0 && preparedCarry == null)
            oldestQueuedAt = lastProgressAt = Logger.Diagnostics.Now;
    }

    private IEnumerable<byte[]> PrepareBatch(byte[][] originals, Func<byte[][], IEnumerable<byte[]>> wrap)
    {
        var prepared = new byte[originals.Length][];
        for (var i = 0; i < originals.Length; i++)
        {
            var delta = prepareDeltaOnly(originals[i]) ?? throw new InvalidOperationException("Snapshot message was dropped during preparation.");
            // Join inner messages stay unframed: JoinDataTransfer slices them and frames every
            // chunk exactly once, so no bytes are double framed or double counted.
            prepared[i] = delta;
            originals[i] = null;
        }
        foreach (var framed in wrap(prepared)) yield return framed;
    }

    private void Schedule()
    {
        try { schedule(Pump); }
        catch (Exception error)
        {
            lock (sync) pumping = false;
            Fail(error);
        }
    }

    private void Pump()
    {
        try
        {
            RunPump();
        }
        catch (Exception error)
        {
            lock (sync)
            {
                pumping = false;
                Monitor.PulseAll(sync);
            }
            Fail(error);
        }
    }

    private void RunPump()
    {
        while (true)
        {
            Work work = null;
            lock (sync)
            {
                if (stopped) { ExitPumpLocked(); return; }
                if (sending) { ExitPumpLocked(); return; }
                ReleaseBarriersLocked();

                var hasBulkWork = activeBulk != null || bulkQueue.Count > 0;
                if (lastWorkBulk && bulkRoundRemaining <= 0 && hasBulkWork && urgent.Count == 0 &&
                    preparedCarry == null && realtime.Count == 0)
                {
                    // Breather between bulk quota rounds: releases the lock so realtime/urgent
                    // producers can enter, and sleeps briefly only under measured socket pressure.
                    Monitor.Wait(sync, lastSendMs > BackpressureThresholdMs ? 1 : 0);
                    if (stopped) { ExitPumpLocked(); return; }
                    ReleaseBarriersLocked();
                }

                if (!SelectNextLocked(out work)) { ExitPumpLocked(); return; }
                if (work.Kind == 2)
                {
                    lastWorkBulk = true;
                    realtimeBurst = 0;
                    if (bulkRoundRemaining <= 0)
                        bulkRoundRemaining = lastSendMs > BackpressureThresholdMs ? BulkQuotaThrottled : BulkQuotaNormal;
                    bulkRoundRemaining--;
                }
                else
                {
                    lastWorkBulk = false;
                    bulkRoundRemaining = 0;
                    if (work.Kind == 0) realtimeBurst = 0;
                    else realtimeBurst++;
                }
            }

            var stage = work.Kind == 0 ? "urgent-encode" : work.Kind == 1 ? "realtime-encode" : "bulk-chunk";
            byte[] framed = null;
            try
            {
                if (work.Kind == 0)
                {
                    var delta = prepareDeltaOnly(work.Urgent);
                    // Urgent frames bypass the stream dictionary so their ordering never desyncs it.
                    framed = delta == null ? null : wrapSingle(delta, true, true);
                }
                else if (work.Kind == 1)
                {
                    framed = BuildRealtimeFrame(work.FavorLatency);
                }
                else
                {
                    if (!AdvanceBulk(out framed)) continue;
                }
            }
            catch (Exception error)
            {
                if (error.Data["Nebulae.SendStage"] == null) error.Data["Nebulae.SendStage"] = stage;
                throw;
            }
            if (framed == null) continue;

            lock (sync)
            {
                if (stopped) { ExitPumpLocked(); return; }
                sending = true;
            }
            try
            {
                send(framed, OnSent);
            }
            catch (Exception error)
            {
                lock (sync) sending = false;
                if (error.Data["Nebulae.SendStage"] == null) error.Data["Nebulae.SendStage"] = "socket-send";
                throw;
            }

            lock (sync)
            {
                if (stopped) { ExitPumpLocked(); return; }
                if (sending)
                {
                    // The send completed asynchronously; OnSent resumes the pump.
                    ExitPumpLocked();
                    return;
                }
            }
        }
    }

    private void ExitPumpLocked()
    {
        pumping = false;
        Monitor.PulseAll(sync);
    }

    private bool SelectNextLocked(out Work work)
    {
        work = null;
        if (stopped) return false;
        if (urgent.Count > 0)
        {
            work = new Work { Kind = 0, Urgent = urgent.Dequeue() };
            return true;
        }
        var hasRt = preparedCarry != null || realtime.Count > 0;
        var hasBulk = activeBulk != null || bulkQueue.Count > 0;
        if (hasRt && !(hasBulk && realtimeBurst >= RealtimeBurstLimit))
        {
            work = new Work { Kind = 1, FavorLatency = realtime.Count >= 8 || heldRealtime.Count >= 8 };
            return true;
        }
        if (hasBulk)
        {
            work = new Work { Kind = 2 };
            return true;
        }
        if (hasRt)
        {
            work = new Work { Kind = 1, FavorLatency = realtime.Count >= 8 };
            return true;
        }
        return false;
    }

    private bool AdvanceBulk(out byte[] framed)
    {
        framed = null;
        BulkJob job;
        lock (sync)
        {
            if (stopped) return false;
            job = activeBulk;
            if (job == null)
            {
                if (bulkQueue.Count == 0) return false;
                job = bulkQueue.Dequeue();
                activeBulk = job;
            }
        }
        if (job.Enumerator == null)
        {
            var enumerable = job.Factory();
            job.Enumerator = enumerable?.GetEnumerator();
            if (job.Enumerator == null) { FinishBulk(job); return false; }
        }
        bool moved;
        try
        {
            moved = job.Enumerator.MoveNext();
        }
        catch
        {
            job.Enumerator.Dispose();
            throw;
        }
        if (!moved)
        {
            FinishBulk(job);
            return false;
        }
        framed = job.Enumerator.Current;
        return true;
    }

    private void FinishBulk(BulkJob job)
    {
        try { job.Enumerator?.Dispose(); }
        catch { /* iterator cleanup must not break completion accounting */ }
        job.Enumerator = null;
        lock (sync)
        {
            if (ReferenceEquals(activeBulk, job)) activeBulk = null;
            bulkFinished++;
            ReleaseBarriersLocked();
            Monitor.PulseAll(sync);
        }
    }

    private byte[] BuildRealtimeFrame(bool favorLatency)
    {
        PreparedItem first;
        lock (sync)
        {
            first = preparedCarry;
            preparedCarry = null;
        }
        if (first == null)
        {
            QueueItem item;
            lock (sync)
            {
                if (stopped || realtime.Count == 0) return null;
                item = realtime.Dequeue();
            }
            var raw = item.Bytes ?? item.Factory?.Invoke();
            if (raw == null) return null;
            var delta = prepareDeltaOnly(raw);
            if (delta == null) return null;
            first = new PreparedItem { Delta = delta, Groupable = item.Groupable };
        }

        if (!CanBatch(first.Delta) || !first.Groupable)
            return wrapSingle(first.Delta, favorLatency, false);

        batchScratch.Clear();
        batchScratch.Add(first.Delta);
        var totalBytes = first.Delta.Length;

        try
        {
            while (batchScratch.Count < PacketCompression.MaxBatchPackets && totalBytes < MaxBatchBytes)
            {
                QueueItem next;
                lock (sync)
                {
                    if (stopped || urgent.Count > 0 || realtime.Count == 0) break;
                    var peek = realtime.Peek();
                    if (!peek.Groupable) break;
                    // Leave packets we already know cannot join a batch at the head of the queue.
                    if (peek.Bytes != null && (peek.Bytes.Length > MaxBatchBytes || !CanBatch(peek.Bytes))) break;
                    next = realtime.Dequeue();
                }
                var nextRaw = next.Bytes ?? next.Factory?.Invoke();
                if (nextRaw == null) continue;
                var nextDelta = prepareDeltaOnly(nextRaw);
                if (nextDelta == null) continue;
                if (!CanBatch(nextDelta) || totalBytes + nextDelta.Length > MaxBatchBytes)
                {
                    // Prepared out of order relative to the frame it would have joined: keep it as
                    // the next realtime frame (it was already dequeued and its state advanced).
                    lock (sync) preparedCarry = new PreparedItem { Delta = nextDelta, Groupable = next.Groupable };
                    break;
                }
                batchScratch.Add(nextDelta);
                totalBytes += nextDelta.Length;
            }
            return batchScratch.Count > 1
                ? wrapBatch(batchScratch, favorLatency)
                : wrapSingle(batchScratch[0], favorLatency, false);
        }
        finally
        {
            batchScratch.Clear();
        }
    }

    private static bool CanBatch(byte[] packet)
    {
        if (packet == null || packet.Length > MaxBatchBytes || packet.Length < sizeof(ushort)) return false;
        if (PacketCompression.IsPrecompressed(packet) || PacketCompression.ShouldFragment(packet)) return false;
        return true;
    }

    private void OnSent(bool success, double elapsedMs)
    {
        if (!success)
        {
            lock (sync) sending = false;
            var error = new System.IO.IOException("Websocket send failed");
            error.Data["Nebulae.SendStage"] = "socket-send";
            Fail(error);
            return;
        }
        bool schedule = false;
        lock (sync)
        {
            sending = false;
            if (stopped) return;
            lastSendMs = elapsedMs;
            lastProgressAt = Logger.Diagnostics.Now;
            if (!pumping && HasWorkLocked())
            {
                pumping = true;
                schedule = true;
            }
            if (!pumping && !sending && !HasWorkLocked() && heldRealtime.Count == 0 && corked.Count == 0)
                oldestQueuedAt = 0;
            Monitor.PulseAll(sync);
        }
        if (schedule) Schedule();
    }

    public void Stop(bool failure = false)
    {
        lock (sync)
        {
            stopped = true; failed |= failure;
            realtime.Clear(); urgent.Clear(); bulkQueue.Clear(); heldRealtime.Clear(); corked.Clear();
            preparedCarry = null;
            if (activeBulk != null)
            {
                if (!pumping)
                {
                    try { activeBulk.Enumerator?.Dispose(); } catch { }
                }
                activeBulk = null;
            }
            Monitor.PulseAll(sync);
        }
    }

    private void Fail(Exception error)
    {
        lock (sync) { if (stopped) return; FailureDiagnostics = DiagnosticState; Stop(true); }
        onFailure?.Invoke(error);
    }

    public bool Flush(int timeoutMilliseconds)
    {
        var start = Stopwatch.GetTimestamp();
        while (true)
        {
            FlushFrame();
            lock (sync)
            {
                while (pumping || sending || realtime.Count > 0 || heldRealtime.Count > 0 || urgent.Count > 0 ||
                       activeBulk != null || bulkQueue.Count > 0 || preparedCarry != null)
                {
                    var remaining = timeoutMilliseconds - (int)((Stopwatch.GetTimestamp() - start) * 1000 / Stopwatch.Frequency);
                    if (remaining <= 0 || !Monitor.Wait(sync, remaining)) return false;
                }
                // A frame-end flush may itself have parked packets again; loop to release them.
                if (corked.Count == 0) return !failed && !stopped;
            }
        }
    }
}
