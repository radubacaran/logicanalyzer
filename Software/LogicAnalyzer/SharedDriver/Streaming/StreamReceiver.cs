using System;
using System.Buffers.Binary;

namespace SharedDriver
{
    /// <summary>
    /// Incremental parser for the device → host streaming packets (docs/STREAMING_PROTOCOL.md).
    /// Feed it raw bytes in any chunking (packets may be split across reads, several packets per read).
    /// It validates every header, checks sequence continuity, forwards packed DATA payloads to the sink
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
        public const byte FlagOverflow = 0x01;
        public const int HeaderSize = 8;
        public const int MaxDataPayload = 4096;
        public const int EndPayloadSize = 12;

        readonly IStreamSink sink;
        readonly int channelCount;
        readonly int samplesPerWord;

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
        public bool OverflowFlagSeen { get; private set; }
        public long PacketCount { get; private set; }
        public long BytesReceived { get; private set; }
        public long DiscardedPayloadBytes { get; private set; }
        /// <summary>Bytes received after the stream finished (ignored).</summary>
        public long TrailingBytes { get; private set; }

        public StreamReceiver(int ChannelCount, IStreamSink Sink)
        {
            if (!StreamSession.IsValidChannelCount(ChannelCount))
                throw new ArgumentOutOfRangeException(nameof(ChannelCount));

            channelCount = ChannelCount;
            samplesPerWord = 32 / ChannelCount;
            sink = Sink ?? throw new ArgumentNullException(nameof(Sink));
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

            if (type == TypeData)
            {
                if ((len & 3) != 0 || len > MaxDataPayload)
                {
                    Fail(StreamEndReason.ProtocolError, $"Bad DATA payload length {len} after {PacketCount} packets");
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

            if (type == TypeData)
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

                if (DeviceTotalSamples < DeliveredSamples)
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
