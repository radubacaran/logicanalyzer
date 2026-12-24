using SharedDriver;

namespace StreamingTests
{
    /// <summary>v2 protocol: RATE packet and RLE_DATA decoding.</summary>
    public class RleReceiverTests
    {
        [Fact]
        public void Rate_IsParsedAndExposed()
        {
            var data = Proto.CounterStream(8, 2, 4);
            var sink = new RecordingSink();
            var rx = new StreamReceiver(8, sink);
            rx.Feed(data);
            rx.CompleteSink();
            Assert.Equal(StreamEndReason.HostStop, sink.Reason);
            Assert.Equal(new StreamRate(200_000_000, 200), rx.Rate);
            Assert.Equal(new StreamRate(200_000_000, 200), sink.Rate);
            Assert.Equal(1_000_000.0, sink.Rate!.Value.Hz);
        }

        [Fact]
        public void StreamRate_ExactMath()
        {
            var r = new StreamRate(200_000_000, 3); //66.666... MHz
            Assert.Equal(200_000_000.0 / 3, r.Hz, 6);
            Assert.Equal(15, r.TicksOf(1, 9)); //15 ns exactly
            Assert.True(r.IsExactIn(9));
            var r2 = new StreamRate(200_000_000, 7); //35 ns
            Assert.Equal(35_000L * 1_000_000_000, r2.TicksOf(1_000_000_000, 12)); //no rounding drift after 1e9 samples
            var r3 = new StreamRate(125_000_000, 3); //24 ns
            Assert.Equal(24, r3.TicksOf(1, 9));
            var r4 = new StreamRate(133_000_000, 1);
            Assert.False(r4.IsExactIn(9));
            Assert.Equal(StreamRate.Nearest(200_000_000, 3_000_000), new StreamRate(200_000_000, 67));
        }

        [Fact]
        public void MissingRate_IsProtocolError()
        {
            var ms = new MemoryStream();
            ms.Write(StreamReceiver.BuildDataPacket(0, Proto.CounterPayload(0, 64, 8)));
            ms.Write(StreamReceiver.BuildEndPacket(1, 64, 0));
            var sink = new RecordingSink();
            var rx = new StreamReceiver(8, sink);
            rx.Feed(ms.ToArray());
            rx.CompleteSink();
            Assert.Equal(StreamEndReason.ProtocolError, sink.Reason);
            Assert.Contains("RATE", sink.Error);
            Assert.Equal(0, sink.Total);
        }

        [Fact]
        public void MissingRate_RleMode_IsProtocolError()
        {
            var ms = new MemoryStream();
            ms.Write(StreamReceiver.BuildRlePacket(0, new uint[] { StreamReceiver.EncodeRecord(0, 5, 1) }));
            var sink = new RunRecordingSink();
            var rx = new StreamReceiver(1, StreamMode.Rle, sink);
            rx.Feed(ms.ToArray());
            rx.CompleteSink();
            Assert.Equal(StreamEndReason.ProtocolError, sink.Reason);
            Assert.Empty(sink.Runs);
        }

        [Theory]
        [InlineData(1u, 0u, 0)]     //cyclesPerSample 0
        [InlineData(0u, 10u, 0)]    //sysclock 0
        [InlineData(200_000_000u, 10u, 5)] //seq != 0
        public void BadRate_IsProtocolError(uint sys, uint cps, int seq)
        {
            var sink = new RecordingSink();
            var rx = new StreamReceiver(8, sink);
            rx.Feed(StreamReceiver.BuildRatePacket(sys, cps, (ushort)seq));
            rx.CompleteSink();
            Assert.Equal(StreamEndReason.ProtocolError, sink.Reason);
            Assert.Null(sink.Rate);
        }

        [Fact]
        public void DuplicateRate_IsProtocolError()
        {
            var ms = new MemoryStream();
            ms.Write(Proto.Rate());
            ms.Write(StreamReceiver.BuildRatePacket(200_000_000, 100, 1));
            var sink = new RecordingSink();
            var rx = new StreamReceiver(8, sink);
            rx.Feed(ms.ToArray());
            rx.CompleteSink();
            Assert.Equal(StreamEndReason.ProtocolError, sink.Reason);
        }

        [Fact]
        public void WrongPacketTypeForMode_IsProtocolError()
        {
            //RLE_DATA in raw mode
            var ms = new MemoryStream();
            ms.Write(Proto.Rate());
            ms.Write(StreamReceiver.BuildRlePacket(1, new uint[] { 5 }));
            var sink = new RecordingSink();
            var rx = new StreamReceiver(8, sink);
            rx.Feed(ms.ToArray());
            rx.CompleteSink();
            Assert.Equal(StreamEndReason.ProtocolError, sink.Reason);

            //DATA in RLE mode
            ms = new MemoryStream();
            ms.Write(Proto.Rate());
            ms.Write(StreamReceiver.BuildDataPacket(1, Proto.CounterPayload(0, 4, 8)));
            var rs = new RunRecordingSink();
            rx = new StreamReceiver(8, StreamMode.Rle, rs);
            rx.Feed(ms.ToArray());
            rx.CompleteSink();
            Assert.Equal(StreamEndReason.ProtocolError, rs.Reason);
        }

