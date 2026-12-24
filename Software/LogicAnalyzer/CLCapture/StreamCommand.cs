using SharedDriver;
using System.Diagnostics;
using System.Globalization;
using System.IO.Ports;
using System.Text;

namespace CLCapture
{
    /// <summary>"stream" verb: continuous capture to disk.</summary>
    public static class StreamCommand
    {
        class CliSink : IStreamSink
        {
            public readonly StreamCaptureStore Store;
            public readonly CounterPatternChecker? Checker;
            public readonly TaskCompletionSource<bool> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public CliSink(StreamSession session)
            {
                Store = new StreamCaptureStore(session);
                if (session.TestPattern)
                    Checker = new CounterPatternChecker(session.ChannelCount);
            }

            public void OnSamples(ReadOnlySpan<byte> packedWords, long firstSampleIndex, int sampleCount)
            {
                Checker?.Check(packedWords, firstSampleIndex, sampleCount);
                Store.OnSamples(packedWords, firstSampleIndex, sampleCount);
            }

            public void OnCompleted(StreamEndReason reason, long totalSamples, string? error)
            {
                Store.OnCompleted(reason, totalSamples, error);
                Done.TrySetResult(true);
            }
        }

        public static async Task<int> Run(CLStreamOptions opts, Action<AnalyzerDriverBase?> setDriver)
        {
            if (string.IsNullOrWhiteSpace(opts.Port))
            {
                Console.WriteLine("Port not specified.");
                return -1;
            }

            bool emulator = opts.Port.Equals("emulator", StringComparison.OrdinalIgnoreCase);

            // Accept stable symlinks such as /dev/serial/by-id/... by resolving them to the real device
            if (!emulator && !OperatingSystem.IsWindows() && File.Exists(opts.Port))
            {
                var target = new FileInfo(opts.Port).ResolveLinkTarget(true);
                if (target != null)
                    opts.Port = target.FullName;
            }

            if (!emulator && !SerialPort.GetPortNames().Any(p => p.Equals(opts.Port, StringComparison.OrdinalIgnoreCase)))
            {
                Console.WriteLine("Cannot find specified serial port. Streaming only works over USB.");
                return -1;
            }

            if (!StreamSession.IsValidChannelCount(opts.ChannelCount))
            {
                Console.WriteLine("Channel count must be 1, 2, 4, 8 or 16.");
                return -1;
            }

            if (string.IsNullOrWhiteSpace(opts.OutputFile) && string.IsNullOrWhiteSpace(opts.CsvFile) && string.IsNullOrWhiteSpace(opts.VcdFile) && !opts.TestPattern)
            {
                Console.WriteLine("No output specified (use --output, --csv or --vcd, or --test-pattern for a check-only run).");
                return -1;
            }

            var session = new StreamSession
            {
                FirstChannel = opts.FirstChannel - 1,
                ChannelCount = opts.ChannelCount,
                Frequency = opts.Frequency,
                TestPattern = opts.TestPattern
            };

            AnalyzerDriverBase driver;

            Console.WriteLine($"Opening logic analyzer in {opts.Port}...");

            try
            {
                if (emulator)
                    driver = new StreamEmulatorDriver { OverflowAfterSeconds = opts.EmulatorOverflow > 0 ? opts.EmulatorOverflow : null };
                else
                    driver = new LogicAnalyzerDriver(opts.Port);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error detecting Logic Analyzer in port {opts.Port}: {ex.Message}");
                return -1;
            }

            setDriver(driver);

            try
            {
                Console.WriteLine($"Connected to device {driver.DeviceVersion}");

                var info = driver.GetStreamInfo();
                if (!info.Supported)
                {
                    Console.WriteLine("Device does not support streaming (old firmware or network connection).");
                    return -1;
                }

                Console.WriteLine($"Streaming: max {info.MaxBytesPerSecond:n0} bytes/s, max {info.MaxFrequency:n0} Hz, channel counts {string.Join(",", info.ChannelCounts)}");

                int maxFreq = info.GetMaxFrequency(session.ChannelCount);
                if (session.FirstChannel < 0 || session.FirstChannel + session.ChannelCount > driver.ChannelCount)
                {
                    Console.WriteLine($"Channel block {opts.FirstChannel}..{opts.FirstChannel + opts.ChannelCount - 1} out of range (device has {driver.ChannelCount} channels).");
                    return -1;
                }
                if (session.Frequency <= 0 || session.Frequency > maxFreq)
                {
                    Console.WriteLine($"Frequency out of range for {session.ChannelCount} channels: maximum {maxFreq:n0} Hz ({info.MaxBytesPerSecond:n0} bytes/s).");
                    return -1;
                }

                var sink = new CliSink(session);
                using var store = sink.Store;

                using var stopCts = new CancellationTokenSource();
                ConsoleCancelEventHandler onCancel = (s, e) =>
                {
                    e.Cancel = true;
                    stopCts.Cancel();
                };
                Console.CancelKeyPress += onCancel;

                try
                {
                    var err = driver.StartStream(session, sink);
                    if (err != StreamError.None)
                    {
                        Console.WriteLine($"Cannot start stream: {err}");
                        return -1;
                    }

                    double bw = StreamInfo.GetBandwidth(session.Frequency, session.ChannelCount);
                    Console.WriteLine($"Streaming channels {opts.FirstChannel}..{opts.FirstChannel + opts.ChannelCount - 1} at {session.Frequency:n0} Hz ({bw / 1e6:0.000} MB/s){(session.TestPattern ? ", test pattern" : "")}. " +
                        (opts.Duration > 0 ? $"Duration {opts.Duration} s." : "Press Ctrl+C to stop."));

                    var sw = Stopwatch.StartNew();
                    bool stopSent = false;
                    long lastSamples = 0;
                    double lastTime = 0;

                    while (!sink.Done.Task.IsCompleted)
                    {
                        await Task.WhenAny(sink.Done.Task, Task.Delay(100));

                        double t = sw.Elapsed.TotalSeconds;

                        if (t - lastTime >= 1.0 || sink.Done.Task.IsCompleted)
                        {
                            long n = store.SampleCount;
                            double rate = (t - lastTime) > 0 ? (n - lastSamples) / (t - lastTime) : 0;
                            lastSamples = n; lastTime = t;

                            string check = sink.Checker != null ? $", counter errors {sink.Checker.ErrorCount}" : "";
                            Console.WriteLine($"  {t,7:0.0} s  {n,14:n0} samples  {store.ByteCount / 1048576.0,9:0.0} MiB  {rate / 1e6,7:0.000} MS/s{check}");
                        }

                        if (!stopSent && (stopCts.IsCancellationRequested || (opts.Duration > 0 && t >= opts.Duration)))
                        {
                            Console.WriteLine("Stopping...");
                            driver.StopStream();
                            stopSent = true;
                        }
                    }
                }
                finally
                {
                    Console.CancelKeyPress -= onCancel;
                }

                long total = store.SampleCount;
                Console.WriteLine($"Stream ended: {store.EndReason.Describe()}{(store.EndError != null ? " - " + store.EndError : "")}");
                Console.WriteLine($"Total samples: {total:n0} ({total / (double)session.Frequency:0.000} s)");

                bool ok = store.EndReason.IsClean();

                if (sink.Checker != null)
                {
                    if (sink.Checker.ErrorCount == 0)
                        Console.WriteLine($"Test pattern OK: {sink.Checker.CheckedSamples:n0} samples verified.");
                    else
                    {
                        Console.WriteLine($"Test pattern FAILED: {sink.Checker.ErrorCount:n0} errors, first: {sink.Checker.FirstError}");
                        ok = false;
                    }
                }

                if (!string.IsNullOrWhiteSpace(opts.OutputFile))
                {
                    Console.WriteLine($"Writing {opts.OutputFile}...");
                    store.SaveRaw(opts.OutputFile);
                }

                if (!string.IsNullOrWhiteSpace(opts.CsvFile))
                {
                    Console.WriteLine($"Writing {opts.CsvFile}...");
                    ExportChanges(store, opts.CsvFile, false);
                }

                if (!string.IsNullOrWhiteSpace(opts.VcdFile))
                {
                    Console.WriteLine($"Writing {opts.VcdFile}...");
                    ExportChanges(store, opts.VcdFile, true);
                }

                Console.WriteLine("Done.");
                return ok ? 1 : -1;
            }
            finally
            {
                setDriver(null);
                driver.Dispose();
            }
        }

