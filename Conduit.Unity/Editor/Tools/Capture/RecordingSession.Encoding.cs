#nullable enable

using System;
using System.Globalization;
using System.Threading;
using Unity.Collections;
using UnityEditor;
using UnityEngine;

namespace Conduit
{
    sealed partial class RecordingSession
    {
        void WriteFrames()
        {
            CaptureSlot? retained = null;
            long expectedSequence = 0;
            long writtenFrameCount = 0;
            void Write(CaptureSlot slot)
            {
                var samples = slot.SampleCount > 0
                    ? slot.Samples.AsReadOnlySpan()[..slot.SampleCount]
                    : audio.RealtimeFrame(writtenFrameCount);
                encoder.WriteFrame(slot.Buffer, samples);
                audio.FramesWritten(++writtenFrameCount);
            }

            try
            {
                while (true)
                {
                    CaptureSlot? current = null;
                    lock (gate)
                    {
                        while (current == null)
                        {
                            if (abortRequested)
                                throw new InvalidOperationException(
                                    abortDiagnostic ?? "Recording was aborted."
                                );

                            foreach (var slot in slots)
                                if (slot.State == SlotState.Ready
                                    && slot.Sequence == expectedSequence)
                                {
                                    current = slot;
                                    current.State = SlotState.Writing;
                                    break;
                                }

                            if (current != null)
                                break;

                            if (captureEnded && expectedSequence >= issuedSequenceCount)
                                break;

                            Monitor.Wait(gate);
                        }
                    }

                    if (current == null)
                        break;

                    if (current.Error != null)
                        throw new InvalidOperationException(current.Error);

                    var repeatedFrame = retained ?? current;
                    for (var repeat = 0; repeat < current.RepeatPrevious; repeat++)
                        Write(repeatedFrame);

                    Write(current);

                    lock (gate)
                    {
                        if (retained != null)
                            retained.State = SlotState.Free;

                        // retain one image so missed real-time deadlines can be filled without copying pixels
                        current.State = SlotState.Retained;
                        retained = current;
                        expectedSequence++;
                        Monitor.PulseAll(gate);
                    }
                }

                if (retained == null)
                {
                    if (scheduledFrameCount > 0)
                        throw new InvalidOperationException(lastCaptureDiagnostic ?? "No video frame was captured.");

                    // an open-ended recording can be stopped before the first accepted frame
                    encoder.Abort();
                    writerCompletion.TrySetResult(true);
                    return;
                }

                for (var repeat = 0; repeat < trailingRepeatCount; repeat++)
                    Write(retained);

                if (writtenFrameCount != scheduledFrameCount)
                    throw new InvalidOperationException(
                        $"Video frame accounting failed: wrote {writtenFrameCount} of {scheduledFrameCount} frames."
                    );

                encoder.Finish(finalSamples);
                writerCompletion.TrySetResult(true);
            }
            catch (Exception exception)
            {
                exception = encoder.FindCause(exception);
                encoder.Abort();
                writerCompletion.TrySetException(exception);
            }
            finally
            {
                lock (gate)
                {
                    if (retained != null)
                        retained.State = SlotState.Free;

                    Monitor.PulseAll(gate);
                }
            }
        }

        void CompleteOnMainThread()
        {
            if (completing)
                return;

            completing = true;
            Unsubscribe();
            var exception = writerCompletion.Task.Exception?.GetBaseException();
            if (exception != null && !abortRequested)
                Abort(exception.Message); // completes any GPU requests the failed writer left behind

            writerThread.Join();
            var result = Snapshot();
            result.State = exception != null || captureFailure != null ? RecordingState.Failed : RecordingState.Completed;
            if (exception != null || scheduledFrameCount == 0)
                result.Path = null;
            result.PartialPath = encoder.HasPartialOutput ? outputPath.RelativePartialPath : null;
            result.Reason = abortDiagnostic ?? captureFailure ??
                (scheduledFrameCount == 0 ? "No frames were accepted; no file was created." : endReason);

            Dispose();
            onCompleted(result);
            completion.TrySetResult(result);
        }

        void OnBeforeAssemblyReload() => FinishBeforeTeardown("Unity reloaded scripts.");

        void OnEditorQuitting() => FinishBeforeTeardown("The Editor is quitting.");

        void FinishBeforeTeardown(string reason)
        {
            Stop(reason);
            // the writer no longer needs Editor updates after Stop drains outstanding readbacks
            if (!writerThread.Join(TimeSpan.FromSeconds(10)))
                Abort("FFmpeg did not finish before Unity teardown.");

            CompleteOnMainThread();
        }

        void RestoreCaptureDeltaTime()
        {
            if (!ownsCaptureDeltaTime)
                return;

            Time.captureDeltaTime = previousCaptureDeltaTime;
            ownsCaptureDeltaTime = false;
        }

        void Unsubscribe()
        {
            EditorApplication.pauseStateChanged -= OnPauseStateChanged;
            EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
            EditorApplication.quitting -= OnEditorQuitting;
            AssemblyReloadEvents.beforeAssemblyReload -= OnBeforeAssemblyReload;
        }

        static void ValidateAdjustedTime(RecordSettings settings)
        {
            if (!settings.AdjustDeltaTime)
                return;

            if (!EditorApplication.isPlaying)
                throw new ToolInputException(
                    "Fixed-step capture needs Play Mode. Omit `adjustDeltaTime` or pass `false` to record in Edit Mode."
                );

            if (Math.Abs(Time.captureDeltaTime) > float.Epsilon)
                throw new ToolInputException(
                    $"`Time.captureDeltaTime` is already set to {Time.captureDeltaTime.ToString(CultureInfo.InvariantCulture)}, "
                    + "so something else is stepping time. Reset it to 0, or pass `adjustDeltaTime=false` to record in real time."
                );
        }

        static int ScaleEven(int value, float scale)
        {
            var scaled = Mathf.Max(2, Mathf.RoundToInt(value * scale));
            return scaled % 2 == 0 ? scaled : scaled - 1;
        }

        static CaptureSlot[] CreateSlots(int byteCount, int audioCapacity)
        {
            var slots = new CaptureSlot[SlotCount];
            try
            {
                for (var index = 0; index < slots.Length; index++)
                {
                    var slot = slots[index] = new(index, byteCount);
                    if (audioCapacity != 0)
                        slot.Samples = new(audioCapacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                }

                return slots;
            }
            catch
            {
                foreach (var slot in slots)
                    slot?.Dispose();

                throw;
            }
        }

    }
}
