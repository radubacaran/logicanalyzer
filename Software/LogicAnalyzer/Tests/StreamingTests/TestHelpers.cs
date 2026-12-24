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

        /// <summary>Builds a full counter stream: `packets` DATA packets of `wordsPerPacket` words then END.</summary>
        public static byte[] CounterStream(int channelCount, int packets, int wordsPerPacket, ushort firstSeq = 0, long? endTotal = null, byte endReason = 0)
        {
            int spw = 32 / channelCount;
            var ms = new MemoryStream();
            long sample = 0;
            ushort seq = firstSeq;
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
}
