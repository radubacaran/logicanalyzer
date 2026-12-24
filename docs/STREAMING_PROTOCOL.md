# Continuous streaming protocol (USB only)

Continuous ("Saleae-like") capture: the device samples N consecutive channels at a fixed rate and pushes
samples to the host over USB CDC with no length limit until the host stops it. The host stores everything.
The existing capture modes are unchanged. The firmware version string stays `V6_0`, so old hosts keep working.

## Constraints
- RP2040 USB full speed reaches about 0.9–1.0 MB/s of real CDC payload. Raw bandwidth = rate × channelCount bits.
- Channels: a contiguous block `firstChannel .. firstChannel+channelCount-1` (0-based, same channel numbering
  as the existing capture: channel 0 = GPIO2). `channelCount` ∈ {1, 2, 4, 8, 16}.
- Streaming works over USB only. If a request arrives over WiFi the reply is `STREAM_ERROR:WIFI`.

## Commands (host → device), standard framing `55 AA <escaped payload> AA 55`, payload[0] = command byte
| cmd | name | payload |
|-----|------|---------|
| 9 | STREAM_INFO | none. Reply: text lines `STREAM:1`, `STREAMMAXBYTES:<sustainable payload bytes/s>`, `STREAMMAXFREQ:<max sample rate>`, `STREAMCHANNELS:1,2,4,8,16`. Old firmware replies `ERR_UNKNOWN_MSG`. |
| 7 | STREAM_START | `STREAM_REQUEST` packed little-endian: `u8 firstChannel; u8 channelCount; u32 frequency; u8 source` (source 0 = input pins, 1 = internal test counter, no hardware needed). Reply: `STREAM_STARTED\n`, then binary packets. Or `STREAM_ERROR:<reason>\n` (reasons: `PARAMS`, `FREQ`, `WIFI`, `BUSY`). |
| 8 | STREAM_STOP | none. While streaming, ANY byte received from the host is treated as stop. The device drains what is already in its ring, then sends END. |

## Packets (device → host) after `STREAM_STARTED\n`
```
off size field
0   2    magic   0x53 0x44 ('S','D')
2   1    type    1 = DATA, 2 = END
3   1    flags   bit0 = overflow happened before this packet (data lost; it should never be set without END following)
4   2    seq     u16 LE, increments per packet, wraps
6   2    len     u16 LE payload length in bytes (DATA: a multiple of 4, ≤ 4096)
8   len  payload
```
- DATA payload: packed samples in little-endian 32-bit words. Each word holds 32/channelCount samples,
  the earliest sample in the least significant bits. Within a sample, bit k = channel firstChannel+k.
  (channelCount 16: two samples per word, low half first.)
- END payload (12 bytes): `u64 totalSamples; u8 reason; u8 reserved[3]`. reason: 0 = host stop,
  1 = overflow (device ring overrun; the stream stops immediately and the samples sent are all valid and contiguous), 2 = internal error.
- After END the device returns to idle command mode.
- Test source (source = 1): the sampled value is a free-running counter that increments by 1 per sample,
  truncated to channelCount bits. The host can check every single sample.

## Host API (SharedDriver)
```csharp
public class StreamInfo { bool Supported; int MaxBytesPerSecond; int MaxFrequency; int[] ChannelCounts; }
public class StreamSession { int FirstChannel; int ChannelCount; int Frequency; bool TestPattern; }
// AnalyzerDriverBase (virtual, default: not supported)
StreamInfo GetStreamInfo();
StreamError StartStream(StreamSession s, IStreamSink sink);   // returns immediately; reader thread feeds sink
bool StopStream();                                              // requests stop; sink.Completed fires after END
public interface IStreamSink {
    void OnSamples(ReadOnlySpan<byte> packedWords, long firstSampleIndex, int sampleCount);
    void OnCompleted(StreamEndReason reason, long totalSamples, string? error);
}
```
