using System;
using System.Buffers.Binary;

namespace SharedDriver
{
    /// <summary>
    /// Verifies a device test source sample by sample. Feed it either packed samples (raw mode) or decoded runs (RLE mode),
    /// in order, then call Finish() once at the end of the stream.
    /// </summary>
    public abstract class StreamPatternChecker
    {
        public long CheckedSamples { get; protected set; }
        public long ErrorCount { get; private set; }
        public long FirstErrorIndex { get; private set; } = -1;
        public string? FirstError { get; private set; }

        /// <summary>Checks a block of packed words (as delivered to IStreamSink.OnSamples).</summary>
        public abstract void Check(ReadOnlySpan<byte> packedWords, long firstSampleIndex, int sampleCount);

        /// <summary>Checks decoded runs (as delivered to IStreamRunSink.OnRuns).</summary>
        public abstract void CheckRuns(ReadOnlySpan<StreamRun> runs, long firstSampleIndex);

        /// <summary>End of stream: checks the final (possibly cut) run.</summary>
        public virtual void Finish() { }

        protected void Error(long index, string message)
        {
            ErrorCount++;
            if (FirstErrorIndex < 0)
            {
                FirstErrorIndex = index;
                FirstError = message;
            }
        }

        /// <summary>Checker for a session's source, null for input pins.</summary>
        public static StreamPatternChecker? Create(StreamSession session)
        {
            return session.Source switch
            {
                StreamSource.Counter => new CounterPatternChecker(session.ChannelCount),
                StreamSource.Sparse => new SparsePatternChecker(),
                StreamSource.Dense => new DensePatternChecker(),
                _ => null
            };
        }
    }

    /// <summary>
    /// Base for checkers that verify run lengths of a 1-bit signal (test sources 2 and 3). Packed samples are decoded into
    /// runs; runs split across calls are merged. Every completed run is passed to CheckRun with its index k (0 = first
    /// run of the stream), the final open run to CheckLastRun.
    /// </summary>
    public abstract class RunPatternChecker : StreamPatternChecker
    {
        bool open;
        uint openValue;
        long openLength;
        long openStart;
        long runIndex;

        /// <summary>Completed runs checked (including the ones used to lock).</summary>
        public long CheckedRuns => runIndex;

        protected abstract void CheckRun(long k, uint value, long length, long start);
        protected abstract void CheckLastRun(long k, uint value, long length, long start);

        void Add(uint value, long length, long start)
        {
            if (open && value == openValue)
            {
                openLength += length;
                return;
            }

            if (open)
            {
                CheckRun(runIndex, openValue, openLength, openStart);
                runIndex++;
            }

            open = true;
            openValue = value;
            openLength = length;
            openStart = start;
        }

        void Contiguity(long firstSampleIndex)
        {
            if (firstSampleIndex != CheckedSamples)
            {
                Error(firstSampleIndex, $"non contiguous block: expected index {CheckedSamples}, got {firstSampleIndex}");
                CheckedSamples = firstSampleIndex;
            }
        }

        public override void Check(ReadOnlySpan<byte> packedWords, long firstSampleIndex, int sampleCount)
        {
            //Sources 2/3 stream a single channel: 32 samples per word
            Contiguity(firstSampleIndex);
            long index = firstSampleIndex;
            int remaining = sampleCount;
            for (int w = 0; w * 4 < packedWords.Length && remaining > 0; w++)
            {
                uint word = BinaryPrimitives.ReadUInt32LittleEndian(packedWords.Slice(w * 4));
                int n = Math.Min(32, remaining);
                //Fast path for constant words
                if (n == 32 && (word == 0 || word == 0xFFFFFFFF))
                {
                    Add(word & 1, 32, index);
                    index += 32;
                    remaining -= 32;
                    continue;
                }
                for (int s = 0; s < n; s++)
                    Add((word >> s) & 1, 1, index + s);
                index += n;
                remaining -= n;
            }
            CheckedSamples = index;
        }

