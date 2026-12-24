using System.Diagnostics;

namespace SharedDriver
{
    /// <summary>
    /// Software device that only supports continuous streaming. It generates samples at the requested rate,
    /// packs them in the exact device protocol (DATA/END packets with seq numbers), splits the byte stream in
    /// random sized chunks like USB reads would, and runs them through the same StreamReceiver used by the
    /// real driver. Used to test the UI/CLI without hardware. Implements the v2 protocol: RATE packet first
    /// (integer cycles per sample), raw and RLE modes, sources pins/counter/sparse/dense.
    /// Source counter streams value = sample index truncated to channelCount bits; pins a signal-like pattern of square
    /// waves (raw: periods of a few samples, RLE: see RlePinsValue).
    /// </summary>
    public class StreamEmulatorDriver : AnalyzerDriverBase
    {
        public override string? DeviceVersion { get { return "STREAM_EMULATOR"; } }
        public override int MaxFrequency { get { return 100000000; } }
        public override int ChannelCount { get { return 24; } }
        public override int BufferSize { get { return 262144; } }
        public override int BlastFrequency { get { return 0; } }
        public override AnalyzerDriverType DriverType { get { return AnalyzerDriverType.Emulated; } }
        public override bool IsNetwork { get { return false; } }
        public override bool IsCapturing { get { return streaming; } }
        public override bool IsStreaming { get { return streaming; } }

        public override event EventHandler<CaptureEventArgs>? CaptureCompleted { add { } remove { } }

        /// <summary>Reported STREAMMAXBYTES.</summary>
        public int EmulatedMaxBytesPerSecond { get; set; } = 1000000;
        /// <summary>Reported STREAMMAXFREQ.</summary>
        public int EmulatedMaxFrequency { get; set; } = 100000000;
        /// <summary>Reported STREAMRLEMAXFREQ (0 = RLE unsupported).</summary>
        public int EmulatedRleMaxFrequency { get; set; } = 16000000;
        /// <summary>System clock reported in the RATE packet; the actual rate is EmulatedSysClockHz / round(EmulatedSysClockHz / frequency).</summary>
        public uint EmulatedSysClockHz { get; set; } = 200000000;
        /// <summary>If set, the emulator signals a device ring overflow after this many seconds.</summary>
        public double? OverflowAfterSeconds { get; set; }

        volatile bool streaming;
        volatile bool stopRequested;
        Thread? thread;

        public override CaptureError StartCapture(CaptureSession Session, Action<CaptureEventArgs>? CaptureCompletedHandler = null)
        {
            return CaptureError.HardwareError;
        }

        public override bool StopCapture()
        {
            return false;
        }

        public override bool EnterBootloader()
        {
            return false;
        }

        public override StreamInfo GetStreamInfo()
        {
            return new StreamInfo
            {
                Supported = true,
                MaxBytesPerSecond = EmulatedMaxBytesPerSecond,
                MaxFrequency = EmulatedMaxFrequency,
                ChannelCounts = new[] { 1, 2, 4, 8, 16 },
                RleSupported = EmulatedRleMaxFrequency > 0,
                RleMaxFrequency = EmulatedRleMaxFrequency
            };
        }

        public override StreamError StartStream(StreamSession Session, IStreamSink Sink)
        {
            if (Sink == null)
                throw new ArgumentNullException(nameof(Sink));

            if (streaming)
                return StreamError.Busy;

            var validation = ValidateStreamSession(Session, GetStreamInfo());
            if (validation != StreamError.None)
                return validation;

            streaming = true;
            stopRequested = false;

            var session = Session.Clone();
            var receiver = new StreamReceiver(session.ChannelCount, session.Mode, Sink);

            thread = new Thread(() => Generate(session, receiver)) { IsBackground = true, Name = "Stream emulator" };
            thread.Start();

            return StreamError.None;
        }

        public override bool StopStream()
        {
            if (!streaming)
                return false;

            stopRequested = true;
            return true;
        }