        /// <summary>Writes a change-only CSV or a VCD.</summary>
        static void ExportChanges(StreamCaptureStore store, string path, bool vcd)
        {
            int c = store.ChannelCount;
            using var sw = new StreamWriter(path, false, new UTF8Encoding(false), 1 << 20);
            var inv = CultureInfo.InvariantCulture;

            //VCD time: integer ns if the sample period is a whole number of ns, otherwise ps (rounded)
            double periodNs = 1e9 / store.Frequency;
            bool nsTicks = Math.Abs(periodNs - Math.Round(periodNs)) < 1e-9;
            double tickPerSample = nsTicks ? Math.Round(periodNs) : 1e12 / store.Frequency;

            //VCD identifiers: printable chars starting at '!'
            string Id(int k) => ((char)('!' + k)).ToString();

            if (vcd)
            {
                sw.WriteLine($"$date {store.StartTime:yyyy-MM-dd HH:mm:ss} $end");
                sw.WriteLine("$version LogicAnalyzer stream $end");
                sw.WriteLine(nsTicks ? "$timescale 1 ns $end" : "$timescale 1 ps $end");
                sw.WriteLine("$scope module logic $end");
                for (int k = 0; k < c; k++)
                    sw.WriteLine($"$var wire 1 {Id(k)} CH{store.FirstChannel + k + 1} $end");
                sw.WriteLine("$upscope $end");
                sw.WriteLine("$enddefinitions $end");
            }
            else
            {
                sw.WriteLine("sample,time_s," + string.Join(",", Enumerable.Range(0, c).Select(k => $"CH{store.FirstChannel + k + 1}")));
            }

            long total = store.SampleCount;
            const int Chunk = 1 << 20;
            int last = -1;
            var sb = new StringBuilder();

            for (long start = 0; start < total; start += Chunk)
            {
                var values = store.GetSampleValues(start, (int)Math.Min(Chunk, total - start));
                for (int i = 0; i < values.Length; i++)
                {
                    int v = values[i];
                    if (v == last)
                        continue;

                    long idx = start + i;
                    sb.Clear();

                    if (vcd)
                    {
                        long tick = (long)Math.Round(idx * tickPerSample);
                        sb.Append('#').Append(tick).Append('\n');
                        for (int k = 0; k < c; k++)
                        {
                            int bit = (v >> k) & 1;
                            if (last < 0 || ((last >> k) & 1) != bit)
                                sb.Append(bit).Append(Id(k)).Append('\n');
                        }
                    }
                    else
                    {
                        sb.Append(idx).Append(',').Append((idx / (double)store.Frequency).ToString("0.#########", inv));
                        for (int k = 0; k < c; k++)
                            sb.Append(',').Append((v >> k) & 1);
                        sb.Append('\n');
                    }

                    sw.Write(sb);
                    last = v;
                }
            }

            if (vcd && total > 0)
                sw.WriteLine($"#{(long)Math.Round(total * tickPerSample)}");
        }
    }
}
