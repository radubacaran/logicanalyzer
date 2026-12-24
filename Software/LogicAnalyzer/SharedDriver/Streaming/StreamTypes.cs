using System;

namespace SharedDriver
{
    /// <summary>
    /// Streaming capabilities reported by the device (STREAM_INFO command, see docs/STREAMING_PROTOCOL.md).
    /// </summary>
    public class StreamInfo
    {
        public bool Supported { get; set; }
        /// <summary>Sustainable payload bytes per second over USB.</summary>
        public int MaxBytesPerSecond { get; set; }
        /// <summary>Maximum sample rate regardless of bandwidth.</summary>
        public int MaxFrequency { get; set; }
        /// <summary>Allowed channel counts (subset of 1, 2, 4, 8, 16).</summary>
        public int[] ChannelCounts { get; set; } = Array.Empty<int>();
        /// <summary>STREAMRLE:1, the device supports the RLE (change-only) mode.</summary>
        public bool RleSupported { get; set; }
        /// <summary>STREAMRLEMAXFREQ: maximum sample rate in RLE mode (any channel count).</summary>
        public int RleMaxFrequency { get; set; }
        /// <summary>RLE bandwidth limit: records (runs) per second the device can sustain (STREAMMAXBYTES / 4).</summary>
        public int MaxRecordsPerSecond => MaxBytesPerSecond / 4;

        public static StreamInfo Unsupported => new StreamInfo { Supported = false };

        /// <summary>
        /// Highest usable sample rate for a given channel count: min(MaxFrequency, MaxBytesPerSecond * 8 / channelCount).
        /// </summary>
        public int GetMaxFrequency(int channelCount)
        {
            return GetMaxFrequency(channelCount, StreamMode.Raw);
        }

        /// <summary>
        /// Highest usable sample rate for a channel count and mode. RLE: STREAMRLEMAXFREQ for any channel count
        /// (the bandwidth limit is in records/s and depends on the signal, not the rate).
        /// </summary>
        public int GetMaxFrequency(int channelCount, StreamMode mode)
        {
            if (!Supported || channelCount <= 0)
                return 0;

            if (mode == StreamMode.Rle)
                return RleSupported ? RleMaxFrequency : 0;

            long byBandwidth = (long)MaxBytesPerSecond * 8 / channelCount;
            return (int)Math.Min(MaxFrequency, byBandwidth);
        }

        /// <summary>Raw payload bandwidth in bytes per second for a rate and channel count.</summary>
        public static double GetBandwidth(int frequency, int channelCount)
        {
            return (double)frequency * channelCount / 8.0;
        }
    }

    /// <summary>STREAM_START mode byte.</summary>
    public enum StreamMode
    {
        /// <summary>Packed samples (DATA packets).</summary>
        Raw = 0,
        /// <summary>Change-only: one 32-bit record per run of identical samples (RLE_DATA packets).</summary>
        Rle = 1
    }

    /// <summary>STREAM_START source byte.</summary>
    public enum StreamSource
    {
        /// <summary>Input pins.</summary>
        Pins = 0,
        /// <summary>Internal counter, value = sample index truncated to channelCount bits (raw mode only).</summary>
        Counter = 1,
        /// <summary>Sparse test pattern on GPIO0: run k is (k mod 64)+1 samples, alternating level (1 channel).</summary>
        Sparse = 2,
        /// <summary>Dense test pattern on GPIO0: toggles every sample (1 channel).</summary>
        Dense = 3
    }

