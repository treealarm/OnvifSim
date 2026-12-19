using System.Runtime.CompilerServices;
using System.Threading.Channels;
using OnvifSim.GroundTruth;
using OnvifSim.Onvif;

namespace OnvifSim.Analytics;

// The pending frames of one radar subscriber. A video frame is complete on its own, so a newer frame
// replaces an unread one. A metadata document carries one-shot ObjectTree/Delete entries, so an
// unread document replaced by a newer one passes its deletions on to the newer document instead of
// losing them: the client can never keep an object that has already left. Deletions travel with the
// frame they were folded into and are cleared only when that frame is read.
public sealed class RadarFrameQueue
{
    private readonly Lock _gate = new();
    private RadarFrame? _pending;
    private List<GroundTruthDeletion>? _pendingDeletions;
    private TaskCompletionSource _signal = NewSignal();
    private bool _completed;

    public async ValueTask<RadarFrame> ReadAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task wait;
            lock (_gate)
            {
                if (TakePendingLocked() is { } frame) return frame;
                if (_completed) throw new ChannelClosedException();
                wait = _signal.Task;
            }
            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async IAsyncEnumerable<RadarFrame> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task? wait = null;
            RadarFrame? frame;
            bool completed;
            lock (_gate)
            {
                frame = TakePendingLocked();
                completed = _completed;
                if (frame == null && !completed) wait = _signal.Task;
            }
            if (frame != null)
            {
                yield return frame;
                continue;
            }
            if (completed) yield break;
            await wait!.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal void Publish(RadarFrame frame)
    {
        lock (_gate)
        {
            if (_completed) return;
            _pending = frame;
            SignalLocked();
        }
    }

    internal void PublishMetadata(
        RadarFrame frame, IReadOnlyList<RadarDocumentObject> objects, IReadOnlyList<GroundTruthDeletion> deleted)
    {
        lock (_gate)
        {
            if (_completed) return;
            var carried = _pendingDeletions;
            List<GroundTruthDeletion>? merged = null;
            if (carried is { Count: > 0 })
            {
                merged = new List<GroundTruthDeletion>(carried.Count + deleted.Count);
                merged.AddRange(carried);
                merged.AddRange(deleted);
                var document = MetadataDocument.WriteRadar(frame.UtcTime, objects, merged);
                frame = frame with
                {
                    Metadata = document,
                    DeleteCount = merged.Count,
                    SynchronizationPoint = frame.SynchronizationPoint || _pending?.SynchronizationPoint == true,
                };
            }
            else
            {
                if (deleted.Count > 0) merged = [.. deleted];
                if (_pending is { SynchronizationPoint: true } && !frame.SynchronizationPoint)
                    frame = frame with { SynchronizationPoint = true };
            }
            _pending = frame;
            _pendingDeletions = merged;
            SignalLocked();
        }
    }

    internal void Complete()
    {
        lock (_gate)
        {
            if (_completed) return;
            _completed = true;
            SignalLocked();
        }
    }

    private RadarFrame? TakePendingLocked()
    {
        if (_pending is not { } frame) return null;
        _pending = null;
        _pendingDeletions = null;
        return frame;
    }

    private void SignalLocked()
    {
        var signal = _signal;
        _signal = NewSignal();
        signal.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
