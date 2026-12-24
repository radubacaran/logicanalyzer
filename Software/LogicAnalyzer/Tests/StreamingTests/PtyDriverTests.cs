using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SharedDriver;

namespace StreamingTests
{
    /// <summary>
    /// Runs the real LogicAnalyzerDriver (SerialPort, reader thread, line/binary coexistence) against a fake device on a
    /// Linux pseudo-terminal that speaks the streaming protocol. Skipped on other platforms.
    /// </summary>
    public class PtyDriverTests
    {
        [Flags]
        public enum Fault { None = 0, SeqGap = 1, BadMagic = 2, OldFirmware = 4, Overflow = 8, V1Info = 16, NoRate = 32, RleKeysFirst = 64, RejectMode = 128 }

        /// <summary>Fake RP2040 firmware on the master side of a pty.</summary>
        sealed class FakeDevice : IDisposable
        {
            [DllImport("libc", SetLastError = true)] static extern int posix_openpt(int flags);
            [DllImport("libc", SetLastError = true)] static extern int grantpt(int fd);
            [DllImport("libc", SetLastError = true)] static extern int unlockpt(int fd);
            [DllImport("libc", SetLastError = true)] static extern int ptsname_r(int fd, byte[] buf, nint len);

            const int O_RDWR = 2, O_NOCTTY = 0x100;

            readonly FileStream master;
            readonly Thread reader;
            readonly object writeLock = new();
            volatile bool streaming;
            volatile bool stopRequested;
            volatile bool disposed;
            Thread? streamer;

            public string SlavePath { get; }
            public Fault Faults { get; set; }
            public int Rate = 400_000;
            public long SamplesSent;
            public int StreamsStarted;
            public byte[]? LastRequest;

            public FakeDevice()
            {
                int fd = posix_openpt(O_RDWR | O_NOCTTY);
                if (fd < 0 || grantpt(fd) != 0 || unlockpt(fd) != 0)
                    throw new IOException("pty allocation failed");
                var name = new byte[128];
                if (ptsname_r(fd, name, name.Length) != 0)
                    throw new IOException("ptsname failed");
                SlavePath = Encoding.ASCII.GetString(name, 0, Array.IndexOf(name, (byte)0));
                master = new FileStream(new SafeFileHandle(fd, true), FileAccess.ReadWrite, 1);
                reader = new Thread(ReadLoop) { IsBackground = true };
                reader.Start();
            }

            void Send(byte[] data)
            {
                lock (writeLock)
                {
                    master.Write(data);
                    master.Flush();
                }
            }

            void Send(string text) => Send(Encoding.ASCII.GetBytes(text));

            void ReadLoop()
            {
                var buf = new byte[4096];
                var msg = new List<byte>();
                try
                {
                    while (!disposed)
                    {
                        int n = master.Read(buf, 0, buf.Length);
                        if (n <= 0) { Thread.Sleep(5); continue; }

                        for (int i = 0; i < n; i++)
                        {
                            if (streaming)
                            {
                                stopRequested = true; //any byte stops the stream
                                continue;
                            }

                            msg.Add(buf[i]);
                            if (msg.Count >= 2 && msg[0] != 0x55) { msg.RemoveAt(0); continue; }
                            if (msg.Count >= 4 && msg[^2] == 0xAA && msg[^1] == 0x55)
                            {
                                var payload = Unescape(msg.Skip(2).Take(msg.Count - 4).ToList());
                                msg.Clear();
                                Handle(payload);
                            }
                        }
                    }
                }
                catch { }
            }

            static byte[] Unescape(List<byte> data)
            {
                var r = new List<byte>();
                for (int i = 0; i < data.Count; i++)
                {
                    if (data[i] == 0xF0) { r.Add((byte)(data[++i] ^ 0xF0)); }
                    else r.Add(data[i]);
                }
                return r.ToArray();
            }

