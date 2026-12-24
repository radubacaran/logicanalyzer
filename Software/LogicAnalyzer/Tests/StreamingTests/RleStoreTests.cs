using System.Buffers.Binary;
using System.Text.Json;
using SharedDriver;

namespace StreamingTests
{
    /// <summary>RleCaptureStore against brute-force expansion, and the shared IStreamCaptureStore behaviour.</summary>
    public class RleStoreTests
    {
        static RleCaptureStore Fill(int c, IList<StreamRun> runs, int perCall = 37, bool complete = true, long? completeTotal = null, uint cps = 200, uint sys = 200_000_000)
        {
            var store = new RleCaptureStore(new StreamSession { FirstChannel = 2, ChannelCount = c, Frequency = 1_000_000, Mode = StreamMode.Rle });
            store.OnRate(new StreamRate(sys, cps));
            long pos = 0;
            for (int i = 0; i < runs.Count; i += perCall)
            {
                var chunk = runs.Skip(i).Take(perCall).ToArray();
                store.OnRuns(chunk, pos);
                pos += chunk.Sum(r => r.Length);
            }
            if (complete)
                store.OnCompleted(StreamEndReason.HostStop, completeTotal ?? pos, null);
            return store;
        }

        static byte[] BruteActivity(ushort[] values, int c, long start, long end, int columns)
        {
            var dest = new byte[c * columns];
            double spc = (double)(end - start) / columns;
            for (int col = 0; col < columns; col++)
            {
                long s0 = start + (long)Math.Ceiling(col * spc);
                long s1 = start + (long)Math.Ceiling((col + 1) * spc);
                if (s1 <= s0) s1 = s0 + 1;
                s0 = Math.Max(0, s0);
                s1 = Math.Min(values.Length, s1);
                for (int k = 0; k < c; k++)
                {
                    byte e = 0;
                    for (long s = s0; s < s1; s++)
                        e |= (byte)(((values[s] >> k) & 1) == 1 ? 2 : 1);
                    dest[k * columns + col] = e;
                }
            }
            return dest;
        }

