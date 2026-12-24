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
        public enum Fault { None = 0, SeqGap = 1, BadMagic = 2, OldFirmware = 4, Overflow = 8 }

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
                        else
                            Send("STREAM:1\nSTREAMMAXBYTES:900000\nSTREAMMAXFREQ:8000000\nSTREAMCHANNELS:1,2,4,8,16\n");
                        break;
                    case 7:
                        if ((Faults & Fault.OldFirmware) != 0) { Send("ERR_UNKNOWN_MSG\n"); break; }
                        LastRequest = p.Skip(1).ToArray();
                        int c = p[2];
                        if (p.Length != 8 || (c != 1 && c != 2 && c != 4 && c != 8 && c != 16)) { Send("STREAM_ERROR:PARAMS\n"); break; }
                        StreamsStarted++;
                        streaming = true;
                        stopRequested = false;
                        streamer = new Thread(() => Stream(c)) { IsBackground = true };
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

            var s = new StreamSession { FirstChannel = 2, ChannelCount = 8, Frequency = 400_000, TestPattern = true };
            var (reason, total, error, checker) = RunStream(drv, s, 1500);

            Assert.Equal(new byte[] { 2, 8, 0x80, 0x1A, 0x06, 0x00, 1 }, dev.LastRequest);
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
