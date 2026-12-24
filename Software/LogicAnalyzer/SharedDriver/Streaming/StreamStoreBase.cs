using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace SharedDriver
{
    /// <summary>Visits one run of identical samples: value (bit k = channel FirstChannel+k), first sample index, length.</summary>
    public delegate void StreamRunVisitor(uint value, long start, long length);

    /// <summary>
    /// Disk-backed storage of a streamed capture, independent of the wire mode. Raw streams are stored as packed words
    /// (<see cref="StreamCaptureStore"/>), RLE streams as runs (<see cref="RleCaptureStore"/>); the viewer, live view,
    /// result dialog, CLI and exporters only use this interface.
    /// Thread-safe: one writer (the driver's reader thread, through IStreamSink) and any number of readers.
    /// </summary>
    public interface IStreamCaptureStore : IStreamSink, IDisposable
    {
        StreamMode Mode { get; }
        int FirstChannel { get; }
        int ChannelCount { get; }
        /// <summary>Requested sample rate.</summary>
        int Frequency { get; }
        StreamSource Source { get; }
        bool TestPattern { get; }
        /// <summary>Exact rate reported by the device (RATE packet), null before it arrives.</summary>
        StreamRate? Rate { get; }
        /// <summary>Actual samples per second: the exact device rate if known, otherwise the requested frequency.</summary>
        double SampleRate { get; }
        DateTime StartTime { get; }
        string FilePath { get; }

        /// <summary>Number of valid samples stored so far.</summary>
        long SampleCount { get; }
        /// <summary>Bytes of storage used (temp file + pending data).</summary>
        long ByteCount { get; }
        /// <summary>Records stored (raw: 32-bit words; RLE: 32-bit run records).</summary>
        long RecordCount { get; }
        /// <summary>Duration of the stored signal in seconds (exact rate).</summary>
        double Duration { get; }

        bool IsCompleted { get; }
        StreamEndReason EndReason { get; }
        string? EndError { get; }
        DateTime? EndTime { get; }
        /// <summary>Raised (on the driver thread) after OnCompleted has been processed.</summary>
        event EventHandler? Completed;

        /// <summary>
        /// Estimated number of samples taken by the device so far. Raw: SampleCount. RLE: the device only sends a record
        /// when the signal changes, so while the stream runs this extrapolates from the elapsed time (the samples beyond
        /// SampleCount have the value of the last stored sample).
        /// </summary>
        long GetLiveSampleCount();

        /// <summary>Returns one sample (all channels, bit k = channel FirstChannel+k).</summary>
        int GetSample(long index);
        /// <summary>Raw sample values for a range, clamped to the stored samples.</summary>
        ushort[] GetSampleValues(long firstSample, int count);
        /// <summary>Per-channel 0/1 byte arrays for a range (result[k] = channel FirstChannel+k), clamped.</summary>
        byte[][] GetSamples(long firstSample, int count);
        /// <summary>The samples of one channel (0..ChannelCount-1) for a range, clamped.</summary>
        byte[] GetChannelSamples(int channelIndex, long firstSample, int count);
        /// <summary>
        /// Decimated view for drawing: splits [startSample, endSample) into `columns` buckets and reports per channel and
        /// bucket whether the channel was low (bit 0) and/or high (bit 1). 0 = no data. dest[channel * columns + column].
        /// </summary>
        void GetActivity(long startSample, long endSample, int columns, byte[] dest);
        /// <summary>
        /// Visits the runs (maximal, adjacent runs have different values) covering [firstSample, firstSample+count),
        /// clipped to the range. Cost: proportional to the runs for RLE, to the samples for raw.
        /// </summary>
        void ForEachRun(long firstSample, long count, StreamRunVisitor visitor);
        /// <summary>
        /// Smallest sample index s &gt; from where one of the channels in channelMask (bit k = channel FirstChannel+k)
        /// changes, i.e. sample[s] differs from sample[s-1] on those bits. -1 if there is none. Uses the block index to skip
        /// stretches where those channels are constant (cheap on long idle streams).
        /// </summary>
        long FindNextEdge(long from, uint channelMask);
        /// <summary>Largest sample index s &lt; from (s &gt;= 1) where one of the channels in channelMask changes, -1 if none.</summary>
        long FindPreviousEdge(long from, uint channelMask);
        /// <summary>Converts a window into the app's regular capture representation (frequency = rounded exact rate).</summary>
        CaptureSession ToCaptureSession(long firstSample, int count, string[]? channelNames = null);
        /// <summary>Writes the stream in its native format to `path` plus a JSON description (`path` + ".json").</summary>
        void SaveRaw(string path);
    }

    public static class StreamStoreFactory
    {
        /// <summary>Creates the store matching the session's mode.</summary>
        public static IStreamCaptureStore Create(StreamSession session, string? tempDirectory = null)
        {
            return session.Mode == StreamMode.Rle
                ? new RleCaptureStore(session, tempDirectory)
                : new StreamCaptureStore(session, tempDirectory);
        }
    }

    /// <summary>Common state of the stream stores: session parameters, exact rate, completion.</summary>
    public abstract class StreamStoreBase : IStreamCaptureStore
    {
        protected readonly object sync = new object();
        protected readonly FileStream file;
        protected readonly string filePath;
        protected bool disposed;
        protected long sampleCount;
        readonly Stopwatch liveClock = new Stopwatch();
        StreamRate? rate;

        public abstract StreamMode Mode { get; }
        public int FirstChannel { get; }
        public int ChannelCount { get; }
        public int Frequency { get; }
        public StreamSource Source { get; }
        public bool TestPattern => Source == StreamSource.Counter;
        public StreamRate? Rate => rate;
        public double SampleRate => rate?.Hz ?? Frequency;
        public DateTime StartTime { get; } = DateTime.Now;
        public string FilePath => filePath;

        public long SampleCount => Interlocked.Read(ref sampleCount);
        public abstract long ByteCount { get; }
        public abstract long RecordCount { get; }
        public double Duration => SampleCount / SampleRate;

        public bool IsCompleted { get; private set; }
        public StreamEndReason EndReason { get; private set; }
        public string? EndError { get; private set; }
        public DateTime? EndTime { get; private set; }

        public event EventHandler? Completed;

        protected uint SampleMask => (1u << ChannelCount) - 1;

        protected StreamStoreBase(StreamSession Session, string? TempDirectory, string extension)
        {
            if (!StreamSession.IsValidChannelCount(Session.ChannelCount))
                throw new ArgumentOutOfRangeException(nameof(Session));

            FirstChannel = Session.FirstChannel;
            ChannelCount = Session.ChannelCount;
            Frequency = Session.Frequency;
            Source = Session.Source;

            string dir = TempDirectory ?? Path.GetTempPath();
            Directory.CreateDirectory(dir);
            filePath = Path.Combine(dir, $"la_stream_{Environment.ProcessId}_{Guid.NewGuid():N}.{extension}");
            file = new FileStream(filePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 1 << 20, FileOptions.DeleteOnClose);
            liveClock.Start();
        }

        #region IStreamSink

        public virtual void OnRate(StreamRate rate)
        {
            this.rate = rate;
            liveClock.Restart();
        }

        public abstract void OnSamples(ReadOnlySpan<byte> packedWords, long firstSampleIndex, int sampleCount);

        public void OnCompleted(StreamEndReason reason, long totalSamples, string? error)
        {
            lock (sync)
            {
                if (disposed)
                    return;

                if (totalSamples < sampleCount)
                    Truncate(Math.Max(0, totalSamples));

                FinishWriting();

                EndReason = reason;
                EndError = error;
                EndTime = DateTime.Now;
                IsCompleted = true;
                liveClock.Stop();
            }

            Completed?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Called under lock when the device reports fewer valid samples than stored.</summary>
        protected abstract void Truncate(long totalSamples);
        /// <summary>Called under lock at completion: flush pending data.</summary>
        protected abstract void FinishWriting();

        #endregion

        public virtual long GetLiveSampleCount()
        {
            return SampleCount;
        }

        /// <summary>Samples the device has taken by now according to the host clock, minus a latency margin.</summary>
        protected long EstimateDeviceSamples(double latencySeconds)
        {
            if (IsCompleted || rate == null)
                return SampleCount;
            double t = liveClock.Elapsed.TotalSeconds - latencySeconds;
            return t <= 0 ? 0 : (long)(t * rate.Value.Hz);
        }

        protected long ClampCount(long firstSample, long count)
        {
            long total = SampleCount;
            if (firstSample < 0 || firstSample >= total || count <= 0)
                return 0;
            return Math.Min(count, total - firstSample);
        }

        public abstract int GetSample(long index);
        public abstract ushort[] GetSampleValues(long firstSample, int count);
        public abstract byte[][] GetSamples(long firstSample, int count);
        public abstract byte[] GetChannelSamples(int channelIndex, long firstSample, int count);
        public abstract void GetActivity(long startSample, long endSample, int columns, byte[] dest);
        public abstract void ForEachRun(long firstSample, long count, StreamRunVisitor visitor);
        public abstract long FindNextEdge(long from, uint channelMask);
        public abstract long FindPreviousEdge(long from, uint channelMask);
        public abstract void SaveRaw(string path);

        /// <summary>Default maximum number of samples converted into a CaptureSession.</summary>
        public const int DefaultMaxConvertSamples = 10_000_000;

        public CaptureSession ToCaptureSession(long firstSample, int count, string[]? channelNames = null)
        {
            var samples = GetSamples(firstSample, count);
            int n = samples.Length > 0 ? samples[0].Length : 0;

            var channels = new AnalyzerChannel[ChannelCount];
            for (int k = 0; k < ChannelCount; k++)
            {
                channels[k] = new AnalyzerChannel
                {
                    ChannelNumber = FirstChannel + k,
                    ChannelName = channelNames != null && k < channelNames.Length && !string.IsNullOrWhiteSpace(channelNames[k]) ? channelNames[k] : "",
                    Samples = samples[k]
                };
            }

            return new CaptureSession
            {
                Frequency = (int)Math.Round(SampleRate),
                PreTriggerSamples = 0,
                PostTriggerSamples = n,
                LoopCount = 0,
                MeasureBursts = false,
                TriggerType = TriggerType.Edge,
                TriggerChannel = FirstChannel,
                CaptureChannels = channels
            };
        }

        /// <summary>Fills the JSON description shared by both formats.</summary>
        protected StreamRawFileInfo BuildFileInfo(long total, string format)
        {
            return new StreamRawFileInfo
            {
                Mode = Mode.ToString(),
                FirstChannel = FirstChannel,
                ChannelCount = ChannelCount,
                Frequency = Frequency,
                SysClockHz = rate?.SysClockHz,
                CyclesPerSample = rate?.CyclesPerSample,
                SampleRate = SampleRate,
                TotalSamples = total,
                Source = Source.ToString(),
                TestPattern = TestPattern,
                StartTime = StartTime,
                EndReason = IsCompleted ? EndReason.ToString() : null,
                Format = format
            };
        }

        protected static void WriteFileInfo(string path, StreamRawFileInfo info)
        {
            File.WriteAllText(path + ".json", JsonSerializer.Serialize(info, new JsonSerializerOptions { WriteIndented = true }));
        }

        protected virtual void DisposeCore() { }

        public void Dispose()
        {
            lock (sync)
            {
                if (disposed)
                    return;
                disposed = true;
                try { file.Dispose(); } catch { }
                DisposeCore();
            }
        }
    }

    /// <summary>JSON description written next to a saved raw stream.</summary>
    public class StreamRawFileInfo
    {
        /// <summary>"Raw" (packed samples) or "Rle" (run records).</summary>
        public string Mode { get; set; } = "Raw";
        public int FirstChannel { get; set; }
        public int ChannelCount { get; set; }
        /// <summary>Requested frequency.</summary>
        public int Frequency { get; set; }
        /// <summary>Exact rate = SysClockHz / CyclesPerSample (null if unknown).</summary>
        public uint? SysClockHz { get; set; }
        public uint? CyclesPerSample { get; set; }
        /// <summary>Actual samples per second.</summary>
        public double SampleRate { get; set; }
        public long TotalSamples { get; set; }
        /// <summary>RLE: number of 32-bit records in the file.</summary>
        public long? RecordCount { get; set; }
        public string? Source { get; set; }
        public bool TestPattern { get; set; }
        public DateTime StartTime { get; set; }
        public string? EndReason { get; set; }
        public string? Format { get; set; }
    }
}