            void Handle(byte[] p)
            {
                switch (p[0])
                {
                    case 0:
                        Send("LOGIC_ANALYZER_FAKE_V6_0\nFREQ:100000000\nBLASTFREQ:200000000\nBUFFER:262144\nCHANNELS:24\n");
                        break;
                    case 5:
                        Send("BLINKON\n");
                        break;
                    case 9:
                        if ((Faults & Fault.OldFirmware) != 0)
                            Send("ERR_UNKNOWN_MSG\n");
                        else if ((Faults & Fault.V1Info) != 0)
                            Send("STREAM:1\nSTREAMMAXBYTES:900000\nSTREAMMAXFREQ:8000000\nSTREAMCHANNELS:1,2,4,8,16\n");
                        else if ((Faults & Fault.RleKeysFirst) != 0)
                            Send("STREAM:1\nSTREAMMAXBYTES:900000\nSTREAMMAXFREQ:8000000\nSTREAMRLE:1\nSTREAMRLEMAXFREQ:16000000\nSTREAMCHANNELS:1,2,4,8,16\n");
                        else
                        {
                            //v2 keys after the v1 ones, sent a bit later (worst case for the host)
                            Send("STREAM:1\nSTREAMMAXBYTES:900000\nSTREAMMAXFREQ:8000000\nSTREAMCHANNELS:1,2,4,8,16\n");
                            Thread.Sleep(20);
                            Send("STREAMRLE:1\nSTREAMRLEMAXFREQ:16000000\n");
                        }
                        break;
                    case 7:
                        if ((Faults & Fault.OldFirmware) != 0) { Send("ERR_UNKNOWN_MSG\n"); break; }
                        LastRequest = p.Skip(1).ToArray();
                        int c = p[2];
                        if ((p.Length != 8 && p.Length != 9) || (c != 1 && c != 2 && c != 4 && c != 8 && c != 16)) { Send("STREAM_ERROR:PARAMS\n"); break; }
                        int freq = BinaryPrimitives.ReadInt32LittleEndian(p.AsSpan(3));
                        int source = p[7];
                        int mode = p.Length == 9 ? p[8] : 0;
                        if (mode > 1 || source > 3) { Send("STREAM_ERROR:PARAMS\n"); break; }
                        if (mode == 1 && (source == 1 || (Faults & Fault.RejectMode) != 0)) { Send("STREAM_ERROR:MODE\n"); break; }
                        if (source >= 2 && c != 1) { Send("STREAM_ERROR:PARAMS\n"); break; }
                        StreamsStarted++;
                        streaming = true;
                        stopRequested = false;
                        streamer = mode == 1
                            ? new Thread(() => StreamRle(source, freq)) { IsBackground = true }
                            : new Thread(() => Stream(c)) { IsBackground = true };
                        streamer.Start();
                        break;
                    default:
                        Send("ERR_UNKNOWN_MSG\n");
                        break;
                }
            }

            void Stream(int c)
            {
                int spw = 32 / c;
                uint mask = (1u << c) - 1;
                ushort seq = 0;
                long sample = 0;
                var rnd = new Random(42);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var pending = new MemoryStream();
                pending.Write(Encoding.ASCII.GetBytes("STREAM_STARTED\n"));
                if ((Faults & Fault.NoRate) == 0)
                    pending.Write(StreamReceiver.BuildRatePacket(200_000_000, (uint)(200_000_000 / Rate), seq++));
                int packets = 0;

                while (!stopRequested && !disposed)
                {
                    long target = (long)(sw.Elapsed.TotalSeconds * Rate);
                    while (sample + 1024L * spw <= target)
                    {
                        var payload = new byte[4096];
                        for (int w = 0; w < 1024; w++)
                        {
                            uint word = 0;
                            for (int s = 0; s < spw; s++)
                                word |= ((uint)(sample + w * spw + s) & mask) << (s * c);
                            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(w * 4), word);
                        }
                        packets++;
                        if ((Faults & Fault.SeqGap) != 0 && packets == 20) seq++;
                        var pkt = StreamReceiver.BuildDataPacket(seq++, payload);
                        if ((Faults & Fault.BadMagic) != 0 && packets == 20) pkt[1] = 0x00;
                        pending.Write(pkt);
                        sample += 1024L * spw;
                    }

                    if ((Faults & Fault.Overflow) != 0 && packets >= 30)
                        break;

                    //Ship in random pieces, like USB
                    var bytes = pending.ToArray();
                    pending.SetLength(0);
                    int pos = 0;
                    while (pos < bytes.Length)
                    {
                        int n = Math.Min(bytes.Length - pos, 1 + rnd.Next(3000));
                        Send(bytes.AsSpan(pos, n).ToArray());
                        pos += n;
                    }
                    Thread.Sleep(2);
                }