        [Theory]
        [InlineData(1, false)]
        [InlineData(4, true)]
        [InlineData(8, false)]
        [InlineData(16, true)]
        public void RandomAccess_MatchesBruteForce(int c, bool complete)
        {
            //Adjacent equal values (split runs) are merged by the store; 16 channels exercise record splitting
            var runs = Rle.Random(c, 5000, c, maxLong: 200_000, allowRepeat: true);
            using var store = Fill(c, runs, complete: complete);
            var expected = Rle.Expand(runs);
            Assert.Equal(expected.Length, store.SampleCount);
            Assert.Equal(Rle.Normalize(runs).Count, store.RunCount);
            Assert.True(store.RecordCount > RleCaptureStore.BlockRecords, $"records {store.RecordCount}"); //several index blocks

            var rnd = new Random(c);
            for (int t = 0; t < 60; t++)
            {
                long start = (long)(rnd.NextDouble() * (expected.Length - 10));
                int count = rnd.Next(1, t % 3 == 0 ? 2_000_000 : 3000);
                count = (int)Math.Min(count, expected.Length - start + 50);
                var values = store.GetSampleValues(start, count);
                var all = store.GetSamples(start, count);
                int ch = rnd.Next(0, c);
                var one = store.GetChannelSamples(ch, start, count);
                long n = Math.Min(count, expected.Length - start);
                Assert.Equal(n, values.Length);
                for (int i = 0; i < n; i += (n > 10000 ? 7 : 1))
                {
                    ushort v = expected[start + i];
                    Assert.Equal(v, values[i]);
                    Assert.Equal((byte)((v >> ch) & 1), one[i]);
                    Assert.Equal((byte)((v >> (c - 1)) & 1), all[c - 1][i]);
                }
                Assert.Equal(expected[start], store.GetSample(start));
            }
            Assert.Equal(expected[^1], store.GetSample(expected.Length - 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => store.GetSample(expected.Length));
        }

        [Theory]
        [InlineData(1, 37, 0, 0)]
        [InlineData(4, 640, 0, 0)]
        [InlineData(16, 1000, 0, 0)]
        [InlineData(8, 200, 1000, 1200)]   //zoomed in: fewer samples than columns
        [InlineData(2, 333, 12345, 900_000)]
        public void Activity_MatchesBruteForce(int c, int columns, long from, long to)
        {
            var runs = Rle.Random(c + columns, 30_000, c, maxLong: 2000, allowRepeat: true);
            using var store = Fill(c, runs, complete: false); //open tail included
            var values = Rle.Expand(runs);
            long start = to > 0 ? from : -values.Length / 10;
            long end = to > 0 ? to : values.Length + values.Length / 10;
            var dest = new byte[c * columns];
            store.GetActivity(start, end, columns, dest);
            Assert.Equal(BruteActivity(values, c, start, end, columns), dest);
        }

        [Fact]
        public void ForEachRun_IsMaximalAndClipped()
        {
            var runs = Rle.Random(3, 3000, 2, maxLong: 100_000, allowRepeat: true);
            using var store = Fill(2, runs);
            var norm = Rle.Normalize(runs);

            var all = new List<StreamRun>();
            store.ForEachRun(0, store.SampleCount, (v, s, l) => all.Add(new StreamRun(v, l)));
            Assert.Equal(norm, all);

            //Clipped window
            var values = Rle.Expand(runs);
            long a = 123_457, n = 2_000_001;
            var part = new List<StreamRun>();
            long next = a;
            store.ForEachRun(a, n, (v, s, l) => { Assert.Equal(next, s); next = s + l; part.Add(new StreamRun(v, l)); });
            Assert.Equal(a + n, next);
            Assert.Equal(Rle.Normalize(values.Skip((int)a).Take((int)n).Select(v => new StreamRun(v, 1))), part);
        }

        [Fact]
        public void RawStore_ForEachRun_MatchesRle()
        {
            var runs = Rle.Random(9, 2000, 4, maxLong: 3000);
            var values = Rle.Expand(runs);
            using var raw = new StreamCaptureStore(new StreamSession { ChannelCount = 4, Frequency = 1000 });
            var payload = new byte[(values.Length + 7) / 8 * 4];
            for (int i = 0; i < values.Length; i++)
                payload[i / 2] |= (byte)(values[i] << (i % 2 * 4));
            raw.OnSamples(payload, 0, values.Length);
            raw.OnCompleted(StreamEndReason.HostStop, values.Length, null);
            var got = new List<StreamRun>();
            raw.ForEachRun(0, values.Length, (v, s, l) => got.Add(new StreamRun(v, l)));
            Assert.Equal(Rle.Normalize(runs), got);
        }

        [Fact]
        public void HoursOfIdle_CostAlmostNothing()
        {
            //5 hours at 16 MS/s, one channel, three edges
            long hour = 16_000_000L * 3600;
            var runs = new List<StreamRun> { new(0, 5 * hour), new(1, 10), new(0, 1000) };
            using var store = Fill(1, runs, complete: false);
            //The open tail run is still in memory; 5 h of 0 = 288e9 samples = 135 records of 2^31
            Assert.Equal(5 * hour + 1010, store.SampleCount);
            Assert.True(store.ByteCount < 1024, $"bytes {store.ByteCount}");
            Assert.Equal(1, store.GetSample(5 * hour + 3));
            Assert.Equal(0, store.GetSample(5 * hour - 1));
            var dest = new byte[1000];
            store.GetActivity(0, store.SampleCount, 1000, dest);
            Assert.Equal(3, dest[999]); //last column holds the pulse
            Assert.Equal(1, dest[0]);
            store.OnCompleted(StreamEndReason.HostStop, store.SampleCount, null);
            Assert.True(new FileInfo(store.FilePath).Length < 1024);
        }

        [Fact]
        public void Completion_TruncatesOpenRun_AndFullRebuild()
        {
            var runs = new List<StreamRun> { new(1, 10), new(0, 20), new(1, 30) };
            using (var store = Fill(1, runs, completeTotal: 45))
            {
                Assert.Equal(45, store.SampleCount);
                Assert.Equal(1, store.GetSample(44));
                Assert.Equal(0, store.GetSample(29));
            }
            using (var store = Fill(1, runs, completeTotal: 15)) //cuts into a closed run
            {
                Assert.Equal(15, store.SampleCount);
                Assert.Equal(new ushort[] { 1, 1, 0, 0, 0, 0, 0 }, store.GetSampleValues(8, 100));
            }
        }

        [Fact]
        public void NonContiguousRuns_Throw()
        {
            using var store = new RleCaptureStore(new StreamSession { ChannelCount = 1, Frequency = 1000, Mode = StreamMode.Rle });
            store.OnRuns(new[] { new StreamRun(0, 5) }, 0);
            Assert.Throws<InvalidOperationException>(() => store.OnRuns(new[] { new StreamRun(1, 5) }, 7));
        }

        [Fact]
        public void PackedSamples_AreStoredAsRuns()
        {
            using var store = new RleCaptureStore(new StreamSession { ChannelCount = 8, Frequency = 1000, Mode = StreamMode.Rle });
            store.OnSamples(new byte[] { 1, 1, 1, 2, 2, 2, 2, 3 }, 0, 7);
            Assert.Equal(7, store.SampleCount);
            Assert.Equal(new ushort[] { 1, 1, 1, 2, 2, 2, 2 }, store.GetSampleValues(0, 7));
            Assert.Equal(2, store.RunCount);
        }

        [Fact]
        public void ToCaptureSession_UsesExactRate()
        {
            var runs = Rle.Random(1, 500, 4, maxLong: 100);
            using var store = Fill(4, runs, cps: 67); //200 MHz / 67 = 2.985 MS/s
            var cs = store.ToCaptureSession(100, 5000, new[] { "A" });
            Assert.Equal(2_985_075, cs.Frequency);
            Assert.Equal(5000, cs.TotalSamples);
            Assert.Equal(new[] { 2, 3, 4, 5 }, cs.CaptureChannels.Select(c => c.ChannelNumber));
            var values = Rle.Expand(runs);
            Assert.Equal((byte)((values[142] >> 2) & 1), cs.CaptureChannels[2].Samples![42]);
            Assert.Equal(200_000_000.0 / 67, store.SampleRate);
            Assert.Equal(store.SampleCount / (200_000_000.0 / 67), store.Duration, 9);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(16)]
        public void SaveRaw_WritesRecordsAndMetadata(int c)
        {
            var runs = Rle.Random(c, 1000, c, maxLong: 300_000);
            using var store = Fill(c, runs, complete: false);
            var path = Path.Combine(Path.GetTempPath(), $"la_test_{Guid.NewGuid():N}.bin");
            try
            {
                store.SaveRaw(path);
                var bytes = File.ReadAllBytes(path);
                var meta = JsonSerializer.Deserialize<StreamRawFileInfo>(File.ReadAllText(path + ".json"))!;
                Assert.Equal("Rle", meta.Mode);
                Assert.Equal(runs.Sum(r => r.Length), meta.TotalSamples);
                Assert.Equal(200_000_000u, meta.SysClockHz);
                Assert.Equal(200u, meta.CyclesPerSample);
                Assert.Equal(bytes.Length / 4, meta.RecordCount);

                //Decode per the description
                var decoded = new List<StreamRun>();
                for (int i = 0; i < bytes.Length; i += 4)
                {
                    uint w = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i));
                    decoded.Add(new StreamRun(w & ((1u << c) - 1), (w >> c) + 1L));
                }
                Assert.Equal(Rle.Normalize(runs), Rle.Normalize(decoded));
            }
            finally
            {
                File.Delete(path);
                File.Delete(path + ".json");
            }
        }

