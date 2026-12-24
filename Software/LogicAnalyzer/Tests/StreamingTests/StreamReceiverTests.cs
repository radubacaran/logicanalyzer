using SharedDriver;

namespace StreamingTests
{
    public class StreamReceiverTests
    {
        public static IEnumerable<object[]> ChannelCountsAndChunkings()
        {
            foreach (var c in new[] { 1, 2, 4, 8, 16 })
                foreach (var chunk in new[] { 0, 1, 3, 7, 8, 9, 100, 4104, 65536 })
                    yield return new object[] { c, chunk };
        }

        [Theory]
        [MemberData(nameof(ChannelCountsAndChunkings))]
        public void CounterStream_AnyChunking_DeliversContiguousCorrectSamples(int channelCount, int chunk)
        {
            var data = Proto.CounterStream(channelCount, packets: 37, wordsPerPacket: 1024);
            var sink = new RecordingSink();
            var rx = new StreamReceiver(channelCount, sink);
            var rnd = new Random(chunk);

            Proto.FeedChunked(rx, data, () => chunk == 0 ? rnd.Next(1, 5000) : chunk);

            Assert.True(rx.Finished);
            rx.CompleteSink();

            Assert.Equal(1, sink.CompletedCalls);
            Assert.Equal(StreamEndReason.HostStop, sink.Reason);
            Assert.Null(sink.Error);
            Assert.True(sink.Contiguous);
            long expectedSamples = 37L * 1024 * (32 / channelCount);
            Assert.Equal(expectedSamples, sink.Total);
            Assert.Equal(expectedSamples, rx.DeliveredSamples);

            var checker = new CounterPatternChecker(channelCount);
            checker.Check(sink.Data.ToArray(), 0, (int)expectedSamples);
            Assert.Equal(0, checker.ErrorCount);
            Assert.Equal(expectedSamples, checker.CheckedSamples);
        }

        [Fact]
        public void SequenceWraps_IsAccepted()
        {
            //RATE is seq 0, so 65540 data packets wrap the u16 sequence
            var data = Proto.CounterStream(8, packets: 65540, wordsPerPacket: 1);
            var sink = new RecordingSink();
            var rx = new StreamReceiver(8, sink);
            rx.Feed(data);
            rx.CompleteSink();
            Assert.Equal(StreamEndReason.HostStop, sink.Reason);
            Assert.Null(sink.Error);
            Assert.Equal(65540L * 4, sink.Total);
        }

        [Fact]
        public void SequenceGap_EndsStreamWithError_KeepsDataBeforeGap()
        {
            var ms = new MemoryStream();
            ms.Write(Proto.Rate());
            ms.Write(StreamReceiver.BuildDataPacket(1, Proto.CounterPayload(0, 64, 8)));
            ms.Write(StreamReceiver.BuildDataPacket(2, Proto.CounterPayload(64, 64, 8)));
            ms.Write(StreamReceiver.BuildDataPacket(4, Proto.CounterPayload(128, 64, 8))); //seq 2 lost
            ms.Write(StreamReceiver.BuildEndPacket(5, 192, 0));

            var sink = new RecordingSink();
            var rx = new StreamReceiver(8, sink);
            Proto.FeedChunked(rx, ms.ToArray(), () => 5);
            rx.CompleteSink();

            Assert.Equal(StreamEndReason.SequenceError, sink.Reason);
            Assert.Equal(128, sink.Total);
            Assert.Contains("expected packet 3", sink.Error);
            Assert.True(rx.TrailingBytes > 0);
        }

        [Fact]
        public void BadMagic_EndsStreamWithProtocolError_NoResync()
        {
            var ms = new MemoryStream();
            ms.Write(Proto.Rate());
            ms.Write(StreamReceiver.BuildDataPacket(1, Proto.CounterPayload(0, 64, 8)));
            var bad = StreamReceiver.BuildDataPacket(2, Proto.CounterPayload(64, 64, 8));
            bad[0] = 0x00;
            ms.Write(bad);
            ms.Write(StreamReceiver.BuildDataPacket(3, Proto.CounterPayload(128, 64, 8)));
            ms.Write(StreamReceiver.BuildEndPacket(4, 192, 0));

            var sink = new RecordingSink();
            var rx = new StreamReceiver(8, sink);
            rx.Feed(ms.ToArray());
            rx.CompleteSink();

            Assert.Equal(StreamEndReason.ProtocolError, sink.Reason);
            Assert.Equal(64, sink.Total);
            Assert.Contains("magic", sink.Error);
        }