                bool overflow = (Faults & Fault.Overflow) != 0;
                pending.Write(StreamReceiver.BuildEndPacket(seq++, (ulong)sample, overflow ? (byte)1 : (byte)0, overflow ? StreamReceiver.FlagOverflow : (byte)0));
                SamplesSent = sample;
                //Back in command mode before END goes out: the host may send a command as soon as it sees END
                streaming = false;
                Send(pending.ToArray());
            }

            public uint CyclesPerSample;
            public long RecordsSent;

            /// <summary>RLE stream of a 1-bit pattern: 2 sparse, 3 dense, 0 slow square wave (half period 5000 samples).</summary>
            void StreamRle(int source, int freq)
            {
                ushort seq = 0;
                var rnd = new Random(7);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var pending = new MemoryStream();
                pending.Write(Encoding.ASCII.GetBytes("STREAM_STARTED\n"));
                CyclesPerSample = (uint)Math.Max(1, Math.Round(200_000_000.0 / freq));
                double rate = 200_000_000.0 / CyclesPerSample;
                pending.Write(StreamReceiver.BuildRatePacket(200_000_000, CyclesPerSample, seq++));

                long k = 0, runStart = 0;
                long RunLen(long i) => source == 2 ? (i % 64) + 1 : source == 3 ? 1 : 5000;
                var records = new List<uint>();
                bool first = true;
                long covered = 0;
                int packets = 0;

                void Add(uint value, long len)
                {
                    if (first)
                    {
                        first = false;
                        if (value != 0) records.Add(StreamReceiver.EncodeRecord(0, 1, 1));
                        else len++;
                    }
                    records.Add(StreamReceiver.EncodeRecord(value, len, 1));
                }

                void Flush()
                {
                    for (int i = 0; i < records.Count; i += 1024)
                    {
                        var chunk = records.Skip(i).Take(1024).ToArray();
                        packets++;
                        var pkt = StreamReceiver.BuildRlePacket(seq++, chunk);
                        pending.Write(pkt);
                        RecordsSent += chunk.Length;
                    }
                    records.Clear();
                }

                bool overflow = false;
                while (!stopRequested && !disposed)
                {
                    long target = (long)(sw.Elapsed.TotalSeconds * rate);
                    while (runStart + RunLen(k) <= target)
                    {
                        long len = RunLen(k);
                        Add((uint)(k & 1), len);
                        covered += len;
                        runStart += len;
                        k++;
                    }
                    Flush();
                    if ((Faults & Fault.Overflow) != 0 && packets >= 30) { overflow = true; break; }

                    var bytes = pending.ToArray();
                    pending.SetLength(0);
                    int pos = 0;
                    while (pos < bytes.Length)
                    {
                        int n = Math.Min(bytes.Length - pos, 1 + rnd.Next(3000));
                        Send(bytes.AsSpan(pos, n).ToArray());
                        pos += n;
                    }
                    Thread.Sleep(2);
                }

                if (!overflow)
                {
                    long target = Math.Max(runStart, (long)(sw.Elapsed.TotalSeconds * rate));
                    long len = Math.Min(target - runStart, RunLen(k) - 1);
                    if (len > 0 || first)
                    {
                        Add((uint)(k & 1), len);
                        covered += len;
                    }
                    Flush();
                }
                pending.Write(StreamReceiver.BuildEndPacket(seq++, (ulong)covered, overflow ? (byte)1 : (byte)0, overflow ? StreamReceiver.FlagOverflow : (byte)0));
                SamplesSent = covered;
                streaming = false;
                Send(pending.ToArray());
            }