        /// <summary>Sample value of the emulated signal at a given index (bit k = channel FirstChannel + k).</summary>
        public static uint PatternValue(long index, int channelCount, bool testPattern)
        {
            uint mask = (1u << channelCount) - 1;

            if (testPattern)
                return (uint)index & mask;

            //Square waves with unrelated periods, plus bursts on the upper channels
            uint v = 0;
            for (int k = 0; k < channelCount; k++)
            {
                long period = 2 + k * 3;
                uint bit = (uint)((index / period) & 1);
                if (k >= 4 && ((index >> (8 + k)) & 1) == 1)
                    bit = 0;
                v |= bit << k;
            }
            return v;
        }

        /// <summary>
        /// Input-pin signal used in RLE mode (the raw-mode pattern changes every few samples, far too dense for RLE):
        /// channel k is a square wave with a half period of 997·(k+1)+3 samples.
        /// </summary>
        public static uint RlePinsValue(long index, int channelCount)
        {
            uint v = 0;
            for (int k = 0; k < channelCount; k++)
                v |= (uint)((index / RlePinsHalfPeriod(k)) & 1) << k;
            return v;
        }

        static long RlePinsHalfPeriod(int k) => 997L * (k + 1) + 3;

        /// <summary>
        /// Run generator for the emulated sources: the current run is [Start, End) with Value.
        /// Sparse: run k is (k mod 64)+1 samples, level alternates (starts low). Dense: toggles every sample (starts low).
        /// Counter: value = index. Pins: raw pattern (raw mode) or RlePinsValue (RLE mode).
        /// </summary>
        internal sealed class RunSource
        {
            readonly StreamSource source;
            readonly int channelCount;
            readonly bool rlePins;
            readonly uint mask;
            long k;
            public long Start;
            public long End;
            public uint Value;

            public RunSource(StreamSource Source, int ChannelCount, StreamMode Mode)
            {
                source = Source;
                channelCount = ChannelCount;
                rlePins = Mode == StreamMode.Rle;
                mask = (1u << ChannelCount) - 1;
                Start = 0;
                Compute();
            }

            uint ValueAt(long i) => source switch
            {
                StreamSource.Counter => (uint)i & mask,
                _ => rlePins ? RlePinsValue(i, channelCount) : PatternValue(i, channelCount, false)
            };

            void Compute()
            {
                switch (source)
                {
                    case StreamSource.Sparse:
                        Value = (uint)(k & 1);
                        End = Start + (k % 64) + 1;
                        break;
                    case StreamSource.Dense:
                        Value = (uint)(k & 1);
                        End = Start + 1;
                        break;
                    case StreamSource.Pins when rlePins:
                        {
                            Value = RlePinsValue(Start, channelCount);
                            long next = long.MaxValue;
                            for (int ch = 0; ch < channelCount; ch++)
                            {
                                long hp = RlePinsHalfPeriod(ch);
                                next = Math.Min(next, (Start / hp + 1) * hp);
                            }
                            End = next;
                            break;
                        }
                    default:
                        {
                            Value = ValueAt(Start);
                            long e = Start + 1;
                            while (ValueAt(e) == Value) e++;
                            End = e;
                            break;
                        }
                }
            }

            public void Next()
            {
                Start = End;
                k++;
                Compute();
            }
        }

        /// <summary>Emulated device ring (records) for the RLE overflow model.</summary>
        public int EmulatedRingRecords { get; set; } = 16384;

        void Generate(StreamSession session, StreamReceiver receiver)
        {
            var rate = StreamRate.Nearest(EmulatedSysClockHz, session.Frequency);
            ushort seq = 0;
            var random = new Random(1234);

            void Deliver(byte[] buf, int len)
            {
                int pos = 0;
                while (pos < len && !receiver.Finished)
                {
                    int chunk = Math.Min(len - pos, 1 + random.Next(64 * 1024));
                    receiver.Feed(buf.AsSpan(pos, chunk));
                    pos += chunk;
                }
            }

            try
            {
                var ratePkt = StreamReceiver.BuildRatePacket(rate.SysClockHz, rate.CyclesPerSample, seq++);
                Deliver(ratePkt, ratePkt.Length);

                if (session.Mode == StreamMode.Rle)
                    GenerateRle(session, receiver, rate, ref seq, Deliver);
                else
                    GenerateRaw(session, receiver, rate, ref seq, Deliver);
            }
            catch (Exception ex)
            {
                receiver.Fail(StreamEndReason.HostError, ex.Message);
            }
            finally
            {
                streaming = false;
                stopRequested = false;
                try { receiver.CompleteSink(); } catch { }
            }
        }