        public static IEnumerable<object[]> RleCases()
        {
            foreach (var c in new[] { 1, 2, 4, 8, 16 })
                foreach (var chunk in new[] { 0, 1, 5, 9, 4104 })
                    yield return new object[] { c, chunk };
        }

        [Theory]
        [MemberData(nameof(RleCases))]
        public void Rle_AnyChunking_DecodesRunsExactly(int c, int chunk)
        {
            //16 channels: max record 65536 samples, the long runs are split in several records (saturation)
            var runs = Rle.Random(c * 100 + chunk, 3000, c, maxLong: 300_000);
            var data = Rle.Stream(runs, c, recordsPerPacket: 97);
            var sink = new RunRecordingSink();
            var rx = new StreamReceiver(c, StreamMode.Rle, sink);
            var rnd = new Random(chunk);
            Proto.FeedChunked(rx, data, () => chunk == 0 ? rnd.Next(1, 3000) : chunk);
            Assert.True(rx.Finished);
            rx.CompleteSink();

            Assert.Equal(StreamEndReason.HostStop, sink.Reason);
            Assert.Null(sink.Error);
            Assert.True(sink.Contiguous);
            Assert.False(sink.AdjacentSameValueInCall);
            Assert.Equal(Rle.Normalize(runs), sink.Runs);
            Assert.Equal(runs.Sum(r => r.Length), sink.Total);
        }

        [Fact]
        public void Rle_FirstRun_VirtualSampleIsRemoved()
        {
            //Sample 0 = 0: first record is over-counted by one
            var recs = new uint[] { StreamReceiver.EncodeRecord(0, 4, 1), StreamReceiver.EncodeRecord(1, 2, 1) };
            var r = Run(1, recs, total: 5);
            Assert.Equal(new[] { new StreamRun(0, 3), new StreamRun(1, 2) }, r.Runs);
            Assert.Equal(StreamEndReason.HostStop, r.Reason);

            //Sample 0 = 1: the first record is the virtual sample alone (value 0, length 1) and is dropped
            recs = new uint[] { StreamReceiver.EncodeRecord(0, 1, 1), StreamReceiver.EncodeRecord(1, 7, 1), StreamReceiver.EncodeRecord(0, 1, 1) };
            r = Run(1, recs, total: 8);
            Assert.Equal(new[] { new StreamRun(1, 7), new StreamRun(0, 1) }, r.Runs);
            Assert.Equal(StreamEndReason.HostStop, r.Reason);

            //Stop right away: only the virtual sample, 0 samples
            r = Run(4, new uint[] { StreamReceiver.EncodeRecord(0, 1, 4) }, total: 0);
            Assert.Empty(r.Runs);
            Assert.Equal(StreamEndReason.HostStop, r.Reason);
            Assert.Equal(0, r.Total);
        }

        [Fact]
        public void Rle_SaturationSplits_AreMerged_WithinAndAcrossPackets()
        {
            int c = 16; //max 65536 per record
            long max = StreamReceiver.MaxRecordLength(c);
            Assert.Equal(65536, max);
            //value 3 for 3.5 records, split over packets of 2 records
            var recs = new List<uint> { StreamReceiver.EncodeRecord(0, 1, c) }; //virtual
            recs.Add(StreamReceiver.EncodeRecord(3, max, c));
            recs.Add(StreamReceiver.EncodeRecord(3, max, c));
            recs.Add(StreamReceiver.EncodeRecord(3, max, c));
            recs.Add(StreamReceiver.EncodeRecord(3, max / 2, c));
            recs.Add(StreamReceiver.EncodeRecord(5, 1, c));
            long total = 3 * max + max / 2 + 1;

            foreach (int perPacket in new[] { 1, 2, 3, 100 })
            {
                var r = Run(c, recs.ToArray(), total, perPacket);
                Assert.Equal(new[] { new StreamRun(3, 3 * max + max / 2), new StreamRun(5, 1) }, r.Runs);
                Assert.Equal(StreamEndReason.HostStop, r.Reason);
                Assert.Equal(total, r.Total);
            }
        }

