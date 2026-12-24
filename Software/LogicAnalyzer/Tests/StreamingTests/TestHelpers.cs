using System.Buffers.Binary;
using SharedDriver;

namespace StreamingTests
{
    /// <summary>Sink that records everything it gets.</summary>
    public class RecordingSink : IStreamSink
    {
        public readonly List<byte> Data = new();
        public readonly List<(long first, int count)> Blocks = new();
        public long NextIndex;
        public bool Contiguous = true;
        public int CompletedCalls;
        public StreamEndReason Reason;
        public long Total;
        public string? Error;
        public readonly ManualResetEventSlim Done = new(false);
        public StreamRate? Rate;

        public void OnRate(StreamRate rate) => Rate = rate;

        public void OnSamples(ReadOnlySpan<byte> packedWords, long firstSampleIndex, int sampleCount)
        {
            lock (Data)
            {
                if (firstSampleIndex != NextIndex)
                    Contiguous = false;
                NextIndex = firstSampleIndex + sampleCount;
                Data.AddRange(packedWords.ToArray());
                Blocks.Add((firstSampleIndex, sampleCount));
            }
        }

        public void OnCompleted(StreamEndReason reason, long totalSamples, string? error)
        {
            CompletedCalls++;
            Reason = reason;
            Total = totalSamples;
            Error = error;
            Done.Set();
        }
    }

    public static class Proto
    {
        /// <summary>Packs counter samples [start, start+count) for a channel count into words (count must fill whole words).</summary>
        public static byte[] CounterPayload(long start, int samples, int channelCount, uint counterOffset = 0)
        {
            int spw = 32 / channelCount;
            uint mask = (1u << channelCount) - 1;
            var payload = new byte[samples / spw * 4];
            for (int w = 0; w < samples / spw; w++)
            {
                uint word = 0;
                for (int s = 0; s < spw; s++)
                    word |= ((uint)(start + w * spw + s + counterOffset) & mask) << (s * channelCount);
                BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(w * 4), word);
            }
            return payload;
        }

        public const uint SysClock = 200_000_000;

        /// <summary>RATE packet (seq 0), default 200 MHz / 200 = 1 MS/s.</summary>
        public static byte[] Rate(uint cyclesPerSample = 200) => StreamReceiver.BuildRatePacket(SysClock, cyclesPerSample);

        /// <summary>Builds a full counter stream: RATE, `packets` DATA packets of `wordsPerPacket` words, then END.</summary>
        public static byte[] CounterStream(int channelCount, int packets, int wordsPerPacket, long? endTotal = null, byte endReason = 0)
        {
            int spw = 32 / channelCount;
            var ms = new MemoryStream();
            ms.Write(Rate());
            long sample = 0;
            ushort seq = 1;
            for (int p = 0; p < packets; p++)
            {
                var payload = CounterPayload(sample, wordsPerPacket * spw, channelCount);
                ms.Write(StreamReceiver.BuildDataPacket(seq++, payload));
                sample += wordsPerPacket * spw;
            }
            ms.Write(StreamReceiver.BuildEndPacket(seq, (ulong)(endTotal ?? sample), endReason));
            return ms.ToArray();
        }