        delegate void DeliverFn(byte[] buffer, int length);

        void GenerateRaw(StreamSession session, StreamReceiver receiver, StreamRate rate, ref ushort seq, DeliverFn deliver)
        {
            int c = session.ChannelCount;
            int spw = 32 / c;
            uint mask = (1u << c) - 1;
            long generated = 0;
            var sw = Stopwatch.StartNew();

            const int MaxWordsPerPacket = StreamReceiver.MaxDataPayload / 4;
            const int MaxBatchBytes = 4 << 20;
            byte[] batch = new byte[MaxBatchBytes + StreamReceiver.HeaderSize * 1100];
            byte[] payload = new byte[StreamReceiver.MaxDataPayload];

            //Precomputed signal-like pattern table (repeats), counter computed directly, test patterns from runs
            uint[]? table = null;
            int tableLen = 0;
            RunSource? runs = null;
            if (session.Source == StreamSource.Pins)
            {
                tableLen = 1 << 16;
                table = new uint[tableLen];
                for (int i = 0; i < tableLen; i++)
                    table[i] = PatternValue(i, c, false);
            }
            else if (session.Source != StreamSource.Counter)
                runs = new RunSource(session.Source, c, StreamMode.Raw);

            while (!receiver.Finished)
            {
                bool stop = stopRequested;
                double elapsed = sw.Elapsed.TotalSeconds;
                bool overflow = OverflowAfterSeconds.HasValue && elapsed >= OverflowAfterSeconds.Value;

                long target = (long)(elapsed * rate.Hz);
                target -= target % spw;

                int batchLen = 0;

                while (!overflow && generated + spw <= target && batchLen < MaxBatchBytes)
                {
                    int words = (int)Math.Min(MaxWordsPerPacket, (target - generated) / spw);

                    for (int w = 0; w < words; w++)
                    {
                        uint word = 0;
                        long idx = generated + (long)w * spw;
                        for (int s = 0; s < spw; s++)
                        {
                            uint v;
                            if (table != null)
                                v = table[(idx + s) & (tableLen - 1)];
                            else if (runs != null)
                            {
                                while (runs.End <= idx + s)
                                    runs.Next();
                                v = runs.Value;
                            }
                            else
                                v = (uint)(idx + s) & mask;
                            word |= v << (s * c);
                        }
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(w * 4), word);
                    }

                    StreamReceiver.WriteHeader(batch.AsSpan(batchLen), StreamReceiver.TypeData, 0, seq++, words * 4);
                    batchLen += StreamReceiver.HeaderSize;
                    payload.AsSpan(0, words * 4).CopyTo(batch.AsSpan(batchLen));
                    batchLen += words * 4;
                    generated += (long)words * spw;
                }

                bool end = stop || overflow;
                if (end)
                {
                    var endPkt = StreamReceiver.BuildEndPacket(seq++, (ulong)generated, overflow ? (byte)1 : (byte)0, overflow ? StreamReceiver.FlagOverflow : (byte)0);
                    endPkt.CopyTo(batch.AsSpan(batchLen));
                    batchLen += endPkt.Length;
                }

                deliver(batch, batchLen);

                if (end || receiver.Finished)
                    break;

                Thread.Sleep(5);
            }
        }