        [Fact]
        public void Rle_OneChannel_MaxRecord_Is2Pow31()
        {
            long max = StreamReceiver.MaxRecordLength(1);
            Assert.Equal(1L << 31, max);
            var recs = new[] { StreamReceiver.EncodeRecord(0, max, 1), StreamReceiver.EncodeRecord(0, max, 1), StreamReceiver.EncodeRecord(1, 1, 1) };
            var r = Run(1, recs, 2 * max - 1 + 1);
            Assert.Equal(new[] { new StreamRun(0, 2 * max - 1), new StreamRun(1, 1) }, r.Runs);
            Assert.Equal(StreamEndReason.HostStop, r.Reason);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(-1)]
        public void Rle_WrongEndSum_IsProtocolError(int delta)
        {
            var runs = Rle.Random(5, 100, 4);
            long total = runs.Sum(r => r.Length);
            var data = Rle.Stream(runs, 4, endTotal: total + delta);
            var sink = new RunRecordingSink();
            var rx = new StreamReceiver(4, StreamMode.Rle, sink);
            rx.Feed(data);
            rx.CompleteSink();
            Assert.Equal(StreamEndReason.ProtocolError, sink.Reason);
            Assert.Contains("END", sink.Error);
            Assert.Equal(Math.Min(total, total + delta), sink.Total);
        }

        [Fact]
        public void Rle_Overflow_KeepsRunsSent()
        {
            var runs = Rle.Random(6, 500, 1);
            long total = runs.Sum(r => r.Length);
            var data = Rle.Stream(runs, 1, endReason: 1);
            var sink = new RunRecordingSink();
            var rx = new StreamReceiver(1, StreamMode.Rle, sink);
            rx.Feed(data);
            rx.CompleteSink();
            Assert.Equal(StreamEndReason.Overflow, sink.Reason);
            Assert.Null(sink.Error);
            Assert.Equal(total, sink.Total);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(4)]
        [InlineData(16)]
        public void Rle_ToSampleSink_IsExpanded(int c)
        {
            var runs = Rle.Random(c, 400, c, maxLong: 5000);
            var data = Rle.Stream(runs, c, recordsPerPacket: 13);
            var sink = new RecordingSink();
            var rx = new StreamReceiver(c, StreamMode.Rle, sink);
            Proto.FeedChunked(rx, data, () => 77);
            rx.CompleteSink();
            Assert.Equal(StreamEndReason.HostStop, sink.Reason);
            Assert.True(sink.Contiguous);
            long total = runs.Sum(r => r.Length);
            Assert.Equal(total, sink.Total);
            Assert.Equal(total, sink.NextIndex);

            var expected = Rle.Expand(runs);
            int spw = 32 / c;
            var bytes = sink.Data.ToArray();
            for (long i = 0; i < total; i++)
            {
                uint w = BitConverter.ToUInt32(bytes, (int)(i / spw * 4));
                Assert.Equal(expected[i], (ushort)((w >> (int)(i % spw * c)) & ((1u << c) - 1)));
            }
        }

        [Fact]
        public void Rle_OverflowFlag_DiscardsFollowingRecords()
        {
            var ms = new MemoryStream();
            ms.Write(Proto.Rate());
            ms.Write(StreamReceiver.BuildRlePacket(1, new[] { StreamReceiver.EncodeRecord(0, 11, 1), StreamReceiver.EncodeRecord(1, 5, 1) }));
            ms.Write(StreamReceiver.BuildRlePacket(2, new[] { StreamReceiver.EncodeRecord(0, 3, 1) }, StreamReceiver.FlagOverflow));
            ms.Write(StreamReceiver.BuildEndPacket(3, 18, 1, StreamReceiver.FlagOverflow));
            var sink = new RunRecordingSink();
            var rx = new StreamReceiver(1, StreamMode.Rle, sink);
            rx.Feed(ms.ToArray());
            rx.CompleteSink();
            Assert.Equal(StreamEndReason.Overflow, sink.Reason);
            Assert.Equal(15, sink.Total);
            Assert.Equal(new[] { new StreamRun(0, 10), new StreamRun(1, 5) }, sink.Runs);
        }

        static RunRecordingSink Run(int c, uint[] records, long total, int perPacket = 1000)
        {
            var ms = new MemoryStream();
            ms.Write(Proto.Rate());
            ushort seq = 1;
            for (int i = 0; i < records.Length; i += perPacket)
                ms.Write(StreamReceiver.BuildRlePacket(seq++, records.Skip(i).Take(perPacket).ToArray()));
            ms.Write(StreamReceiver.BuildEndPacket(seq, (ulong)total, 0));
            var sink = new RunRecordingSink();
            var rx = new StreamReceiver(c, StreamMode.Rle, sink);
            Proto.FeedChunked(rx, ms.ToArray(), () => 3);
            rx.CompleteSink();
            return sink;
        }
    }
}
