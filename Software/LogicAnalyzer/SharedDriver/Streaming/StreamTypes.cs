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

        public static StreamInfo Unsupported => new StreamInfo { Supported = false };

        /// <summary>
        /// Highest usable sample rate for a given channel count: min(MaxFrequency, MaxBytesPerSecond * 8 / channelCount).
        /// </summary>
        public int GetMaxFrequency(int channelCount)
        {
            if (!Supported || channelCount <= 0)
                return 0;

            long byBandwidth = (long)MaxBytesPerSecond * 8 / channelCount;
            return (int)Math.Min(MaxFrequency, byBandwidth);
        }

        /// <summary>Raw payload bandwidth in bytes per second for a rate and channel count.</summary>
        public static double GetBandwidth(int frequency, int channelCount)
        {
            return (double)frequency * channelCount / 8.0;
        }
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
        /// <summary>If true the device streams its internal counter (source = 1) instead of the input pins.</summary>
        public bool TestPattern { get; set; }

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
        HardwareError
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
        /// Called exactly once when the stream ends. totalSamples is the number of valid samples delivered
        /// (may be lower than the sum of OnSamples counts if the device reported fewer samples in END: the tail is padding).
        /// </summary>
        void OnCompleted(StreamEndReason reason, long totalSamples, string? error);
    }
}