            public void Dispose()
            {
                disposed = true;
                stopRequested = true;
                streamer?.Join(1000);
                try { master.Dispose(); } catch { }
            }
        }

        static bool IsLinux => RuntimeInformation.IsOSPlatform(OSPlatform.Linux);

        static (StreamEndReason reason, long total, string? error, CounterPatternChecker checker) RunStream(LogicAnalyzerDriver drv, StreamSession s, int runMs, bool stop = true)
        {
            var sink = new RecordingSink();
            var checker = new CounterPatternChecker(s.ChannelCount);
            var checking = new CheckingSink(sink, checker);
            Assert.Equal(StreamError.None, drv.StartStream(s, checking));
            Assert.True(drv.IsStreaming);
            Assert.True(drv.IsCapturing);
            Thread.Sleep(runMs);
            if (stop)
                drv.StopStream();
            Assert.True(sink.Done.Wait(15000), "stream did not complete");
            Assert.Equal(1, sink.CompletedCalls);
            Assert.False(drv.IsStreaming);
            return (sink.Reason, sink.Total, sink.Error, checker);
        }

        class CheckingSink : IStreamSink
        {
            readonly RecordingSink inner; readonly CounterPatternChecker checker;
            public CheckingSink(RecordingSink i, CounterPatternChecker c) { inner = i; checker = c; }
            public void OnSamples(ReadOnlySpan<byte> p, long f, int n) { checker.Check(p, f, n); inner.NextIndex = f + n; }
            public void OnCompleted(StreamEndReason r, long t, string? e) => inner.OnCompleted(r, t, e);
        }

        [Fact]
        public void RealDriver_OverPty_StreamsStopsAndCommandPathStillWorks()
        {
            if (!IsLinux) return;

            using var dev = new FakeDevice();
            using var drv = new LogicAnalyzerDriver(dev.SlavePath);
            Assert.EndsWith("V6_0", drv.DeviceVersion);

            var info = drv.GetStreamInfo();
            Assert.True(info.Supported);
            Assert.Equal(900000, info.MaxBytesPerSecond);
            Assert.Equal(8000000, info.MaxFrequency);
            Assert.Equal(new[] { 1, 2, 4, 8, 16 }, info.ChannelCounts);
            Assert.True(info.RleSupported);
            Assert.Equal(16_000_000, info.RleMaxFrequency);

            var s = new StreamSession { FirstChannel = 2, ChannelCount = 8, Frequency = 400_000, TestPattern = true };
            var (reason, total, error, checker) = RunStream(drv, s, 1500);

            Assert.Equal(new byte[] { 2, 8, 0x80, 0x1A, 0x06, 0x00, 1, 0 }, dev.LastRequest);
            Assert.Equal(new StreamRate(200_000_000, 500), drv.LastStreamRate);
            Assert.Equal(StreamEndReason.HostStop, reason);
            Assert.Null(error);
            Assert.Equal(dev.SamplesSent, total);
            Assert.True(total > 300_000, $"total {total}");
            Assert.Equal(0, checker.ErrorCount);
            Assert.Equal(total, checker.CheckedSamples);

            //Text command path is clean after the stream
            Assert.True(drv.Blink());

            //And a second stream works
            var second = RunStream(drv, new StreamSession { FirstChannel = 0, ChannelCount = 16, Frequency = 50_000 }, 500);
            Assert.Equal(StreamEndReason.HostStop, second.reason);
            Assert.Equal(0, second.checker.ErrorCount);
            Assert.Equal(2, dev.StreamsStarted);
        }

        [Theory]
        [InlineData(Fault.SeqGap, StreamEndReason.SequenceError)]
        [InlineData(Fault.BadMagic, StreamEndReason.ProtocolError)]
        public void RealDriver_OverPty_CorruptStream_EndsWithError_AndRecovers(Fault fault, StreamEndReason expected)
        {
            if (!IsLinux) return;

            using var dev = new FakeDevice { Faults = fault };
            using var drv = new LogicAnalyzerDriver(dev.SlavePath);

            var (reason, total, error, checker) = RunStream(drv, new StreamSession { ChannelCount = 4, Frequency = 400_000, TestPattern = true }, 0, stop: false);
            Assert.Equal(expected, reason);
            Assert.NotNull(error);
            Assert.Equal(19L * 1024 * 8, total); //everything before packet 20 is kept
            Assert.Equal(0, checker.ErrorCount);

            //The driver stopped the device and drained the line: commands work again
            dev.Faults = Fault.None;
            Assert.True(drv.Blink());
        }

