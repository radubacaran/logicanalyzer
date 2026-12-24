using System;
using System.Buffers.Binary;

namespace SharedDriver
{
    /// <summary>
    /// Incremental parser for the device → host streaming packets (docs/STREAMING_PROTOCOL.md, v2).
    /// Feed it raw bytes in any chunking (packets may be split across reads, several packets per read).
    /// It validates every header, checks sequence continuity, requires the RATE packet first (seq 0),
    /// forwards packed DATA payloads (raw mode) or decoded runs (RLE mode) to the sink
    /// and stops at END or at the first error. It never resyncs: corrupted data ends the stream with an error,
    /// everything delivered before the error is valid and contiguous.
    /// Not thread-safe: use from one reader thread.
    /// </summary>
    public sealed class StreamReceiver
    {
        public const byte Magic0 = 0x53; // 'S'
        public const byte Magic1 = 0x44; // 'D'
        public const byte TypeData = 1;
        public const byte TypeEnd = 2;
        public const byte TypeRleData = 3;
        public const byte TypeRate = 4;
        public const int RatePayloadSize = 8;
        public const byte FlagOverflow = 0x01;
        public const int HeaderSize = 8;
        public const int MaxDataPayload = 4096;
        public const int EndPayloadSize = 12;

        readonly IStreamSink sink;
        readonly IStreamRunSink? runSink;
        readonly int channelCount;
        readonly int samplesPerWord;
        readonly StreamMode mode;

        //RLE decoding
        readonly StreamRun[] runBuffer = new StreamRun[MaxDataPayload / 4];
        bool firstRunPending = true;
        //RLE → packed expansion for sinks that only take samples
        readonly byte[] expandBuffer = new byte[16 * 1024];
        int expandBytes;
        uint expandWord;
        int expandSlot;
        long expandFirstSample;

        readonly byte[] pending = new byte[HeaderSize + MaxDataPayload];
        int pendingLen;
        int pendingTotal;

        int lastSeq = -1;
        bool sinkCompleted;

        public bool Finished { get; private set; }
        public StreamEndReason Reason { get; private set; }
        public string? Error { get; private set; }
        /// <summary>Valid samples (after END truncation).</summary>
        public long TotalSamples { get; private set; }
        /// <summary>Samples forwarded to the sink so far.</summary>
        public long DeliveredSamples { get; private set; }
        /// <summary>totalSamples field from the END packet, -1 if no END was received.</summary>
        public long DeviceTotalSamples { get; private set; } = -1;
        /// <summary>Exact rate from the RATE packet, null until it arrives.</summary>
        public StreamRate? Rate { get; private set; }
        public StreamMode Mode => mode;
        /// <summary>RLE: records (32-bit words) received.</summary>
        public long RecordCount { get; private set; }
        /// <summary>RLE: decoded runs after merging saturation splits.</summary>
        public long RunCount { get; private set; }
        public bool OverflowFlagSeen { get; private set; }
        public long PacketCount { get; private set; }
        public long BytesReceived { get; private set; }
        public long DiscardedPayloadBytes { get; private set; }
        /// <summary>Bytes received after the stream finished (ignored).</summary>
        public long TrailingBytes { get; private set; }

        public StreamReceiver(int ChannelCount, IStreamSink Sink) : this(ChannelCount, StreamMode.Raw, Sink)
        {
        }

        public StreamReceiver(int ChannelCount, StreamMode Mode, IStreamSink Sink)
        {
            if (!StreamSession.IsValidChannelCount(ChannelCount))
                throw new ArgumentOutOfRangeException(nameof(ChannelCount));

            channelCount = ChannelCount;
            samplesPerWord = 32 / ChannelCount;
            mode = Mode;
            sink = Sink ?? throw new ArgumentNullException(nameof(Sink));
            runSink = Sink as IStreamRunSink;
        }

        /// <summary>
        /// Processes a chunk of bytes. Returns true once the stream has finished (END or error).
        /// </summary>
        public bool Feed(ReadOnlySpan<byte> data)
        {
            if (Finished)
            {
                TrailingBytes += data.Length;
                return true;
            }

            BytesReceived += data.Length;

            while (data.Length > 0 && !Finished)
            {
                if (pendingLen > 0 || data.Length < HeaderSize)
                {
                    int need = pendingLen < HeaderSize ? HeaderSize - pendingLen : pendingTotal - pendingLen;
                    int take = Math.Min(need, data.Length);
                    data.Slice(0, take).CopyTo(pending.AsSpan(pendingLen));
                    pendingLen += take;
                    data = data.Slice(take);

                    if (pendingLen == HeaderSize)
                    {
                        int len = ValidateHeader(pending);
                        if (len < 0)
                            break;
                        pendingTotal = HeaderSize + len;
                    }

                    if (pendingLen >= HeaderSize && pendingLen == pendingTotal)
                    {
                        pendingLen = 0;
                        ProcessPacket(pending.AsSpan(0, pendingTotal));
                    }

                    continue;
                }

                int payloadLen = ValidateHeader(data);
                if (payloadLen < 0)
                    break;

                int total = HeaderSize + payloadLen;

                if (data.Length >= total)
                {
                    ProcessPacket(data.Slice(0, total));
                    data = data.Slice(total);
                }
                else
                {
                    data.CopyTo(pending);
                    pendingLen = data.Length;
                    pendingTotal = total;
                    data = ReadOnlySpan<byte>.Empty;
                }
            }

            if (Finished && data.Length > 0)
                TrailingBytes += data.Length;

            return Finished;
        }

