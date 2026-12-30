using System.Collections.Concurrent;
using System.Text.Json;
using VoiceInput.Ipc;
using VoiceInput.Process;
using Xunit;

namespace VoiceInput.Tests;

public sealed class WorkerManagerRecoveryTests
{
    [Fact]
    public async Task OutboundQueueSaturation_DeliversPrioritizedCancelDropsStaleChunksAndAllowsNextTask()
    {
        using var logger = new AppLogger(LogLevel.Info);
        var config = new AppConfig();
        using var manager = new WorkerManager(config, logger, extraWorkerArgs: null, outboundQueueCapacity: 2);

        var firstWriteStarted = new ManualResetEventSlim(false);
        var releaseFirstWrite = new ManualResetEventSlim(false);
        var cancelWritten = new ManualResetEventSlim(false);
        var task2FinalWritten = new ManualResetEventSlim(false);
        var writtenFrames = new ConcurrentQueue<IpcFrame>();

        long gen = manager.AttachSyntheticWriterSession((frame, ct) =>
        {
            writtenFrames.Enqueue(frame);
            if (frame.Type == MsgType.AudioChunk && frame.TaskId == 1 && !firstWriteStarted.IsSet)
            {
                firstWriteStarted.Set();
                releaseFirstWrite.Wait(ct);
            }
            if (frame.Type == MsgType.Cancel && frame.TaskId == 1)
            {
                cancelWritten.Set();
            }
            if (frame.Type == MsgType.Final && frame.TaskId == 2)
            {
                task2FinalWritten.Set();
            }
        });

        byte[] chunk = new byte[64];
        uint task1 = manager.AllocateTaskId();
        Assert.Equal(1U, task1);

        // Chunk 1 is picked up by the writer loop and blocks inside WriteFrame.
        Assert.True(manager.TrySendAudioChunk(task1, chunk));
        Assert.True(firstWriteStarted.Wait(TimeSpan.FromSeconds(3)));

        // Fill the 2-slot bounded outbound channel completely.
        Assert.True(manager.TrySendAudioChunk(task1, chunk));
        Assert.True(manager.TrySendAudioChunk(task1, chunk));

        // 4th chunk overflows the bounded channel -> invalidates task 1 and queues prioritized CANCEL(1).
        Assert.False(manager.TrySendAudioChunk(task1, chunk));
        Assert.False(manager.TrySendFinal(task1));

        // Explicit TrySendCancel while channel is full must also succeed via the priority cancel queue.
        Assert.True(manager.TrySendCancel(task1));

        // Unblock writer -> prioritized CANCEL(1) must be written immediately and stale queued chunks dropped.
        releaseFirstWrite.Set();
        Assert.True(cancelWritten.Wait(TimeSpan.FromSeconds(3)));

        // Now start task 2 and verify it flows cleanly through the same session.
        var resultTcs = new TaskCompletionSource<WorkerResultEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.ResultReceived += ev =>
        {
            if (ev.TaskId == 2U)
            {
                resultTcs.TrySetResult(ev);
            }
        };

        uint task2 = manager.AllocateTaskId();
        Assert.Equal(2U, task2);
        Assert.True(manager.TrySendAudioChunk(task2, chunk));
        Assert.True(manager.TrySendFinal(task2));
        Assert.True(task2FinalWritten.Wait(TimeSpan.FromSeconds(3)));

        // Simulate worker delivering RESULT(2) (and verify stale RESULT(1) is discarded).
        byte[] result1Json = JsonSerializer.SerializeToUtf8Bytes(new ResultPayload { TextNormal = "stale", TextStripped = "stale" });
        byte[] result2Json = JsonSerializer.SerializeToUtf8Bytes(new ResultPayload { TextNormal = "recovered", TextStripped = "recovered" });
        manager.HandleInboundFrame(new IpcFrame(MsgType.Result, task1, result1Json), gen);
        manager.HandleInboundFrame(new IpcFrame(MsgType.Result, task2, result2Json), gen);

        WorkerResultEvent ev2 = await resultTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("recovered", ev2.Payload.TextNormal);

        IpcFrame[] sent = writtenFrames.ToArray();
        // Expect strictly: AudioChunk(1) [first], Cancel(1) [prioritized], AudioChunk(2), Final(2).
        // The 2 stale queued AudioChunk(1) frames must have been skipped!
        Assert.Equal(4, sent.Length);
        Assert.Equal((MsgType.AudioChunk, 1U), (sent[0].Type, sent[0].TaskId));
        Assert.Equal((MsgType.Cancel, 1U), (sent[1].Type, sent[1].TaskId));
        Assert.Equal((MsgType.AudioChunk, 2U), (sent[2].Type, sent[2].TaskId));
        Assert.Equal((MsgType.Final, 2U), (sent[3].Type, sent[3].TaskId));
    }