        [Fact]
        public void RealDriver_OverPty_DeviceOverflow_Reported()
        {
            if (!IsLinux) return;

            using var dev = new FakeDevice { Faults = Fault.Overflow };
            using var drv = new LogicAnalyzerDriver(dev.SlavePath);
            var (reason, total, _, checker) = RunStream(drv, new StreamSession { ChannelCount = 8, Frequency = 400_000, TestPattern = true }, 0, stop: false);
            Assert.Equal(StreamEndReason.Overflow, reason);
            Assert.True(total >= 30L * 1024 * 4);
            Assert.Equal(0, checker.ErrorCount);
            Assert.True(drv.Blink());
        }

        [Fact]
        public void RealDriver_OverPty_OldFirmware_IsUnsupported()
        {
            if (!IsLinux) return;

            using var dev = new FakeDevice { Faults = Fault.OldFirmware };
            using var drv = new LogicAnalyzerDriver(dev.SlavePath);
            Assert.False(drv.GetStreamInfo().Supported);
            Assert.Equal(StreamError.NotSupported, drv.StartStream(new StreamSession { ChannelCount = 8, Frequency = 1000 }, new RecordingSink()));
            Assert.True(drv.Blink());
        }

        static (IStreamCaptureStore store, StreamPatternChecker? checker) RunRle(LogicAnalyzerDriver drv, StreamSession s, int runMs, bool stop = true)
        {
            var store = StreamStoreFactory.Create(s);
            var checker = StreamPatternChecker.Create(s);
            var done = new ManualResetEventSlim();
            store.Completed += (o, e) => done.Set();
            Assert.Equal(StreamError.None, drv.StartStream(s, new StreamCheckingSink(store, checker)));
            Thread.Sleep(runMs);
            if (stop)
                drv.StopStream();
            Assert.True(done.Wait(15000), "stream did not complete");
            Assert.False(drv.IsStreaming);
            return (store, checker);
        }

        [Theory]
        [InlineData(StreamSource.Sparse, 2_000_000)]
        [InlineData(StreamSource.Dense, 100_000)]
        public void RealDriver_OverPty_RleTestPatterns_CheckedExactly(StreamSource source, int freq)
        {
            if (!IsLinux) return;

            using var dev = new FakeDevice();
            using var drv = new LogicAnalyzerDriver(dev.SlavePath);
            var s = new StreamSession { FirstChannel = 0, ChannelCount = 1, Frequency = freq, Source = source, Mode = StreamMode.Rle };
            var (store, checker) = RunRle(drv, s, 1000);
            using var _ = store;

            Assert.Equal(new byte[] { 0, 1, (byte)freq, (byte)(freq >> 8), (byte)(freq >> 16), 0, (byte)source, 1 }, dev.LastRequest);
            Assert.Equal(StreamEndReason.HostStop, store.EndReason);
            Assert.Null(store.EndError);
            Assert.Equal(new StreamRate(200_000_000, dev.CyclesPerSample), store.Rate);
            Assert.Equal(dev.SamplesSent, store.SampleCount);
            Assert.True(store.SampleCount > freq / 2, $"samples {store.SampleCount}");
            Assert.Equal(0, checker!.ErrorCount);
            Assert.Equal(store.SampleCount, checker.CheckedSamples);
            Assert.InRange(store.RecordCount, dev.RecordsSent - 1, dev.RecordsSent); //the virtual-sample record may be dropped
            Assert.True(drv.Blink());
        }