    /// <summary>
    /// Exact sample rate reported by the device in the RATE packet: sysClockHz / cyclesPerSample samples per second.
    /// </summary>
    public readonly struct StreamRate : IEquatable<StreamRate>
    {
        public uint SysClockHz { get; }
        public uint CyclesPerSample { get; }

        public StreamRate(uint SysClockHz, uint CyclesPerSample)
        {
            this.SysClockHz = SysClockHz;
            this.CyclesPerSample = CyclesPerSample;
        }

        public bool IsValid => SysClockHz > 0 && CyclesPerSample > 0;

        /// <summary>Samples per second (exact value is the rational SysClockHz / CyclesPerSample).</summary>
        public double Hz => IsValid ? (double)SysClockHz / CyclesPerSample : 0;

        /// <summary>Sample period in seconds.</summary>
        public double Period => IsValid ? (double)CyclesPerSample / SysClockHz : 0;

        /// <summary>Time of a sample index in seconds.</summary>
        public double TimeOf(long sampleIndex) => IsValid ? (double)((decimal)sampleIndex * CyclesPerSample / SysClockHz) : 0;

        /// <summary>Time of a sample index in integer units of 10^-exponent s (rounded to nearest), exact integer math.</summary>
        public long TicksOf(long sampleIndex, int exponent)
        {
            Int128 num = (Int128)sampleIndex * CyclesPerSample * Pow10(exponent);
            Int128 den = SysClockHz;
            return (long)((num + den / 2) / den);
        }

        /// <summary>Sample index nearest to a time in seconds.</summary>
        public long SampleAt(double seconds) => (long)Math.Round(seconds * Hz);

        /// <summary>True if every sample falls exactly on a tick of 10^-exponent s.</summary>
        public bool IsExactIn(int exponent) => IsValid && ((Int128)CyclesPerSample * Pow10(exponent)) % SysClockHz == 0;

        static Int128 Pow10(int e)
        {
            Int128 r = 1;
            for (int i = 0; i < e; i++) r *= 10;
            return r;
        }

        /// <summary>Rate a device with this system clock would report for a request (integer cycles per sample, nearest).</summary>
        public static StreamRate Nearest(uint sysClockHz, int frequency)
        {
            uint cps = (uint)Math.Max(1, Math.Round((double)sysClockHz / Math.Max(1, frequency)));
            return new StreamRate(sysClockHz, cps);
        }

        public bool Equals(StreamRate other) => SysClockHz == other.SysClockHz && CyclesPerSample == other.CyclesPerSample;
        public override bool Equals(object? obj) => obj is StreamRate r && Equals(r);
        public override int GetHashCode() => HashCode.Combine(SysClockHz, CyclesPerSample);
        public override string ToString() => $"{Hz:0.###} Hz ({SysClockHz} / {CyclesPerSample})";
    }

    /// <summary>One run of identical samples (RLE): Value (bit k = channel FirstChannel+k) repeated Length times.</summary>
    public readonly struct StreamRun
    {
        public uint Value { get; }
        public long Length { get; }
        public StreamRun(uint Value, long Length) { this.Value = Value; this.Length = Length; }
        public override string ToString() => $"{Value:X}x{Length}";
    }

    /// <summary>
    /// Parameters of a streaming session: a contiguous block of channels sampled at a fixed rate.
    /// </summary>
    public class StreamSession
    {
        /// <summary>0-based first channel (0 = GPIO2, same numbering as regular captures).</summary>
        public int FirstChannel { get; set; }
        /// <summary>Channel count, one of 1, 2, 4, 8, 16.</summary>
        public int ChannelCount { get; set; } = 8;
        public int Frequency { get; set; }
        /// <summary>
        /// Compatibility alias: true = Source is the internal counter (source = 1). Setting false only clears the counter source.
        /// (Declared before Source so serializers restore Source last.)
        /// </summary>
        public bool TestPattern
        {
            get { return Source == StreamSource.Counter; }
            set
            {
                if (value) Source = StreamSource.Counter;
                else if (Source == StreamSource.Counter) Source = StreamSource.Pins;
            }
        }
        /// <summary>Sample source (pins or a device test pattern).</summary>
        public StreamSource Source { get; set; }
        /// <summary>Raw (packed samples) or RLE (change-only records).</summary>
        public StreamMode Mode { get; set; }

        /// <summary>True for sources generated by the device (counter, sparse, dense): the host can verify every sample.</summary>
        public bool IsTestSource => Source != StreamSource.Pins;

        public int SamplesPerWord => 32 / ChannelCount;

        public StreamSession Clone() => (StreamSession)MemberwiseClone();

        public static bool IsValidChannelCount(int count) => count == 1 || count == 2 || count == 4 || count == 8 || count == 16;
    }

