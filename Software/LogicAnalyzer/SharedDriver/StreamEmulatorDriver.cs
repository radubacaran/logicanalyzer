using System.Diagnostics;

namespace SharedDriver
{
    /// <summary>
    /// Software device that only supports continuous streaming. It generates samples at the requested rate,
    /// packs them in the exact device protocol (DATA/END packets with seq numbers), splits the byte stream in
    /// random sized chunks like USB reads would, and runs them through the same StreamReceiver used by the
    /// real driver. Used to test the UI/CLI without hardware.
    /// TestPattern = true streams the device's counter (value = sample index truncated to channelCount bits);
    /// otherwise a signal-like pattern of square waves with different periods.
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
                ChannelCounts = new[] { 1, 2, 4, 8, 16 }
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
            var receiver = new StreamReceiver(session.ChannelCount, Sink);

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

        void Generate(StreamSession session, StreamReceiver receiver)
        {
            int c = session.ChannelCount;
            int spw = 32 / c;
            uint mask = (1u << c) - 1;
            ushort seq = 0;
            long generated = 0;
            var random = new Random(1234);
            var sw = Stopwatch.StartNew();

            const int MaxWordsPerPacket = StreamReceiver.MaxDataPayload / 4;
            const int MaxBatchBytes = 4 << 20;
            byte[] batch = new byte[MaxBatchBytes + StreamReceiver.HeaderSize * 1100];
            byte[] payload = new byte[StreamReceiver.MaxDataPayload];

            //Precomputed signal-like pattern table (repeats), counter computed directly
            uint[]? table = null;
            int tableLen = 0;
            if (!session.TestPattern)
            {
                tableLen = 1 << 16;
                table = new uint[tableLen];
                for (int i = 0; i < tableLen; i++)
                    table[i] = PatternValue(i, c, false);
            }

            try
            {
                while (!receiver.Finished)
                {
                    bool stop = stopRequested;
                    double elapsed = sw.Elapsed.TotalSeconds;
                    bool overflow = OverflowAfterSeconds.HasValue && elapsed >= OverflowAfterSeconds.Value;

                    long target = (long)(elapsed * session.Frequency);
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
                                uint v = table == null ? (uint)(idx + s) & mask : table[(idx + s) & (tableLen - 1)];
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

                    //Deliver in random sized chunks, like USB reads
                    int pos = 0;
                    while (pos < batchLen && !receiver.Finished)
                    {
                        int chunk = Math.Min(batchLen - pos, 1 + random.Next(64 * 1024));
                        receiver.Feed(batch.AsSpan(pos, chunk));
                        pos += chunk;
                    }

                    if (end || receiver.Finished)
                        break;

                    Thread.Sleep(5);
                }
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