        public override void CheckRuns(ReadOnlySpan<StreamRun> runs, long firstSampleIndex)
        {
            Contiguity(firstSampleIndex);
            long index = firstSampleIndex;
            foreach (var run in runs)
            {
                Add(run.Value & 1, run.Length, index);
                index += run.Length;
            }
            CheckedSamples = index;
        }

        public override void Finish()
        {
            if (open)
            {
                CheckLastRun(runIndex, openValue, openLength, openStart);
                open = false;
            }
        }
    }

    /// <summary>
    /// Test source 2 (sparse): run k is (k mod 64)+1 samples long and the level alternates every run. The first run may be
    /// cut by the stream start, so the checker locks onto the phase with the second run and checks every following run
    /// exactly; the last run may be cut by the stop (only checked to be not longer than expected).
    /// </summary>
    public sealed class SparsePatternChecker : RunPatternChecker
    {
        public const int Period = 64;
        int phase = -1; //(k mod 64) of the run being expected next

        static long ExpectedLength(int phase) => phase + 1;

        protected override void CheckRun(long k, uint value, long length, long start)
        {
            if (k == 0)
                return; //possibly cut by the start

            if (phase < 0)
            {
                Lock(length, start);
                return;
            }

            long expected = ExpectedLength(phase);
            if (length != expected)
            {
                Error(start, $"run {k} at sample {start}: expected {expected} samples, got {length}");
                Lock(length, start);
                return;
            }
            phase = (phase + 1) % Period;
        }

        void Lock(long length, long start)
        {
            if (length >= 1 && length <= Period)
                phase = (int)(length % Period); //next run is one longer (wrapping 64 → 1)
            else
            {
                Error(start, $"run at sample {start} has {length} samples, longer than the pattern period {Period}");
                phase = -1;
            }
        }

        protected override void CheckLastRun(long k, uint value, long length, long start)
        {
            if (k == 0 || phase < 0)
                return;
            long expected = ExpectedLength(phase);
            if (length > expected)
                Error(start, $"last run {k} at sample {start}: expected at most {expected} samples, got {length}");
        }
    }

    /// <summary>Test source 3 (dense): the level toggles every sample, so every run is 1 sample long.</summary>
    public sealed class DensePatternChecker : RunPatternChecker
    {
        protected override void CheckRun(long k, uint value, long length, long start)
        {
            if (k == 0)
                return; //possibly cut by the start
            if (length != 1)
                Error(start, $"run {k} at sample {start}: expected 1 sample, got {length}");
        }

        protected override void CheckLastRun(long k, uint value, long length, long start)
        {
            if (k > 0 && length != 1)
                Error(start, $"last run {k} at sample {start}: expected 1 sample, got {length}");
        }
    }

    /// <summary>
    /// Sink wrapper that verifies the samples/runs with a checker and forwards everything to an inner sink.
    /// In RLE mode the inner sink must accept runs (IStreamRunSink).
    /// </summary>
    public sealed class StreamCheckingSink : IStreamRunSink
    {
        readonly IStreamSink inner;
        public StreamPatternChecker? Checker { get; }

        public StreamCheckingSink(IStreamSink Inner, StreamPatternChecker? Checker)
        {
            inner = Inner ?? throw new ArgumentNullException(nameof(Inner));
            this.Checker = Checker;
        }

        public void OnRate(StreamRate rate) => inner.OnRate(rate);

        public void OnSamples(ReadOnlySpan<byte> packedWords, long firstSampleIndex, int sampleCount)
        {
            Checker?.Check(packedWords, firstSampleIndex, sampleCount);
            inner.OnSamples(packedWords, firstSampleIndex, sampleCount);
        }

        public void OnRuns(ReadOnlySpan<StreamRun> runs, long firstSampleIndex)
        {
            Checker?.CheckRuns(runs, firstSampleIndex);
            if (inner is IStreamRunSink runSink)
                runSink.OnRuns(runs, firstSampleIndex);
            else
                throw new NotSupportedException("The inner sink does not accept RLE runs");
        }

        public void OnCompleted(StreamEndReason reason, long totalSamples, string? error)
        {
            Checker?.Finish();
            inner.OnCompleted(reason, totalSamples, error);
        }
    }
}