        [Fact]
        public void RealDriver_OverPty_RleOverflow_Reported()
        {
            if (!IsLinux) return;

            using var dev = new FakeDevice { Faults = Fault.Overflow };
            using var drv = new LogicAnalyzerDriver(dev.SlavePath);
            var (store, checker) = RunRle(drv, new StreamSession { ChannelCount = 1, Frequency = 1_000_000, Source = StreamSource.Dense, Mode = StreamMode.Rle }, 0, stop: false);
            using var _ = store;
            Assert.Equal(StreamEndReason.Overflow, store.EndReason);
            Assert.Equal(dev.SamplesSent, store.SampleCount);
            Assert.Equal(0, checker!.ErrorCount);
            Assert.True(drv.Blink());
        }

        [Fact]
        public void RealDriver_OverPty_MissingRate_IsProtocolError_AndRecovers()
        {
            if (!IsLinux) return;

            using var dev = new FakeDevice { Faults = Fault.NoRate };
            using var drv = new LogicAnalyzerDriver(dev.SlavePath);
            var (reason, total, error, _) = RunStream(drv, new StreamSession { ChannelCount = 8, Frequency = 400_000, TestPattern = true }, 0, stop: false);
            Assert.Equal(StreamEndReason.ProtocolError, reason);
            Assert.Contains("RATE", error);
            Assert.Equal(0, total);
            dev.Faults = Fault.None;
            Assert.True(drv.Blink());
        }

        [Theory]
        [InlineData(Fault.V1Info, false)]
        [InlineData(Fault.RleKeysFirst, true)]
        [InlineData(Fault.None, true)]
        public void RealDriver_OverPty_StreamInfo_V1AndV2Keys(Fault fault, bool rle)
        {
            if (!IsLinux) return;

            using var dev = new FakeDevice { Faults = fault };
            using var drv = new LogicAnalyzerDriver(dev.SlavePath);
            var info = drv.GetStreamInfo();
            Assert.True(info.Supported);
            Assert.Equal(rle, info.RleSupported);
            Assert.Equal(rle ? 16_000_000 : 0, info.RleMaxFrequency);
            Assert.Equal(rle ? 16_000_000 : 0, info.GetMaxFrequency(16, StreamMode.Rle));
            //No leftover lines in the command channel
            Assert.True(drv.Blink());
            Assert.True(drv.Blink());
            if (!rle)
                Assert.Equal(StreamError.BadMode, drv.StartStream(new StreamSession { ChannelCount = 1, Frequency = 1000, Mode = StreamMode.Rle }, new RunRecordingSink()));
        }

        [Fact]
        public void RealDriver_OverPty_ModeRejected_IsBadMode()
        {
            if (!IsLinux) return;

            using var dev = new FakeDevice { Faults = Fault.RejectMode };
            using var drv = new LogicAnalyzerDriver(dev.SlavePath);
            Assert.Equal(StreamError.BadMode, drv.StartStream(new StreamSession { ChannelCount = 8, Frequency = 1000, Mode = StreamMode.Rle }, new RunRecordingSink()));
            //Host-side: counter source is raw only, sparse needs one channel
            Assert.Equal(StreamError.BadParams, drv.StartStream(new StreamSession { ChannelCount = 1, Frequency = 1000, Source = StreamSource.Counter, Mode = StreamMode.Rle }, new RunRecordingSink()));
            Assert.Equal(StreamError.BadParams, drv.StartStream(new StreamSession { ChannelCount = 4, Frequency = 1000, Source = StreamSource.Sparse }, new RunRecordingSink()));
            Assert.True(drv.Blink());
        }

        [Fact]
        public void RealDriver_OverPty_DisposeWhileStreaming_CompletesSink()
        {
            if (!IsLinux) return;

            using var dev = new FakeDevice();
            var drv = new LogicAnalyzerDriver(dev.SlavePath);
            var sink = new RecordingSink();
            Assert.Equal(StreamError.None, drv.StartStream(new StreamSession { ChannelCount = 8, Frequency = 200_000, TestPattern = true }, sink));
            Thread.Sleep(300);
            drv.Dispose();
            Assert.True(sink.Done.Wait(10000));
            Assert.Equal(1, sink.CompletedCalls);
        }
    }
}