        public static void FeedChunked(StreamReceiver rx, byte[] data, Func<int> chunkSize)
        {
            int pos = 0;
            while (pos < data.Length)
            {
                int n = Math.Min(data.Length - pos, Math.Max(1, chunkSize()));
                rx.Feed(data.AsSpan(pos, n));
                pos += n;
            }
        }
    }

    /// <summary>Run sink that merges runs split across calls and records everything.</summary>
    public class RunRecordingSink : IStreamRunSink
    {
        public readonly List<StreamRun> Runs = new();
        public long NextIndex;
        public bool Contiguous = true;
        public bool AdjacentSameValueInCall;
        public int CompletedCalls;
        public StreamEndReason Reason;
        public long Total;
        public string? Error;
        public StreamRate? Rate;
        public readonly ManualResetEventSlim Done = new(false);

        public void OnRate(StreamRate rate) => Rate = rate;

        public void OnSamples(ReadOnlySpan<byte> packedWords, long firstSampleIndex, int sampleCount) =>
            throw new InvalidOperationException("samples on a run sink");

        public void OnRuns(ReadOnlySpan<StreamRun> runs, long firstSampleIndex)
        {
            lock (Runs)
            {
                if (firstSampleIndex != NextIndex)
                    Contiguous = false;
                for (int i = 0; i < runs.Length; i++)
                {
                    var r = runs[i];
                    if (i > 0 && runs[i - 1].Value == r.Value)
                        AdjacentSameValueInCall = true;
                    if (Runs.Count > 0 && Runs[^1].Value == r.Value)
                        Runs[^1] = new StreamRun(r.Value, Runs[^1].Length + r.Length);
                    else
                        Runs.Add(r);
                    NextIndex += r.Length;
                }
            }
        }

        public void OnCompleted(StreamEndReason reason, long totalSamples, string? error)
        {
            CompletedCalls++;
            Reason = reason;
            Total = totalSamples;
            Error = error;
            Done.Set();
        }
    }

    public static class Rle
    {
        /// <summary>
        /// Encodes runs as the device would: first record over-counted by the virtual sample (value 0), long runs split.
        /// Adjacent input runs may have the same value (they stay separate records, like saturation splits).
        /// </summary>
        public static List<uint> Encode(IEnumerable<StreamRun> runs, int c)
        {
            long max = StreamReceiver.MaxRecordLength(c);
            var records = new List<uint>();
            bool first = true;
            foreach (var r in runs)
            {
                long len = r.Length;
                if (first)
                {
                    first = false;
                    if (r.Value != 0)
                        records.Add(StreamReceiver.EncodeRecord(0, 1, c));
                    else
                        len++;
                }
                while (len > 0)
                {
                    long l = Math.Min(len, max);
                    records.Add(StreamReceiver.EncodeRecord(r.Value, l, c));
                    len -= l;
                }
            }
            return records;
        }

        /// <summary>RATE, RLE_DATA packets (recordsPerPacket each), END.</summary>
        public static byte[] Stream(IList<StreamRun> runs, int c, int recordsPerPacket = 1024, long? endTotal = null, byte endReason = 0, uint cps = 200)
        {
            var records = Encode(runs, c);
            var ms = new MemoryStream();
            ms.Write(Proto.Rate(cps));
            ushort seq = 1;
            for (int i = 0; i < records.Count; i += recordsPerPacket)
            {
                var chunk = records.Skip(i).Take(recordsPerPacket).ToArray();
                ms.Write(StreamReceiver.BuildRlePacket(seq++, chunk));
            }
            long total = runs.Sum(r => r.Length);
            ms.Write(StreamReceiver.BuildEndPacket(seq, (ulong)(endTotal ?? total), endReason));
            return ms.ToArray();
        }

        /// <summary>Random runs: lengths mostly short, some very long; adjacent values may repeat (if allowRepeat).</summary>
        public static List<StreamRun> Random(int seed, int count, int c, long maxLong = 1L << 20, bool allowRepeat = false)
        {
            var rnd = new Random(seed);
            uint mask = (1u << c) - 1;
            var runs = new List<StreamRun>();
            uint last = uint.MaxValue;
            for (int i = 0; i < count; i++)
            {
                uint v;
                do v = (uint)rnd.Next() & mask; while (!allowRepeat && v == last && mask != 0);
                long len = rnd.Next(10) == 0 ? 1 + (long)(rnd.NextDouble() * maxLong) : rnd.Next(1, 50);
                runs.Add(new StreamRun(v, len));
                last = v;
            }
            return runs;
        }

        /// <summary>Merges adjacent equal values.</summary>
        public static List<StreamRun> Normalize(IEnumerable<StreamRun> runs)
        {
            var r = new List<StreamRun>();
            foreach (var x in runs)
            {
                if (x.Length == 0) continue;
                if (r.Count > 0 && r[^1].Value == x.Value)
                    r[^1] = new StreamRun(x.Value, r[^1].Length + x.Length);
                else
                    r.Add(x);
            }
            return r;
        }

        public static ushort[] Expand(IEnumerable<StreamRun> runs)
        {
            var list = new List<ushort>();
            foreach (var r in runs)
                for (long i = 0; i < r.Length; i++)
                    list.Add((ushort)r.Value);
            return list.ToArray();
        }
    }
}
