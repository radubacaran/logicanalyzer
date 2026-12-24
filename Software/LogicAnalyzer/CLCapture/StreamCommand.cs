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
        static bool TryParseSource(string? text, out StreamSource source)
        {
            switch ((text ?? "pins").Trim().ToLowerInvariant())
            {
                case "pins": case "0": source = StreamSource.Pins; return true;
                case "counter": case "1": source = StreamSource.Counter; return true;
                case "sparse": case "2": source = StreamSource.Sparse; return true;
                case "dense": case "3": source = StreamSource.Dense; return true;
                default: source = StreamSource.Pins; return false;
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

            if (!TryParseSource(opts.Source, out var source))
            {
                Console.WriteLine("Unknown source (use pins, counter, sparse or dense).");
                return -1;
            }

            if (opts.TestPattern)
            {
                if (source != StreamSource.Pins && source != StreamSource.Counter)
                {
                    Console.WriteLine("--test-pattern is the counter source; it cannot be combined with --source " + opts.Source + ".");
                    return -1;
                }
                source = StreamSource.Counter;
            }

            var mode = opts.Rle ? StreamMode.Rle : StreamMode.Raw;

            if (source == StreamSource.Counter && mode == StreamMode.Rle)
            {
                Console.WriteLine("The counter source is only available in raw mode (use --source sparse or dense with --rle).");
                return -1;
            }

            if (source == StreamSource.Sparse || source == StreamSource.Dense)
            {
                if (opts.ChannelCount != 1)
                    Console.WriteLine("Test source " + source.ToString().ToLowerInvariant() + " uses one channel (GPIO0): channel count set to 1.");
                opts.ChannelCount = 1;
                opts.FirstChannel = 1;
            }

            if (string.IsNullOrWhiteSpace(opts.OutputFile) && string.IsNullOrWhiteSpace(opts.CsvFile) && string.IsNullOrWhiteSpace(opts.VcdFile) && source == StreamSource.Pins)
            {
                Console.WriteLine("No output specified (use --output, --csv or --vcd, or a test --source for a check-only run).");
                return -1;
            }

            var session = new StreamSession
            {
                FirstChannel = opts.FirstChannel - 1,
                ChannelCount = opts.ChannelCount,
                Frequency = opts.Frequency,
                Source = source,
                Mode = mode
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

                Console.WriteLine($"Streaming: max {info.MaxBytesPerSecond:n0} bytes/s, max {info.MaxFrequency:n0} Hz, channel counts {string.Join(",", info.ChannelCounts)}" +
                    (info.RleSupported ? $"; RLE up to {info.RleMaxFrequency:n0} Hz, ~{info.MaxRecordsPerSecond:n0} edges/s sustained" : "; no RLE support"));

                if (mode == StreamMode.Rle && !info.RleSupported)
                {
                    Console.WriteLine("The device does not support RLE streaming (update the firmware or drop --rle).");
                    return -1;
                }

                int maxFreq = info.GetMaxFrequency(session.ChannelCount, mode);
                if (session.FirstChannel < 0 || session.FirstChannel + session.ChannelCount > driver.ChannelCount)
                {
                    Console.WriteLine($"Channel block {opts.FirstChannel}..{opts.FirstChannel + opts.ChannelCount - 1} out of range (device has {driver.ChannelCount} channels).");
                    return -1;
                }
                if (session.Frequency <= 0 || session.Frequency > maxFreq)
                {
                    Console.WriteLine(mode == StreamMode.Rle
                        ? $"Frequency out of range: maximum {maxFreq:n0} Hz in RLE mode (STREAMRLEMAXFREQ)."
                        : $"Frequency out of range for {session.ChannelCount} channels: maximum {maxFreq:n0} Hz ({info.MaxBytesPerSecond:n0} bytes/s).");
                    return -1;
                }

                using var store = StreamStoreFactory.Create(session);
                var checker = StreamPatternChecker.Create(session);
                var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                store.Completed += (s, e) => done.TrySetResult(true);
                var sink = new StreamCheckingSink(store, checker);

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

                    string what = session.Source == StreamSource.Pins ? "" : $", {session.Source.ToString().ToLowerInvariant()} test source";
                    if (mode == StreamMode.Rle)
                        Console.WriteLine($"Streaming channels {session.FirstChannel + 1}..{session.FirstChannel + session.ChannelCount} at {session.Frequency:n0} Hz, change-only (RLE){what}. " +
                            $"Max sustained ~{info.MaxRecordsPerSecond:n0} edges/s; dense signals overflow. " +
                            (opts.Duration > 0 ? $"Duration {opts.Duration} s." : "Press Ctrl+C to stop."));
                    else
                    {
                        double bw = StreamInfo.GetBandwidth(session.Frequency, session.ChannelCount);
                        Console.WriteLine($"Streaming channels {session.FirstChannel + 1}..{session.FirstChannel + session.ChannelCount} at {session.Frequency:n0} Hz ({bw / 1e6:0.000} MB/s){what}. " +
                            (opts.Duration > 0 ? $"Duration {opts.Duration} s." : "Press Ctrl+C to stop."));
                    }

                    var sw = Stopwatch.StartNew();
                    bool stopSent = false, rateShown = false;
                    long lastSamples = 0, lastRecords = 0;
                    double lastTime = 0;

                    while (!done.Task.IsCompleted)
                    {
                        await Task.WhenAny(done.Task, Task.Delay(100));

                        double t = sw.Elapsed.TotalSeconds;

                        if (!rateShown && store.Rate is StreamRate r)
                        {
                            rateShown = true;
                            Console.WriteLine($"Actual rate: {r.Hz:n3} Hz ({r.SysClockHz:n0} Hz / {r.CyclesPerSample} cycles per sample)");
                        }

                        if (t - lastTime >= 1.0 || done.Task.IsCompleted)
                        {
                            long n = mode == StreamMode.Rle ? store.GetLiveSampleCount() : store.SampleCount;
                            long recs = store.RecordCount;
                            double dt = t - lastTime;
                            double rate = dt > 0 ? (n - lastSamples) / dt : 0;
                            double recRate = dt > 0 ? (recs - lastRecords) / dt : 0;
                            lastSamples = n; lastRecords = recs; lastTime = t;

                            string check = checker != null ? $", pattern errors {checker.ErrorCount}" : "";
                            if (mode == StreamMode.Rle)
                                Console.WriteLine($"  {t,7:0.0} s  {n,14:n0} samples  {recs,12:n0} records  {recRate,10:n0} rec/s  ratio {CompressionText(store)}{check}");
                            else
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
                string endText = store.EndReason == StreamEndReason.Overflow && mode == StreamMode.Rle
                    ? "Device overflow: too many edges for the USB link, stream stopped"
                    : store.EndReason.Describe();
                Console.WriteLine($"Stream ended: {endText}{(store.EndError != null ? " - " + store.EndError : "")}");
                Console.WriteLine($"Total samples: {total:n0} ({store.Duration:0.000###} s at {store.SampleRate:n3} Hz)");
                if (mode == StreamMode.Rle)
                    Console.WriteLine($"Records: {store.RecordCount:n0} ({store.ByteCount / 1048576.0:0.00} MiB), compression {CompressionText(store)} vs raw, " +
                        $"average {(store.Duration > 0 ? store.RecordCount / store.Duration : 0):n0} records/s");

                bool ok = store.EndReason.IsClean() && store.EndError == null;

                if (checker != null)
                {
                    if (checker.ErrorCount == 0)
                        Console.WriteLine($"Test pattern OK: {checker.CheckedSamples:n0} samples verified" +
                            (checker is RunPatternChecker rc ? $" ({rc.CheckedRuns:n0} runs)." : "."));
                    else
                    {
                        Console.WriteLine($"Test pattern FAILED: {checker.ErrorCount:n0} errors, first: {checker.FirstError}");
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
                    StreamExport.WriteCsv(store, opts.CsvFile);
                }

                if (!string.IsNullOrWhiteSpace(opts.VcdFile))
                {
                    Console.WriteLine($"Writing {opts.VcdFile}...");
                    StreamExport.WriteVcd(store, opts.VcdFile);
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

        /// <summary>Raw size (channelCount bits per sample) over the stored size.</summary>
        static string CompressionText(IStreamCaptureStore store)
        {
            double raw = store.SampleCount * (double)store.ChannelCount / 8;
            double stored = Math.Max(4, store.ByteCount);
            double ratio = raw / stored;
            return ratio >= 100 ? $"{ratio:n0}:1" : ratio >= 1 ? $"{ratio:0.0}:1" : $"{ratio:0.00}:1";
        }
    }
}