        [Theory]
        [InlineData(6)]     //not a multiple of 4
        [InlineData(4100)]  //too long
        public void BadDataLength_IsProtocolError(int len)
        {
            var pkt = new byte[8 + 16];
            StreamReceiver.WriteHeader(pkt, StreamReceiver.TypeData, 0, 1, len);
            var sink = new RecordingSink();
            var rx = new StreamReceiver(4, sink);
            rx.Feed(Proto.Rate());
            rx.Feed(pkt);
            rx.CompleteSink();
            Assert.Equal(StreamEndReason.ProtocolError, sink.Reason);
            Assert.Equal(0, sink.Total);
        }

        [Fact]
        public void UnknownType_IsProtocolError()
        {
            var pkt = new byte[8];
            StreamReceiver.WriteHeader(pkt, 7, 0, 1, 0);
            var sink = new RecordingSink();
            var rx = new StreamReceiver(4, sink);
            rx.Feed(Proto.Rate());
            rx.Feed(pkt);
            rx.CompleteSink();
            Assert.Equal(StreamEndReason.ProtocolError, sink.Reason);
        }

        [Fact]
        public void EndOverflowReason_ReportsOverflow_AllDataValid()
        {
            var data = Proto.CounterStream(4, packets: 5, wordsPerPacket: 100, endReason: 1);
            var sink = new RecordingSink();
            var rx = new StreamReceiver(4, sink);
            Proto.FeedChunked(rx, data, () => 13);
            rx.CompleteSink();
            Assert.Equal(StreamEndReason.Overflow, sink.Reason);
            Assert.Equal(5 * 100 * 8, sink.Total);
            Assert.Null(sink.Error);
        }

        [Fact]
        public void OverflowFlagOnData_DiscardsNonContiguousData()
        {
            var ms = new MemoryStream();
            ms.Write(Proto.Rate());
            ms.Write(StreamReceiver.BuildDataPacket(1, Proto.CounterPayload(0, 64, 8)));
            ms.Write(StreamReceiver.BuildDataPacket(2, Proto.CounterPayload(1000, 64, 8), StreamReceiver.FlagOverflow));
            ms.Write(StreamReceiver.BuildEndPacket(3, 128, 1, StreamReceiver.FlagOverflow));
            var sink = new RecordingSink();
            var rx = new StreamReceiver(8, sink);
            rx.Feed(ms.ToArray());
            rx.CompleteSink();
            Assert.Equal(StreamEndReason.Overflow, sink.Reason);
            Assert.Equal(64, sink.Total);
            Assert.Equal(64, rx.DiscardedPayloadBytes);
        }

        [Fact]
        public void EndDeviceError_Reported()
        {
            var data = Proto.CounterStream(16, packets: 1, wordsPerPacket: 4, endReason: 2);
            var sink = new RecordingSink();
            var rx = new StreamReceiver(16, sink);
            rx.Feed(data);
            rx.CompleteSink();
            Assert.Equal(StreamEndReason.DeviceError, sink.Reason);
        }

        [Fact]
        public void EndTotalSmallerThanReceived_TruncatesPadding()
        {
            //1 channel: 32 samples per word; the device sampled 3 samples less than the last word holds
            var data = Proto.CounterStream(1, packets: 2, wordsPerPacket: 4, endTotal: 2 * 4 * 32 - 3);
            var sink = new RecordingSink();
            var rx = new StreamReceiver(1, sink);
            rx.Feed(data);
            rx.CompleteSink();
            Assert.Equal(StreamEndReason.HostStop, sink.Reason);
            Assert.Equal(2 * 4 * 32 - 3, sink.Total);
            Assert.Null(sink.Error);
        }