        /// <summary>
        /// Ends the stream because of a host-side condition (disconnect, timeout...). No effect if already finished.
        /// </summary>
        public void Fail(StreamEndReason Reason, string? Error)
        {
            if (Finished)
                return;

            Finish(Reason, DeliveredSamples, Error);
        }

        /// <summary>
        /// Calls sink.OnCompleted once with the final result. The driver calls this after restoring its own state.
        /// </summary>
        public void CompleteSink()
        {
            if (sinkCompleted)
                return;

            if (!Finished)
                Fail(StreamEndReason.Disconnected, "Stream ended without END packet");

            sinkCompleted = true;
            if (mode == StreamMode.Rle && runSink == null)
                FlushExpansion(true);
            sink.OnCompleted(Reason, TotalSamples, Error);
        }

        /// <summary>Validates a header, returns the payload length or -1 (stream failed).</summary>
        int ValidateHeader(ReadOnlySpan<byte> header)
        {
            if (header[0] != Magic0 || header[1] != Magic1)
            {
                Fail(StreamEndReason.ProtocolError, $"Bad packet magic 0x{header[0]:X2} 0x{header[1]:X2} after {PacketCount} packets");
                return -1;
            }

            byte type = header[2];
            int len = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(6));

            if (Rate == null && type != TypeRate)
            {
                Fail(StreamEndReason.ProtocolError, $"First packet is type {type}, expected RATE (4): firmware without the v2 rate report?");
                return -1;
            }

            if (type == TypeData || type == TypeRleData)
            {
                byte expected = mode == StreamMode.Rle ? TypeRleData : TypeData;
                if (type != expected)
                {
                    Fail(StreamEndReason.ProtocolError, $"Packet type {type} in {mode} mode after {PacketCount} packets");
                    return -1;
                }
                if ((len & 3) != 0 || len > MaxDataPayload)
                {
                    Fail(StreamEndReason.ProtocolError, $"Bad {(type == TypeData ? "DATA" : "RLE_DATA")} payload length {len} after {PacketCount} packets");
                    return -1;
                }
            }
            else if (type == TypeRate)
            {
                if (Rate != null)
                {
                    Fail(StreamEndReason.ProtocolError, $"Duplicate RATE packet after {PacketCount} packets");
                    return -1;
                }
                if (len != RatePayloadSize)
                {
                    Fail(StreamEndReason.ProtocolError, $"Bad RATE payload length {len}");
                    return -1;
                }
            }
            else if (type == TypeEnd)
            {
                if (len < EndPayloadSize || len > MaxDataPayload)
                {
                    Fail(StreamEndReason.ProtocolError, $"Bad END payload length {len}");
                    return -1;
                }
            }
            else
            {
                Fail(StreamEndReason.ProtocolError, $"Unknown packet type {type} after {PacketCount} packets");
                return -1;
            }

            return len;
        }

        void ProcessPacket(ReadOnlySpan<byte> packet)
        {
            byte type = packet[2];
            byte flags = packet[3];
            int seq = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(4));
            var payload = packet.Slice(HeaderSize);

            if (type == TypeRate && seq != 0)
            {
                Fail(StreamEndReason.ProtocolError, $"RATE packet has seq {seq}, expected 0");
                return;
            }

            if (lastSeq >= 0)
            {
                int expected = (lastSeq + 1) & 0xFFFF;
                if (seq != expected)
                {
                    Fail(StreamEndReason.SequenceError, $"Sequence gap: expected packet {expected}, got {seq} (data lost on USB)");
                    return;
                }
            }

            lastSeq = seq;
            PacketCount++;

            if ((flags & FlagOverflow) != 0)
                OverflowFlagSeen = true;

