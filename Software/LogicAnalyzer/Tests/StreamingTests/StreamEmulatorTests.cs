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

        static (IStreamCaptureStore store, StreamPatternChecker? checker) Run(StreamEmulatorDriver drv, StreamSession s, int ms, bool stop = true)
        {
            var store = StreamStoreFactory.Create(s);
            var checker = StreamPatternChecker.Create(s);
            var done = new ManualResetEventSlim();
            store.Completed += (o, e) => done.Set();
            Assert.Equal(StreamError.None, drv.StartStream(s, new StreamCheckingSink(store, checker)));
            Thread.Sleep(ms);
            if (stop)
                drv.StopStream();
            Assert.True(done.Wait(10000));
            Assert.False(drv.IsStreaming);
            return (store, checker);
        }

        [Theory]
        [InlineData(StreamMode.Rle, StreamSource.Sparse, 4_000_000)]
        [InlineData(StreamMode.Rle, StreamSource.Dense, 200_000)]
        [InlineData(StreamMode.Raw, StreamSource.Sparse, 4_000_000)]
        [InlineData(StreamMode.Raw, StreamSource.Dense, 4_000_000)]
        [InlineData(StreamMode.Raw, StreamSource.Counter, 3_000_000)]
        public void TestSources_BothModes_CheckedExactly(StreamMode mode, StreamSource source, int freq)
        {
            using var drv = new StreamEmulatorDriver();
            var s = new StreamSession { ChannelCount = source == StreamSource.Counter ? 8 : 1, Frequency = freq, Source = source, Mode = mode };
            if (source == StreamSource.Counter) s.Frequency = 1_000_000;
            var (store, checker) = Run(drv, s, 700);
            using var _ = store;

            Assert.Equal(mode, store.Mode);
            Assert.Equal(StreamEndReason.HostStop, store.EndReason);
            Assert.Null(store.EndError);
            Assert.NotNull(store.Rate);
            Assert.Equal(StreamRate.Nearest(200_000_000, s.Frequency), store.Rate);
            Assert.Equal(0, checker!.ErrorCount);
            Assert.Equal(store.SampleCount, checker.CheckedSamples);
            Assert.InRange(store.SampleCount, (long)(store.SampleRate * 0.4), (long)(store.SampleRate * 1.5));

            //The stored data is the pattern too
            if (source == StreamSource.Sparse)
            {
                var c = new SparsePatternChecker();
                long pos = 0;
                store.ForEachRun(0, store.SampleCount, (v, st, l) => { c.CheckRuns(new[] { new StreamRun(v, l) }, pos); pos += l; });
                c.Finish();
                Assert.Equal(0, c.ErrorCount);
            }
        }

        [Fact]
        public void Rle_ActualRate_IsTheIntegerDivider()
        {
            //3 MHz from 200 MHz: 67 cycles → 2.985 MS/s
            using var drv = new StreamEmulatorDriver();
            var (store, _) = Run(drv, new StreamSession { ChannelCount = 1, Frequency = 3_000_000, Source = StreamSource.Sparse, Mode = StreamMode.Rle }, 300);
            using var __ = store;
            Assert.Equal(new StreamRate(200_000_000, 67), store.Rate);
            Assert.Equal(200_000_000.0 / 67, store.SampleRate);
            Assert.Equal(2_985_075, store.ToCaptureSession(0, 10).Frequency);
        }

        [Fact]
        public void Rle_Pins_MultiChannel_MatchesSignal()
        {
            using var drv = new StreamEmulatorDriver();
            var s = new StreamSession { FirstChannel = 4, ChannelCount = 8, Frequency = 16_000_000, Mode = StreamMode.Rle };
            var (store, _) = Run(drv, s, 500);
            using var __ = store;
            Assert.Equal(StreamEndReason.HostStop, store.EndReason);
            Assert.True(store.SampleCount > 4_000_000);
            //Small storage compared to raw (1 byte per sample at 8 channels)
            Assert.True(store.ByteCount < store.SampleCount / 50, $"bytes {store.ByteCount} for {store.SampleCount} samples");
            var values = store.GetSampleValues(store.SampleCount - 50_000, 50_000);
            for (int i = 0; i < values.Length; i += 13)
                Assert.Equal(StreamEmulatorDriver.RlePinsValue(store.SampleCount - 50_000 + i, 8), values[i]);
        }

        [Fact]
        public void Rle_DenseAboveRecordRate_Overflows()
        {
            //1 MS/s dense = 1M records/s, the emulated link drains 250k records/s
            using var drv = new StreamEmulatorDriver { EmulatedMaxBytesPerSecond = 1_000_000 };
            var (store, checker) = Run(drv, new StreamSession { ChannelCount = 1, Frequency = 1_000_000, Source = StreamSource.Dense, Mode = StreamMode.Rle }, 0, stop: false);
            using var _ = store;
            Assert.Equal(StreamEndReason.Overflow, store.EndReason);
            Assert.Equal(0, checker!.ErrorCount);
            Assert.True(store.SampleCount > 10_000);
        }

        [Fact]
        public void Rle_DenseBelowRecordRate_DoesNotOverflow()
        {
            using var drv = new StreamEmulatorDriver { EmulatedMaxBytesPerSecond = 1_000_000 };
            var (store, checker) = Run(drv, new StreamSession { ChannelCount = 1, Frequency = 200_000, Source = StreamSource.Dense, Mode = StreamMode.Rle }, 800);
            using var _ = store;
            Assert.Equal(StreamEndReason.HostStop, store.EndReason);
            Assert.Equal(0, checker!.ErrorCount);
        }

        [Fact]
        public void Rle_Validation()
        {
            using var drv = new StreamEmulatorDriver { EmulatedMaxBytesPerSecond = 1_000_000, EmulatedRleMaxFrequency = 16_000_000 };
            var info = drv.GetStreamInfo();
            Assert.True(info.RleSupported);
            Assert.Equal(250_000, info.MaxRecordsPerSecond);
            Assert.Equal(16_000_000, info.GetMaxFrequency(16, StreamMode.Rle));
            var sink = new RunRecordingSink();
            Assert.Equal(StreamError.BadFrequency, drv.StartStream(new StreamSession { ChannelCount = 1, Frequency = 16_000_001, Mode = StreamMode.Rle }, sink));
            Assert.Equal(StreamError.BadParams, drv.StartStream(new StreamSession { ChannelCount = 1, Frequency = 1000, Mode = StreamMode.Rle, Source = StreamSource.Counter }, sink));
            Assert.Equal(StreamError.BadParams, drv.StartStream(new StreamSession { ChannelCount = 2, Frequency = 1000, Source = StreamSource.Dense }, sink));
            drv.EmulatedRleMaxFrequency = 0;
            Assert.Equal(StreamError.BadMode, drv.StartStream(new StreamSession { ChannelCount = 1, Frequency = 1000, Mode = StreamMode.Rle }, sink));
        }

        [Fact]
        public void Rle_StopImmediately_ZeroOrFewSamples_Clean()
        {
            using var drv = new StreamEmulatorDriver();
            var (store, checker) = Run(drv, new StreamSession { ChannelCount = 1, Frequency = 1000, Source = StreamSource.Sparse, Mode = StreamMode.Rle }, 0);
            using var _ = store;
            Assert.Equal(StreamEndReason.HostStop, store.EndReason);
            Assert.Null(store.EndError);
            Assert.Equal(0, checker!.ErrorCount);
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