        [Fact]
        public void Vcd_And_Csv_FromRuns_ExactTimestamps()
        {
            //200 MHz / 3 → 15 ns per sample (ns timescale)
            var runs = new List<StreamRun> { new(0, 3), new(1, 1), new(3, 2), new(2, 1_000_000_000) };
            using var store = Fill(2, runs, cps: 3);
            var vcd = Path.GetTempFileName();
            var csv = Path.GetTempFileName();
            try
            {
                StreamExport.WriteVcd(store, vcd, new[] { "clk" });
                var lines = File.ReadAllLines(vcd);
                Assert.Contains("$timescale 1 ns $end", lines);
                Assert.Contains("$var wire 1 ! clk $end", lines);
                Assert.Contains("$var wire 1 \" CH4 $end", lines);
                var body = lines.SkipWhile(l => l != "$enddefinitions $end").Skip(1).ToArray();
                Assert.Equal(new[] { "#0", "0!", "0\"", "#45", "1!", "#60", "1\"", "#90", "0!", "#" + (1_000_000_006L * 15) }, body);

                StreamExport.WriteCsv(store, csv);
                var rows = File.ReadAllLines(csv);
                Assert.Equal("sample,time_s,CH3,CH4", rows[0]);
                Assert.Equal("0,0,0,0", rows[1]);
                Assert.Equal("3,0.000000045,1,0", rows[2]);
                Assert.Equal("6,0.00000009,0,1", rows[4]);
                Assert.Equal(5, rows.Length);
            }
            finally
            {
                File.Delete(vcd);
                File.Delete(csv);
            }

            //133 MHz: the period is not a whole number of ns (nor ps): ps timescale, rounded
            using var store2 = Fill(1, new List<StreamRun> { new(1, 13), new(0, 13) }, cps: 1, sys: 133_000_000);
            var vcd2 = Path.GetTempFileName();
            try
            {
                StreamExport.WriteVcd(store2, vcd2);
                var lines = File.ReadAllLines(vcd2);
                Assert.Contains("$timescale 1 ps $end", lines);
                Assert.Contains("#97744", lines); //13 / 133 MHz = 97744.36 ps
                Assert.Contains("#195489", lines); //26 / 133 MHz = 195488.7 ps
            }
            finally
            {
                File.Delete(vcd2);
            }
        }