            if (type == TypeRate)
            {
                var rate = new StreamRate(BinaryPrimitives.ReadUInt32LittleEndian(payload), BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(4)));
                if (!rate.IsValid)
                {
                    Fail(StreamEndReason.ProtocolError, $"Invalid RATE packet: sysClockHz {rate.SysClockHz}, cyclesPerSample {rate.CyclesPerSample}");
                    return;
                }
                Rate = rate;
                sink.OnRate(rate);
            }
            else if (type == TypeRleData)
            {
                if (OverflowFlagSeen)
                {
                    DiscardedPayloadBytes += payload.Length;
                    return;
                }

                ProcessRle(payload);
            }
            else if (type == TypeData)
            {
                //Once the device signals an overflow the data is no longer contiguous: keep only what came before.
                if (OverflowFlagSeen)
                {
                    DiscardedPayloadBytes += payload.Length;
                    return;
                }

                if (payload.Length == 0)
                    return;

                int samples = payload.Length / 4 * samplesPerWord;
                sink.OnSamples(payload, DeliveredSamples, samples);
                DeliveredSamples += samples;
            }
            else
            {
                if (mode == StreamMode.Rle && runSink == null)
                    FlushExpansion(true);

                ulong devTotal = BinaryPrimitives.ReadUInt64LittleEndian(payload);
                byte reasonByte = payload[8];
                DeviceTotalSamples = devTotal > long.MaxValue ? long.MaxValue : (long)devTotal;

                StreamEndReason reason = reasonByte switch
                {
                    0 => StreamEndReason.HostStop,
                    1 => StreamEndReason.Overflow,
                    _ => StreamEndReason.DeviceError
                };

                //An overflow flag without overflow reason still means data was lost.
                if (OverflowFlagSeen && reason == StreamEndReason.HostStop)
                    reason = StreamEndReason.Overflow;

                string? error = null;
                long valid = DeliveredSamples;

                if (mode == StreamMode.Rle)
                {
                    //RLE: sum(run lengths) - 1 must equal totalSamples exactly (the final run is flushed on stop)
                    if (DeviceTotalSamples != DeliveredSamples)
                    {
                        valid = Math.Min(DeviceTotalSamples, DeliveredSamples);
                        if (reason == StreamEndReason.HostStop)
                        {
                            reason = StreamEndReason.ProtocolError;
                            error = $"RLE run lengths sum to {DeliveredSamples} samples but END reports {DeviceTotalSamples}";
                        }
                    }
                }
                else if (DeviceTotalSamples < DeliveredSamples)
                {
                    //Last word padding is expected (less than one word), anything larger is suspicious but the data is still valid
                    valid = DeviceTotalSamples;
                    if (DeliveredSamples - DeviceTotalSamples >= samplesPerWord && !OverflowFlagSeen)
                        error = $"Device reported {DeviceTotalSamples} samples but {DeliveredSamples} were received; truncated.";
                }
                else if (DeviceTotalSamples > DeliveredSamples && !OverflowFlagSeen)
                {
                    error = $"Device reported {DeviceTotalSamples} samples but only {DeliveredSamples} were received.";
                }

                if (reasonByte > 2)
                    error = (error == null ? "" : error + " ") + $"Unknown END reason {reasonByte}.";

                Finish(reason, valid, error);
            }
        }

        /// <summary>Decodes one RLE_DATA payload into runs and forwards them.</summary>
        void ProcessRle(ReadOnlySpan<byte> payload)
        {
            int words = payload.Length / 4;
            if (words == 0)
                return;

            uint mask = (1u << channelCount) - 1;
            int n = 0;
            long added = 0;

            for (int i = 0; i < words; i++)
            {
                uint w = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(i * 4));
                uint value = w & mask;
                long length = (long)(w >> channelCount) + 1;
                RecordCount++;

                if (firstRunPending)
                {
                    //The first run includes a virtual sample before sample 0
                    firstRunPending = false;
                    length--;
                    if (length == 0)
                        continue;
                }

                if (n > 0 && runBuffer[n - 1].Value == value)
                    runBuffer[n - 1] = new StreamRun(value, runBuffer[n - 1].Length + length);
                else
                {
                    runBuffer[n++] = new StreamRun(value, length);
                    RunCount++;
                }
                added += length;
            }

            if (n == 0)
                return;

            if (runSink != null)
                runSink.OnRuns(runBuffer.AsSpan(0, n), DeliveredSamples);
            else
                Expand(runBuffer.AsSpan(0, n));

            DeliveredSamples += added;
        }

        /// <summary>Expands runs to packed words for sinks without run support. Only whole words are delivered until END.</summary>
        void Expand(ReadOnlySpan<StreamRun> runs)
        {
            int c = channelCount;
            foreach (var run in runs)
            {
                long left = run.Length;
                while (left > 0)
                {
                    //Fast path: whole words of the same value
                    if (expandSlot == 0 && left >= samplesPerWord)
                    {
                        uint full = 0;
                        for (int s = 0; s < samplesPerWord; s++)
                            full |= run.Value << (s * c);
                        while (left >= samplesPerWord)
                        {
                            BinaryPrimitives.WriteUInt32LittleEndian(expandBuffer.AsSpan(expandBytes), full);
                            expandBytes += 4;
                            left -= samplesPerWord;
                            if (expandBytes == expandBuffer.Length)
                                FlushExpansion(false);
                        }
                        continue;
                    }

                    expandWord |= run.Value << (expandSlot * c);
                    expandSlot++;
                    left--;
                    if (expandSlot == samplesPerWord)
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(expandBuffer.AsSpan(expandBytes), expandWord);
                        expandBytes += 4;
                        expandWord = 0;
                        expandSlot = 0;
                        if (expandBytes == expandBuffer.Length)
                            FlushExpansion(false);
                    }
                }
            }
            FlushExpansion(false);
        }

        void FlushExpansion(bool final)
        {
            if (final && expandSlot > 0)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(expandBuffer.AsSpan(expandBytes), expandWord);
                expandBytes += 4;
                int partial = expandSlot;
                expandSlot = 0;
                expandWord = 0;
                int fullSamples = (expandBytes / 4 - 1) * samplesPerWord + partial;
                sink.OnSamples(expandBuffer.AsSpan(0, expandBytes), expandFirstSample, fullSamples);
                expandFirstSample += fullSamples;
                expandBytes = 0;
                return;
            }

            if (expandBytes == 0)
                return;

            int samples = expandBytes / 4 * samplesPerWord;
            sink.OnSamples(expandBuffer.AsSpan(0, expandBytes), expandFirstSample, samples);
            expandFirstSample += samples;
            expandBytes = 0;
        }

        void Finish(StreamEndReason reason, long total, string? error)
        {
            Finished = true;
            Reason = reason;
            TotalSamples = total;
            Error = error;
        }

        #region Packet building helpers (emulator and tests)

        /// <summary>Builds a DATA packet in protocol format.</summary>
        public static byte[] BuildDataPacket(ushort seq, ReadOnlySpan<byte> payload, byte flags = 0)
        {
            var pkt = new byte[HeaderSize + payload.Length];
            WriteHeader(pkt, TypeData, flags, seq, payload.Length);
            payload.CopyTo(pkt.AsSpan(HeaderSize));
            return pkt;
        }

        /// <summary>Builds a RATE packet (seq 0 normally).</summary>
        public static byte[] BuildRatePacket(uint sysClockHz, uint cyclesPerSample, ushort seq = 0)
        {
            var pkt = new byte[HeaderSize + RatePayloadSize];
            WriteHeader(pkt, TypeRate, 0, seq, RatePayloadSize);
            BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(HeaderSize), sysClockHz);
            BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(HeaderSize + 4), cyclesPerSample);
            return pkt;
        }

        /// <summary>Builds an RLE_DATA packet from raw 32-bit records.</summary>
        public static byte[] BuildRlePacket(ushort seq, ReadOnlySpan<uint> records, byte flags = 0)
        {
            var pkt = new byte[HeaderSize + records.Length * 4];
            WriteHeader(pkt, TypeRleData, flags, seq, records.Length * 4);
            for (int i = 0; i < records.Length; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(HeaderSize + i * 4), records[i]);
            return pkt;
        }

        /// <summary>Encodes one RLE record (length 1 .. 2^(32-channelCount)).</summary>
        public static uint EncodeRecord(uint value, long length, int channelCount)
        {
            return (uint)((ulong)(length - 1) << channelCount) | (value & ((1u << channelCount) - 1));
        }

        /// <summary>Longest run one record can hold.</summary>
        public static long MaxRecordLength(int channelCount) => 1L << (32 - channelCount);

        /// <summary>Builds an END packet in protocol format.</summary>
        public static byte[] BuildEndPacket(ushort seq, ulong totalSamples, byte reason, byte flags = 0)
        {
            var pkt = new byte[HeaderSize + EndPayloadSize];
            WriteHeader(pkt, TypeEnd, flags, seq, EndPayloadSize);
            BinaryPrimitives.WriteUInt64LittleEndian(pkt.AsSpan(HeaderSize), totalSamples);
            pkt[HeaderSize + 8] = reason;
            return pkt;
        }

        /// <summary>Writes a packet header into dest (8 bytes).</summary>
        public static void WriteHeader(Span<byte> dest, byte type, byte flags, ushort seq, int len)
        {
            dest[0] = Magic0;
            dest[1] = Magic1;
            dest[2] = type;
            dest[3] = flags;
            BinaryPrimitives.WriteUInt16LittleEndian(dest.Slice(4), seq);
            BinaryPrimitives.WriteUInt16LittleEndian(dest.Slice(6), (ushort)len);
        }

        #endregion
    }
}