    [Fact]
    public async Task TaskScopedWorkerErrorBeforeFinal_InvalidatesTaskDropsQueuedChunksAndAllowsNextTask()
    {
        using var logger = new AppLogger(LogLevel.Info);
        var config = new AppConfig();
        using var manager = new WorkerManager(config, logger, extraWorkerArgs: null, outboundQueueCapacity: 4);

        var firstWriteStarted = new ManualResetEventSlim(false);
        var releaseFirstWrite = new ManualResetEventSlim(false);
        var task2FinalWritten = new ManualResetEventSlim(false);
        var writtenFrames = new ConcurrentQueue<IpcFrame>();

        long gen = manager.AttachSyntheticWriterSession((frame, ct) =>
        {
            writtenFrames.Enqueue(frame);
            if (frame.Type == MsgType.AudioChunk && frame.TaskId == 1 && !firstWriteStarted.IsSet)
            {
                firstWriteStarted.Set();
                releaseFirstWrite.Wait(ct);
            }
            if (frame.Type == MsgType.Final && frame.TaskId == 2)
            {
                task2FinalWritten.Set();
            }
        });

        uint? observedErrorTask = null;
        manager.ErrorReceived += (tid, _) => observedErrorTask = tid;

        byte[] chunk = new byte[64];
        uint task1 = manager.AllocateTaskId();
        Assert.True(manager.TrySendAudioChunk(task1, chunk));
        Assert.True(firstWriteStarted.Wait(TimeSpan.FromSeconds(3)));
        Assert.True(manager.TrySendAudioChunk(task1, chunk)); // Queued behind first write

        // Intermediate worker ERROR arrives for task 1 BEFORE FINAL/KeyUp.
        byte[] errJson = JsonSerializer.SerializeToUtf8Bytes(new ErrorPayload { Code = "INFERENCE_ERROR", Message = "failed" });
        manager.HandleInboundFrame(new IpcFrame(MsgType.Error, task1, errJson), gen);

        Assert.Equal(task1, observedErrorTask);
        // Subsequent audio/FINAL for task 1 must be rejected immediately.
        Assert.False(manager.TrySendAudioChunk(task1, chunk));
        Assert.False(manager.TrySendFinal(task1));

        releaseFirstWrite.Set();

        // Next dictation task 2 succeeds cleanly.
        var resultTcs = new TaskCompletionSource<WorkerResultEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.ResultReceived += ev => { if (ev.TaskId == 2U) resultTcs.TrySetResult(ev); };

        uint task2 = manager.AllocateTaskId();
        Assert.True(manager.TrySendAudioChunk(task2, chunk));
        Assert.True(manager.TrySendFinal(task2));
        Assert.True(task2FinalWritten.Wait(TimeSpan.FromSeconds(3)));

        byte[] result2Json = JsonSerializer.SerializeToUtf8Bytes(new ResultPayload { TextNormal = "ok", TextStripped = "ok" });
        manager.HandleInboundFrame(new IpcFrame(MsgType.Result, task2, result2Json), gen);

        WorkerResultEvent ev2 = await resultTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("ok", ev2.Payload.TextNormal);

        // Stale queued 2nd AudioChunk(1) was dropped instead of written after ERROR(1).
        IpcFrame[] sent = writtenFrames.ToArray();
        Assert.Equal(3, sent.Length);
        Assert.Equal((MsgType.AudioChunk, 1U), (sent[0].Type, sent[0].TaskId));
        Assert.Equal((MsgType.AudioChunk, 2U), (sent[1].Type, sent[1].TaskId));
        Assert.Equal((MsgType.Final, 2U), (sent[2].Type, sent[2].TaskId));
    }
}