        [Fact]
        public void EndTotalLargerThanReceived_Warns()
        {
            var data = Proto.CounterStream(8, packets: 2, wordsPerPacket: 4, endTotal: 1000);
            var sink = new RecordingSink();
            var rx = new StreamReceiver(8, sink);
            rx.Feed(data);
            rx.CompleteSink();
            Assert.Equal(32, sink.Total);
            Assert.NotNull(sink.Error);
        }

        [Fact]
        public void BytesAfterEnd_AreIgnored()
        {
            var data = Proto.CounterStream(8, packets: 1, wordsPerPacket: 4);
            var sink = new RecordingSink();
            var rx = new StreamReceiver(8, sink);
            Assert.True(rx.Feed(data.Concat(new byte[] { 1, 2, 3 }).ToArray()));
            rx.CompleteSink();
            Assert.Equal(3, rx.TrailingBytes);
            Assert.Equal(StreamEndReason.HostStop, sink.Reason);
        }

        [Fact]
        public void Truncated_Stream_FailsAsDisconnected_OnComplete()
        {
            var data = Proto.CounterStream(8, packets: 3, wordsPerPacket: 4);
            var sink = new RecordingSink();
            var rx = new StreamReceiver(8, sink);
            rx.Feed(data.AsSpan(0, data.Length - 30)); //END and part of last packet missing
            Assert.False(rx.Finished);
            rx.Fail(StreamEndReason.Disconnected, "gone");
            rx.CompleteSink();
            rx.CompleteSink(); //idempotent
            Assert.Equal(1, sink.CompletedCalls);
            Assert.Equal(StreamEndReason.Disconnected, sink.Reason);
            Assert.Equal(32, sink.Total);
        }

        [Fact]
        public void EmptyDataPacket_IsAccepted()
        {
            var ms = new MemoryStream();
            ms.Write(Proto.Rate());
            ms.Write(StreamReceiver.BuildDataPacket(1, ReadOnlySpan<byte>.Empty));
            ms.Write(StreamReceiver.BuildDataPacket(2, Proto.CounterPayload(0, 8, 4)));
            ms.Write(StreamReceiver.BuildEndPacket(3, 8, 0));
            var sink = new RecordingSink();
            var rx = new StreamReceiver(4, sink);
            Proto.FeedChunked(rx, ms.ToArray(), () => 1);
            rx.CompleteSink();
            Assert.Equal(StreamEndReason.HostStop, sink.Reason);
            Assert.Equal(8, sink.Total);
        }

        [Fact]
        public void StreamRequest_IsPackedLittleEndian8Bytes()
        {
            var req = LogicAnalyzerDriver.BuildStreamRequest(new StreamSession { FirstChannel = 3, ChannelCount = 8, Frequency = 0x01020304, TestPattern = true });
            Assert.Equal(new byte[] { 3, 8, 0x04, 0x03, 0x02, 0x01, 1, 0 }, req);
            req = LogicAnalyzerDriver.BuildStreamRequest(new StreamSession { FirstChannel = 0, ChannelCount = 1, Frequency = 16_000_000, Source = StreamSource.Sparse, Mode = StreamMode.Rle });
            Assert.Equal(new byte[] { 0, 1, 0x00, 0x24, 0xF4, 0x00, 2, 1 }, req);
        }

        [Fact]
        public void CounterChecker_DetectsError_AndAcceptsNonZeroStart()
        {
            var payload = Proto.CounterPayload(0, 64, 8, counterOffset: 77);
            var checker = new CounterPatternChecker(8);
            checker.Check(payload, 0, 64);
            Assert.Equal(0, checker.ErrorCount);

            payload[10] ^= 0x01;
            checker = new CounterPatternChecker(8);
            checker.Check(payload, 0, 64);
            Assert.True(checker.ErrorCount > 0);
            Assert.Equal(10, checker.FirstErrorIndex);
        }
    }
}