        [Fact]
        public void Factory_CreatesStoreForMode()
        {
            using var a = StreamStoreFactory.Create(new StreamSession { ChannelCount = 8, Frequency = 1000 });
            using var b = StreamStoreFactory.Create(new StreamSession { ChannelCount = 1, Frequency = 1000, Mode = StreamMode.Rle });
            Assert.IsType<StreamCaptureStore>(a);
            Assert.IsType<RleCaptureStore>(b);
            Assert.Equal(StreamMode.Raw, a.Mode);
            Assert.Equal(StreamMode.Rle, b.Mode);
            var path = b.FilePath;
            Assert.True(File.Exists(path));
            b.Dispose();
            Assert.False(File.Exists(path));
        }

        [Fact]
        public void LiveSampleCount_ExtrapolatesWhileRunning()
        {
            using var store = new RleCaptureStore(new StreamSession { ChannelCount = 1, Frequency = 1_000_000, Mode = StreamMode.Rle });
            store.OnRate(new StreamRate(200_000_000, 200));
            store.OnRuns(new[] { new StreamRun(1, 10) }, 0);
            Thread.Sleep(300);
            long live = store.GetLiveSampleCount();
            Assert.InRange(live, 150_000, 1_000_000);
            store.OnCompleted(StreamEndReason.HostStop, 10, null);
            Assert.Equal(10, store.GetLiveSampleCount());
        }
    }
}
