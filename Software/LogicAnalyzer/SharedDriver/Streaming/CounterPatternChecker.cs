using System;
using System.Buffers.Binary;

namespace SharedDriver
{
    /// <summary>
    /// Verifies the test source (STREAM_START source = 1): every sample must be the previous one + 1, truncated to
    /// channelCount bits. The start value is taken from the first sample (the spec doesn't require the counter to start at 0).
    /// </summary>
    public sealed class CounterPatternChecker
    {
        readonly int channelCount;
        readonly int samplesPerWord;
        readonly uint mask;
        uint expected;
        bool started;

        public long CheckedSamples { get; private set; }
        public long ErrorCount { get; private set; }
        public long FirstErrorIndex { get; private set; } = -1;
        public string? FirstError { get; private set; }

        public CounterPatternChecker(int ChannelCount)
        {
            if (!StreamSession.IsValidChannelCount(ChannelCount))
                throw new ArgumentOutOfRangeException(nameof(ChannelCount));

            channelCount = ChannelCount;
            samplesPerWord = 32 / ChannelCount;
            mask = (1u << ChannelCount) - 1;
        }

        /// <summary>Checks a block of packed words (as delivered to IStreamSink.OnSamples).</summary>
        public void Check(ReadOnlySpan<byte> packedWords, long firstSampleIndex, int sampleCount)
        {
            if (firstSampleIndex != CheckedSamples)
            {
                Error(firstSampleIndex, $"non contiguous block: expected index {CheckedSamples}, got {firstSampleIndex}");
                CheckedSamples = firstSampleIndex;
            }

            int words = packedWords.Length / 4;
            long index = firstSampleIndex;
            int remaining = sampleCount;

            for (int w = 0; w < words && remaining > 0; w++)
            {
                uint word = BinaryPrimitives.ReadUInt32LittleEndian(packedWords.Slice(w * 4));

                for (int s = 0; s < samplesPerWord && remaining > 0; s++, remaining--, index++)
                {
                    uint value = (word >> (s * channelCount)) & mask;

                    if (!started)
                    {
                        started = true;
                        expected = value;
                    }

                    if (value != expected)
                    {
                        Error(index, $"sample {index}: expected 0x{expected:X}, got 0x{value:X}");
                        expected = value;
                    }

                    expected = (expected + 1) & mask;
                }
            }

            CheckedSamples = firstSampleIndex + sampleCount;
        }

        void Error(long index, string message)
        {
            ErrorCount++;
            if (FirstErrorIndex < 0)
            {
                FirstErrorIndex = index;
                FirstError = message;
            }
        }
    }
}
