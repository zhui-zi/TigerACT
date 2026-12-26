using System.Diagnostics;

namespace TigerACT.ActRuntime;

// One decoder and one render-thread reader. A leased pixel array is never a decode target.
internal sealed class OffscreenFrameStream
{
    private readonly object gate = new();
    private OffscreenFrameSnapshot latest;
    private byte[]? spare;
    private byte[]? reading;
    private string? pending;
    private bool screenshot;
    private long generation;
    private long revision;
    private long sequence;
    private long nextStart;
    private Task? worker;
    private volatile int targetFps = GameUiFusionSettings.DefaultTargetFps;

    internal int TargetFps
    {
        get => targetFps;
        set => targetFps = GameUiFusionSettings.NormalizeFps(value);
    }

    internal long Revision { get { lock (gate) return revision; } }
    internal int DelayMs => (int)Math.Ceiling(1000.0 * Math.Max(0, Volatile.Read(ref nextStart) -
        Stopwatch.GetTimestamp()) / Stopwatch.Frequency);

    internal Task Submit(string data, long? seedRevision = null)
    {
        lock (gate)
        {
            if (seedRevision != null && (revision != seedRevision || pending != null))
                return worker ?? Task.CompletedTask;
            pending = data;
            screenshot = seedRevision.HasValue;
            revision++;
            return worker ??= Task.Run(DrainAsync);
        }
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            int delay;
            lock (gate)
            {
                if (pending == null)
                {
                    worker = null;
                    return;
                }

                delay = DelayMs;
            }
            if (delay > 0)
            {
                await Task.Delay(delay).ConfigureAwait(false);
                continue;
            }
            DecodePending();
        }
    }

    private void DecodePending()
    {
        string data;
        bool still;
        long epoch;
        byte[]? buffer;
        lock (gate)
        {
            if (pending == null) return;
            data = pending;
            pending = null;
            still = screenshot;
            epoch = generation;
            buffer = spare;
            spare = null;
            // Keep a steady clock through late timer wakeups, but never build a backlog after idle.
            var now = Stopwatch.GetTimestamp();
            var interval = Stopwatch.Frequency / targetFps;
            Volatile.Write(ref nextStart, (now - nextStart >= interval ? now : nextStart) + interval);
        }

        try
        {
            var pixels = OffscreenFrameDecoder.DecodeFrame(data, !still, buffer, out var width, out var height);
            lock (gate)
            {
                if (epoch != generation || pixels.Length == 0) return;
                if (latest.Width == width && latest.Height == height && pixels.AsSpan().SequenceEqual(latest.RgbaPixels))
                {
                    spare = pixels;
                    return;
                }
                if (latest.RgbaPixels != reading) spare = latest.RgbaPixels;
                latest = new(pixels, width, height, ++sequence);
            }
        }
        catch (Exception)
        {
            // A malformed repaint must not prevent the next one from being decoded.
            lock (gate)
                if (epoch == generation) spare ??= buffer;
        }
    }

    internal FrameLease? Acquire(long previousFrame)
    {
        lock (gate)
        {
            if (latest.Width == 0 || latest.FrameId == previousFrame || reading != null) return null;
            reading = latest.RgbaPixels;
            return new FrameLease(this, latest);
        }
    }

    internal sealed class FrameLease(OffscreenFrameStream owner, OffscreenFrameSnapshot frame) : IDisposable
    {
        private OffscreenFrameStream? stream = owner;
        internal OffscreenFrameSnapshot Frame { get; } = frame;

        public void Dispose()
        {
            var source = Interlocked.Exchange(ref stream, null);
            if (source == null) return;
            lock (source.gate)
            {
                if (source.latest.Width != 0 && source.latest.RgbaPixels != source.reading)
                    source.spare ??= source.reading;
                source.reading = null;
            }
        }
    }

    internal bool TryCopy(out OffscreenFrameSnapshot frame)
    {
        lock (gate)
        {
            frame = latest;
            if (frame.Width == 0) return false;
            frame = frame with { RgbaPixels = frame.RgbaPixels.ToArray() };
            return true;
        }
    }

    internal void Reset()
    {
        lock (gate)
        {
            generation++;
            revision++;
            pending = null;
            latest = default;
            spare = null;
            Volatile.Write(ref nextStart, 0);
        }
    }
}
