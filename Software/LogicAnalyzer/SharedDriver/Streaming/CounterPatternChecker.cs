using System;
using System.Buffers.Binary;

namespace SharedDriver
{
    /// <summary>
    /// Verifies the test source (STREAM_START source = 1): every sample must be the previous one + 1, truncated to
    /// channelCount bits. The start value is taken from the first sample (the spec doesn't require the counter to start at 0).
    /// </summary>
    public sealed class CounterPatternChecker : StreamPatternChecker
    {
        readonly int channelCount;
        readonly int samplesPerWord;
        readonly uint mask;
        uint expected;
        bool started;

        public CounterPatternChecker(int ChannelCount)
        {
            if (!StreamSession.IsValidChannelCount(ChannelCount))
                throw new ArgumentOutOfRangeException(nameof(ChannelCount));

            channelCount = ChannelCount;
            samplesPerWord = 32 / ChannelCount;
            mask = (1u << ChannelCount) - 1;
        }

        /// <summary>Checks a block of packed words (as delivered to IStreamSink.OnSamples).</summary>
        public override void Check(ReadOnlySpan<byte> packedWords, long firstSampleIndex, int sampleCount)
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

        /// <summary>Runs (RLE): with the counter every sample differs from the previous one, so every run has length 1.</summary>
        public override void CheckRuns(ReadOnlySpan<StreamRun> runs, long firstSampleIndex)
        {
            if (firstSampleIndex != CheckedSamples)
            {
                Error(firstSampleIndex, $"non contiguous block: expected index {CheckedSamples}, got {firstSampleIndex}");
                CheckedSamples = firstSampleIndex;
            }

            long index = firstSampleIndex;
            foreach (var run in runs)
            {
                if (!started)
                {
                    started = true;
                    expected = run.Value;
                }
                if (run.Value != expected)
                {
                    Error(index, $"sample {index}: expected 0x{expected:X}, got 0x{run.Value:X}");
                    expected = run.Value;
                }
                if (run.Length != 1 && mask != 0)
                    Error(index, $"sample {index}: value 0x{run.Value:X} repeated {run.Length} times");
                expected = (expected + (uint)run.Length) & mask;
                index += run.Length;
            }
            CheckedSamples = index;
        }
    }
}
