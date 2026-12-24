using SharedDriver;

namespace StreamingTests
{
    /// <summary>End to end: emulator (protocol bytes, random chunking) → StreamReceiver → store.</summary>
    public class StreamEmulatorTests
    {
        class CheckingStore : IStreamSink
        {
            public readonly StreamCaptureStore Store;
            public readonly CounterPatternChecker Checker;
            public readonly ManualResetEventSlim Done = new(false);
            public int Completions;

            public CheckingStore(StreamSession s)
            {
                Store = new StreamCaptureStore(s);
                Checker = new CounterPatternChecker(s.ChannelCount);
            }

            public void OnSamples(ReadOnlySpan<byte> packedWords, long firstSampleIndex, int sampleCount)
            {
                Checker.Check(packedWords, firstSampleIndex, sampleCount);
                Store.OnSamples(packedWords, firstSampleIndex, sampleCount);
            }

            public void OnCompleted(StreamEndReason reason, long totalSamples, string? error)
            {
                Interlocked.Increment(ref Completions);
                Store.OnCompleted(reason, totalSamples, error);
                Done.Set();
            }
        }

        [Theory]
        [InlineData(1, 8_000_000)]
        [InlineData(8, 1_000_000)]
        [InlineData(16, 500_000)]
        public void TestPattern_StreamsAtRate_CounterIntact(int c, int freq)
        {
            using var drv = new StreamEmulatorDriver();
            var session = new StreamSession { FirstChannel = 0, ChannelCount = c, Frequency = freq, TestPattern = true };
            var sink = new CheckingStore(session);

            Assert.Equal(StreamError.None, drv.StartStream(session, sink));
            Assert.True(drv.IsStreaming);
            Assert.Equal(StreamError.Busy, drv.StartStream(session, sink));

            Thread.Sleep(600);
            Assert.True(drv.StopStream());
            Assert.True(sink.Done.Wait(5000));
            Assert.False(drv.IsStreaming);

            Assert.Equal(1, sink.Completions);
            Assert.Equal(StreamEndReason.HostStop, sink.Store.EndReason);
            Assert.Equal(0, sink.Checker.ErrorCount);
            long n = sink.Store.SampleCount;
            Assert.InRange(n, (long)(freq * 0.4), (long)(freq * 1.5));

            //Stored data is the counter too
            var values = sink.Store.GetSampleValues(n - 100, 100);
            uint mask = (1u << c) - 1;
            for (int i = 1; i < values.Length; i++)
                Assert.Equal((values[i - 1] + 1) & mask, values[i]);
            sink.Store.Dispose();
        }

        [Fact]
        public void SimulatedOverflow_EndsWithOverflow_DataValid()
        {
            using var drv = new StreamEmulatorDriver { OverflowAfterSeconds = 0.2 };
            var session = new StreamSession { ChannelCount = 4, Frequency = 1_000_000, TestPattern = true };
            var sink = new CheckingStore(session);
            Assert.Equal(StreamError.None, drv.StartStream(session, sink));
            Assert.True(sink.Done.Wait(5000));
            Assert.Equal(StreamEndReason.Overflow, sink.Store.EndReason);
            Assert.Equal(0, sink.Checker.ErrorCount);
            Assert.True(sink.Store.SampleCount > 0);
            sink.Store.Dispose();
        }

        [Fact]
        public void Validation_RejectsBadRequests()
        {
            using var drv = new StreamEmulatorDriver { EmulatedMaxBytesPerSecond = 1_000_000 };
            var sink = new RecordingSink();
            Assert.Equal(StreamError.BadParams, drv.StartStream(new StreamSession { ChannelCount = 3, Frequency = 1000 }, sink));
            Assert.Equal(StreamError.BadParams, drv.StartStream(new StreamSession { FirstChannel = 20, ChannelCount = 8, Frequency = 1000 }, sink));
            Assert.Equal(StreamError.BadFrequency, drv.StartStream(new StreamSession { ChannelCount = 16, Frequency = 600_000 }, sink));
            Assert.Equal(StreamError.BadFrequency, drv.StartStream(new StreamSession { ChannelCount = 8, Frequency = 0 }, sink));
        }

        [Fact]
        public void BaseDriver_DefaultsToUnsupported()
        {
            using var drv = new EmulatedAnalyzerDriver(1);
            Assert.False(drv.GetStreamInfo().Supported);
            Assert.Equal(StreamError.NotSupported, drv.StartStream(new StreamSession { ChannelCount = 8, Frequency = 1000 }, new RecordingSink()));
            Assert.False(drv.StopStream());
        }

        [Fact]
        public void StreamInfo_MaxFrequency_IsBandwidthLimited()
        {
            var info = new StreamInfo { Supported = true, MaxBytesPerSecond = 1_000_000, MaxFrequency = 5_000_000, ChannelCounts = new[] { 1, 2, 4, 8, 16 } };
            Assert.Equal(5_000_000, info.GetMaxFrequency(1));
            Assert.Equal(4_000_000, info.GetMaxFrequency(2));
            Assert.Equal(1_000_000, info.GetMaxFrequency(8));
            Assert.Equal(500_000, info.GetMaxFrequency(16));
        }
    }
}
