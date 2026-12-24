using System.Text.Json;
using SharedDriver;

namespace StreamingTests
{
    public class StreamCaptureStoreTests
    {
        static StreamCaptureStore FillStore(int channelCount, long samples, int blockWords = 1024, bool complete = true, long? completeTotal = null)
        {
            var store = new StreamCaptureStore(new StreamSession { FirstChannel = 2, ChannelCount = channelCount, Frequency = 1_000_000 });
            int spw = 32 / channelCount;
            long done = 0;
            while (done < samples)
            {
                int n = (int)Math.Min(blockWords * spw, samples - done);
                n = (n + spw - 1) / spw * spw;
                var payload = PatternPayload(done, n, channelCount);
                store.OnSamples(payload, done, n);
                done += n;
            }
            if (complete)
                store.OnCompleted(StreamEndReason.HostStop, completeTotal ?? samples, null);
            return store;
        }

        static uint Value(long index, int channelCount) => StreamEmulatorDriver.PatternValue(index, channelCount, false) ^ (uint)((index * 2654435761L) >> 7 & 1);

        static byte[] PatternPayload(long start, int samples, int c)
        {
            int spw = 32 / c;
            var payload = new byte[samples / spw * 4];
            for (int w = 0; w < samples / spw; w++)
            {
                uint word = 0;
                for (int s = 0; s < spw; s++)
                    word |= Value(start + w * spw + s, c) << (s * c);
                BitConverter.GetBytes(word).CopyTo(payload, w * 4);
            }
            return payload;
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(4)]
        [InlineData(8)]
        [InlineData(16)]
        public void RandomAccess_MatchesSource(int c)
        {
            using var store = FillStore(c, 300_000);
            Assert.Equal(300_000, store.SampleCount);

            var rnd = new Random(c);
            for (int t = 0; t < 20; t++)
            {
                long start = rnd.Next(0, 299_000);
                int count = rnd.Next(1, 1000);
                var all = store.GetSamples(start, count);
                var values = store.GetSampleValues(start, count);
                int ch = rnd.Next(0, c);
                var one = store.GetChannelSamples(ch, start, count);

                for (int i = 0; i < count; i++)
                {
                    uint v = Value(start + i, c);
                    Assert.Equal(v, values[i]);
                    for (int k = 0; k < c; k++)
                        Assert.Equal((byte)((v >> k) & 1), all[k][i]);
                    Assert.Equal((byte)((v >> ch) & 1), one[i]);
                }
            }

            Assert.Equal((int)Value(12345, c), store.GetSample(12345));
        }

        [Fact]
        public void LargeRange_SpansChunks()
        {
            using var store = FillStore(2, 3_000_000);
            var all = store.GetSamples(17, 2_500_000);
            for (int i = 0; i < 2_500_000; i += 997)
                Assert.Equal((byte)(Value(17 + i, 2) & 1), all[0][i]);
            Assert.Equal((byte)((Value(17 + 2_499_999, 2) >> 1) & 1), all[1][2_499_999]);
        }

        [Fact]
        public void Range_IsClampedToStoredSamples()
        {
            using var store = FillStore(8, 1000);
            Assert.Equal(100, store.GetSamples(900, 500)[0].Length);
            Assert.Empty(store.GetSamples(1000, 10)[0]);
            Assert.Empty(store.GetSamples(-5, 10)[0]);
        }

        [Theory]
        [InlineData(1, 5000, 37)]
        [InlineData(4, 100_000, 640)]
        [InlineData(16, 7777, 1000)]
        [InlineData(8, 50, 200)] //more columns than samples
        public void Activity_MatchesBruteForce(int c, long samples, int columns)
        {
            using var store = FillStore(c, samples);
            long start = -samples / 10, end = samples + samples / 10; //partially outside the data
            var dest = new byte[c * columns];
            store.GetActivity(start, end, columns, dest);

            double spc = (double)(end - start) / columns;
            for (int col = 0; col < columns; col++)
            {
                long s0 = start + (long)Math.Ceiling(col * spc);
                long s1 = start + (long)Math.Ceiling((col + 1) * spc);
                if (s1 <= s0) s1 = s0 + 1;
                s0 = Math.Max(0, s0);
                s1 = Math.Min(samples, s1);
                for (int k = 0; k < c; k++)
                {
                    byte expected = 0;
                    for (long s = s0; s < s1; s++)
                        expected |= (byte)(((Value(s, c) >> k) & 1) == 1 ? 2 : 1);
                    Assert.True(expected == dest[k * columns + col], $"col {col} ch {k}: expected {expected} got {dest[k * columns + col]}");
                }
            }
        }

        [Fact]
        public void Completion_TruncatesToDeviceTotal()
        {
            using var store = FillStore(1, 64, complete: true, completeTotal: 61);
            Assert.Equal(61, store.SampleCount);
            Assert.True(store.IsCompleted);
            Assert.Equal(StreamEndReason.HostStop, store.EndReason);
        }

        [Fact]
        public void NonContiguousBlock_Throws()
        {
            using var store = new StreamCaptureStore(new StreamSession { ChannelCount = 8, Frequency = 1000 });
            store.OnSamples(new byte[16], 0, 16);
            Assert.Throws<InvalidOperationException>(() => store.OnSamples(new byte[16], 20, 16));
        }

        [Fact]
        public void ToCaptureSession_ProducesAppRepresentation()
        {
            using var store = FillStore(4, 10_000);
            var session = store.ToCaptureSession(100, 5000, new[] { "A", "", "C" });
            Assert.Equal(1_000_000, session.Frequency);
            Assert.Equal(5000, session.TotalSamples);
            Assert.Equal(0, session.PreTriggerSamples);
            Assert.Equal(4, session.CaptureChannels.Length);
            Assert.Equal(new[] { 2, 3, 4, 5 }, session.CaptureChannels.Select(c => c.ChannelNumber));
            Assert.Equal("A", session.CaptureChannels[0].ChannelName);
            Assert.Equal("", session.CaptureChannels[1].ChannelName);
            Assert.Equal((byte)((Value(100 + 42, 4) >> 2) & 1), session.CaptureChannels[2].Samples![42]);
        }

        [Fact]
        public void SaveRaw_WritesPackedDataAndMetadata()
        {
            using var store = FillStore(8, 1001 * 4, complete: true, completeTotal: 4003);
            var path = Path.Combine(Path.GetTempPath(), $"la_test_{Guid.NewGuid():N}.bin");
            try
            {
                store.SaveRaw(path);
                var bytes = File.ReadAllBytes(path);
                Assert.Equal(1001 * 4, bytes.Length);
                Assert.Equal(PatternPayload(0, 4004, 8), bytes);
                var meta = JsonSerializer.Deserialize<StreamRawFileInfo>(File.ReadAllText(path + ".json"))!;
                Assert.Equal(4003, meta.TotalSamples);
                Assert.Equal(8, meta.ChannelCount);
                Assert.Equal(2, meta.FirstChannel);
            }
            finally
            {
                File.Delete(path);
                File.Delete(path + ".json");
            }
        }

        [Fact]
        public void TempFile_IsDeletedOnDispose()
        {
            var store = FillStore(8, 100);
            var path = store.FilePath;
            Assert.True(File.Exists(path));
            store.Dispose();
            Assert.False(File.Exists(path));
        }
    }
}