    public enum StreamError
    {
        None,
        /// <summary>Device/driver does not support streaming (old firmware, network connection, multi-device...).</summary>
        NotSupported,
        /// <summary>A capture or stream is already running.</summary>
        Busy,
        /// <summary>Invalid channel block or parameters (device reply STREAM_ERROR:PARAMS or host-side validation).</summary>
        BadParams,
        /// <summary>Frequency not supported (device reply STREAM_ERROR:FREQ or host-side bandwidth check).</summary>
        BadFrequency,
        /// <summary>Streaming requested over WiFi (device reply STREAM_ERROR:WIFI).</summary>
        WiFi,
        /// <summary>No answer or unexpected answer from the device.</summary>
        HardwareError,
        /// <summary>The device does not support the requested mode for these parameters (STREAM_ERROR:MODE).</summary>
        BadMode
    }

    public enum StreamEndReason
    {
        /// <summary>Device END reason 0: stopped by the host. All samples valid.</summary>
        HostStop = 0,
        /// <summary>Device END reason 1: device ring overrun. Samples received are valid and contiguous, the stream stopped early.</summary>
        Overflow = 1,
        /// <summary>Device END reason 2: internal device error.</summary>
        DeviceError = 2,
        /// <summary>Host side: bad magic, bad packet type/length. Data received up to the error is valid.</summary>
        ProtocolError = 100,
        /// <summary>Host side: sequence number gap (lost USB data).</summary>
        SequenceError = 101,
        /// <summary>Host side: the port closed or failed.</summary>
        Disconnected = 102,
        /// <summary>Host side: no END received in time after a stop request.</summary>
        Timeout = 103,
        /// <summary>Host side: the sink failed (disk full...).</summary>
        HostError = 104,
    }

    public static class StreamEndReasonExtensions
    {
        /// <summary>True when the stream ended because the host asked for it and nothing was lost.</summary>
        public static bool IsClean(this StreamEndReason reason) => reason == StreamEndReason.HostStop;

        public static string Describe(this StreamEndReason reason)
        {
            switch (reason)
            {
                case StreamEndReason.HostStop: return "Stopped by user";
                case StreamEndReason.Overflow: return "Device buffer overflow (USB too slow for this rate/channel count), stream stopped";
                case StreamEndReason.DeviceError: return "Device internal error";
                case StreamEndReason.ProtocolError: return "Protocol error (corrupted data from device)";
                case StreamEndReason.SequenceError: return "Packet sequence gap (data lost on USB)";
                case StreamEndReason.Disconnected: return "Device disconnected";
                case StreamEndReason.Timeout: return "Timeout waiting for the device to end the stream";
                case StreamEndReason.HostError: return "Host error storing samples";
                default: return reason.ToString();
            }
        }
    }

    /// <summary>
    /// Receives streamed samples. Called from the driver's reader thread: implementations must be fast and thread-safe.
    /// </summary>
    public interface IStreamSink
    {
        /// <summary>
        /// Packed samples: little-endian 32-bit words, each holds 32/channelCount samples, earliest sample in the LSBs.
        /// Within a sample, bit k = channel FirstChannel + k. The span is only valid during the call.
        /// </summary>
        void OnSamples(ReadOnlySpan<byte> packedWords, long firstSampleIndex, int sampleCount);

        /// <summary>
        /// Exact sample rate from the RATE packet. Called once, before any samples. Default: ignored.
        /// </summary>
        void OnRate(StreamRate rate) { }

        /// <summary>
        /// Called exactly once when the stream ends. totalSamples is the number of valid samples delivered
        /// (may be lower than the sum of OnSamples counts if the device reported fewer samples in END: the tail is padding).
        /// </summary>
        void OnCompleted(StreamEndReason reason, long totalSamples, string? error);
    }

    /// <summary>
    /// A sink that accepts decoded RLE runs directly. In RLE mode the receiver gives runs to sinks implementing this
    /// interface; other sinks get the runs expanded to packed samples (OnSamples).
    /// </summary>
    public interface IStreamRunSink : IStreamSink
    {
        /// <summary>
        /// Contiguous decoded runs starting at firstSampleIndex (first-run correction applied, saturation splits merged
        /// within the call). Adjacent runs in one call have different values, but the first run of a call may have the
        /// same value as the last run of the previous call (a run split across packets): sinks merge it.
        /// </summary>
        void OnRuns(ReadOnlySpan<StreamRun> runs, long firstSampleIndex);
    }
}