        /// <summary>
        /// RLE: one record per run, emitted when the run ends (value change or record saturation), the first record
        /// over-counted by the virtual sample (value 0) before sample 0, the open run flushed on stop.
        /// Overflow model: records enter a ring of EmulatedRingRecords drained at MaxBytesPerSecond/4 records/s;
        /// when it fills, the stream ends with END reason 1 (the records sent before are valid). The ring is drained in
        /// signal time (the sample at which each record is emitted), like on the device, not in host time: a stalled
        /// generator thread catching up must not look like an overflow.
        /// </summary>
        void GenerateRle(StreamSession session, StreamReceiver receiver, StreamRate rate, ref ushort seq, DeliverFn deliver)
        {
            int c = session.ChannelCount;
            long maxLen = StreamReceiver.MaxRecordLength(c);
            var src = new RunSource(session.Source, c, StreamMode.Rle);
            var sw = Stopwatch.StartNew();
            double drain = EmulatedMaxBytesPerSecond / 4.0;
            double ring = 0;
            double emitTime = 0;       //signal time of the record being emitted
            double lastEmit = 0;
            long covered = 0;          //samples covered by the records sent (virtual sample excluded)
            bool first = true;

            const int MaxRecordsPerPacket = StreamReceiver.MaxDataPayload / 4;
            const int MaxRecordsPerLoop = 1 << 20;
            var records = new List<uint>(MaxRecordsPerPacket);
            var batch = new MemoryStream();

            void FlushPacket(ref ushort sq)
            {
                if (records.Count == 0)
                    return;
                batch.Write(StreamReceiver.BuildRlePacket(sq++, CollectionsMarshal(records)));
                records.Clear();
            }

            void AddRun(uint value, long length, ref ushort sq)
            {
                if (first)
                {
                    first = false;
                    if (value != 0)
                        AddRecord(StreamReceiver.EncodeRecord(0, 1, c), ref sq);
                    else
                        length++;
                    covered--;
                }
                covered += length;
                while (length > 0)
                {
                    long len = Math.Min(length, maxLen);
                    AddRecord(StreamReceiver.EncodeRecord(value, len, c), ref sq);
                    length -= len;
                }
            }

            void AddRecord(uint rec, ref ushort sq)
            {
                records.Add(rec);
                ring = Math.Max(0, ring - (emitTime - lastEmit) * drain) + 1;
                lastEmit = emitTime;
                if (records.Count == MaxRecordsPerPacket)
                    FlushPacket(ref sq);
            }

            while (!receiver.Finished)
            {
                bool stop = stopRequested;
                double t = sw.Elapsed.TotalSeconds;
                long target = (long)(t * rate.Hz);
                bool overflow = OverflowAfterSeconds.HasValue && t >= OverflowAfterSeconds.Value;


                int produced = 0;
                while (!overflow && produced < MaxRecordsPerLoop)
                {
                    //Saturated open run: the device emits a full record and keeps counting
                    if (src.End - src.Start > maxLen && src.Start + maxLen <= target && !first)
                    {
                        emitTime = (src.Start + maxLen) / rate.Hz;
                        AddRecord(StreamReceiver.EncodeRecord(src.Value, maxLen, c), ref seq);
                        covered += maxLen;
                        src.Start += maxLen;
                        produced++;
                        continue;
                    }
                    if (src.End > target)
                        break;
                    emitTime = src.End / rate.Hz;
                    AddRun(src.Value, src.End - src.Start, ref seq);
                    src.Next();
                    produced++;
                    if (ring > EmulatedRingRecords)
                    {
                        overflow = true;
                        break;
                    }
                }

                bool end = stop || overflow;
                if (end)
                {
                    emitTime = Math.Max(emitTime, target / rate.Hz);
                    if (!overflow && target > src.Start)
                    {
                        //Flush the open run, cut at the stop point
                        AddRun(src.Value, target - src.Start, ref seq);
                    }
                    else if (!overflow && first)
                    {
                        //Nothing sampled yet: the virtual sample alone
                        AddRun(0, 0, ref seq);
                    }
                    FlushPacket(ref seq);
                    batch.Write(StreamReceiver.BuildEndPacket(seq++, (ulong)Math.Max(0, covered), overflow ? (byte)1 : (byte)0, overflow ? StreamReceiver.FlagOverflow : (byte)0));
                }
                else
                    FlushPacket(ref seq);

                var bytes = batch.GetBuffer();
                deliver(bytes, (int)batch.Length);
                batch.SetLength(0);

                if (end || receiver.Finished)
                    break;

                Thread.Sleep(5);
            }
        }

        static ReadOnlySpan<uint> CollectionsMarshal(List<uint> list) => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list);

        public override void Dispose()
        {
            if (streaming)
            {
                StopStream();
                thread?.Join(3000);
            }
        }
    }
}
