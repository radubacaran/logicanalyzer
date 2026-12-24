using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace SharedDriver
{
    /// <summary>
    /// Continuous streaming support (USB serial only), see docs/STREAMING_PROTOCOL.md.
    /// The regular capture path is untouched: streaming uses its own command bytes, reads the reply line
    /// byte by byte (the StreamReader would swallow binary data that follows it) and runs a dedicated reader thread.
    /// When the stream ends the text/binary readers are recreated so the regular command path starts clean.
    /// </summary>
    public partial class LogicAnalyzerDriver
    {
        const byte CMD_STREAM_START = 7;
        const byte CMD_STREAM_STOP = 8;
        const byte CMD_STREAM_INFO = 9;

        const int StreamReadBufferSize = 256 * 1024;
        const int StreamReadTimeoutMs = 200;
        const int StreamEndTimeoutMs = 5000;
        /// <summary>After the v1 keys, how long to wait for the optional v2 keys (STREAMRLE...) of STREAM_INFO.</summary>
        const int StreamInfoExtraKeysMs = 150;

        static Regex regStreamKeyValue = new Regex("^([A-Z]+):(.*)$");

        StreamInfo? streamInfo;
        volatile bool streaming;
        volatile bool streamStopRequested;
        long streamStopRequestedAt;
        volatile bool streamDisposing;
        Thread? streamThread;
        readonly object streamLock = new object();

        public override bool IsStreaming { get { return streaming; } }

        /// <summary>Exact rate of the current/last stream (RATE packet), null before it arrives.</summary>
        public StreamRate? LastStreamRate => lastReceiver?.Rate;
        StreamReceiver? lastReceiver;

        public override StreamInfo GetStreamInfo()
        {
            if (isNetwork)
                return StreamInfo.Unsupported;

            if (streamInfo != null)
                return streamInfo;

            if (capturing || streaming || baseStream == null || readResponse == null)
                return StreamInfo.Unsupported;

            lock (streamLock)
            {
                bool gotStream = false, gotBytes = false, gotFreq = false, gotChannels = false, gotRle = false, gotRleFreq = false;
                var info = new StreamInfo { Supported = false, ChannelCounts = new[] { 1, 2, 4, 8, 16 } };
                bool clean = true;

                try
                {
                    OutputPacket pack = new OutputPacket();
                    pack.AddByte(CMD_STREAM_INFO);
                    baseStream.Write(pack.Serialize());
                    baseStream.Flush();

                    baseStream.ReadTimeout = 2000;

                    bool waitingExtra = false;

                    for (int line = 0; line < 12 && !(gotStream && gotBytes && gotFreq && gotChannels && gotRle && gotRleFreq); line++)
                    {
                        //The v1 keys are mandatory; the v2 keys may follow in any order (or not at all on v1 firmware):
                        //once the v1 keys are in, wait briefly for more lines.
                        if (!waitingExtra && gotStream && gotBytes && gotFreq && gotChannels)
                        {
                            waitingExtra = true;
                            baseStream.ReadTimeout = StreamInfoExtraKeysMs;
                        }

                        string? response;
                        try
                        {
                            response = readResponse.ReadLine()?.Trim();
                        }
                        catch (TimeoutException) when (waitingExtra)
                        {
                            //v1 firmware: no more keys. The reader may hold a partial state after a timeout: recreate it.
                            RecreateReaders();
                            break;
                        }

                        if (response == null)
                        {
                            clean = false;
                            break;
                        }

                        if (response == "ERR_UNKNOWN_MSG")
                        {
                            //Old firmware
                            streamInfo = StreamInfo.Unsupported;
                            return streamInfo;
                        }

                        var match = regStreamKeyValue.Match(response);
                        if (!match.Success)
                        {
                            clean = false;
                            continue;
                        }

                        string value = match.Groups[2].Value.Trim();

                        switch (match.Groups[1].Value)
                        {
                            case "STREAM":
                                gotStream = true;
                                info.Supported = value == "1";
                                break;
                            case "STREAMMAXBYTES":
                                gotBytes = int.TryParse(value, out int maxBytes);
                                info.MaxBytesPerSecond = maxBytes;
                                break;
                            case "STREAMMAXFREQ":
                                gotFreq = int.TryParse(value, out int maxFreq);
                                info.MaxFrequency = maxFreq;
                                break;
                            case "STREAMRLE":
                                gotRle = true;
                                info.RleSupported = value == "1";
                                break;
                            case "STREAMRLEMAXFREQ":
                                gotRleFreq = int.TryParse(value, out int rleFreq);
                                info.RleMaxFrequency = rleFreq;
                                break;
                            case "STREAMCHANNELS":
                                var counts = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                    .Select(v => int.TryParse(v, out int c) ? c : 0)
                                    .Where(StreamSession.IsValidChannelCount)
                                    .ToArray();
                                gotChannels = true;
                                if (counts.Length > 0)
                                    info.ChannelCounts = counts;
                                break;
                            default:
                                clean = false;
                                break;
                        }
                    }
                }
                catch
                {
                    clean = false;
                }
                finally
                {
                    try { baseStream.ReadTimeout = Timeout.Infinite; } catch { }
                }

                if (!clean || !(gotStream && gotBytes && gotFreq && gotChannels))
                    DrainInput(300, 2000);

                if (!gotStream || !info.Supported || !gotBytes || !gotFreq || info.MaxBytesPerSecond <= 0 || info.MaxFrequency <= 0)
                    info = StreamInfo.Unsupported;

                if (info.RleSupported && info.RleMaxFrequency <= 0)
                    info.RleSupported = false;

                //Only cache definitive answers
                if (gotStream)
                    streamInfo = info;

                return info;
            }
        }

        public override StreamError StartStream(StreamSession Session, IStreamSink Sink)
        {
            if (isNetwork)
                return StreamError.NotSupported;

            if (Sink == null)
                throw new ArgumentNullException(nameof(Sink));

            if (sp == null || baseStream == null || readResponse == null)
                return StreamError.HardwareError;

            if (capturing || streaming)
                return StreamError.Busy;

            var info = GetStreamInfo();
            var validation = ValidateStreamSession(Session, info);
            if (validation != StreamError.None)
                return validation;

            lock (streamLock)
            {
                if (capturing || streaming)
                    return StreamError.Busy;

                string? response;

                try
                {
                    OutputPacket pack = new OutputPacket();
                    pack.AddByte(CMD_STREAM_START);
                    pack.AddBytes(BuildStreamRequest(Session));
                    baseStream.Write(pack.Serialize());
                    baseStream.Flush();

                    response = ReadRawLine(3000);
                }
                catch
                {
                    response = null;
                }

                if (response == "STREAM_STARTED")
                {
                    streaming = true;
                    streamStopRequested = false;

                    var receiver = new StreamReceiver(Session.ChannelCount, Session.Mode, Sink);
                    lastReceiver = receiver;
                    var stream = baseStream;

                    streamThread = new Thread(() => StreamReadLoop(stream, receiver))
                    {
                        IsBackground = true,
                        Name = "LogicAnalyzer stream reader",
                        Priority = ThreadPriority.AboveNormal
                    };
                    streamThread.Start();
                    return StreamError.None;
                }

                RecreateReaders();

                if (response == null)
                    return StreamError.HardwareError;

                switch (response)
                {
                    case "STREAM_ERROR:PARAMS": return StreamError.BadParams;
                    case "STREAM_ERROR:FREQ": return StreamError.BadFrequency;
                    case "STREAM_ERROR:WIFI": return StreamError.WiFi;
                    case "STREAM_ERROR:BUSY": return StreamError.Busy;
                    case "STREAM_ERROR:MODE": return StreamError.BadMode;
                    case "ERR_UNKNOWN_MSG": return StreamError.NotSupported;
                    default: return StreamError.HardwareError;
                }
            }
        }

        public override bool StopStream()
        {
            if (!streaming)
                return false;

            if (!streamStopRequested)
            {
                streamStopRequestedAt = Environment.TickCount64;
                streamStopRequested = true;
                SendStreamStop();
            }

            return true;
        }

        /// <summary>STREAM_REQUEST (v2, 8 bytes), packed little-endian: u8 firstChannel; u8 channelCount; u32 frequency; u8 source; u8 mode.</summary>
        internal static byte[] BuildStreamRequest(StreamSession Session)
        {
            byte[] req = new byte[8];
            req[0] = (byte)Session.FirstChannel;
            req[1] = (byte)Session.ChannelCount;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(2), (uint)Session.Frequency);
            req[6] = (byte)Session.Source;
            req[7] = (byte)Session.Mode;
            return req;
        }

        void SendStreamStop()
        {
            try
            {
                OutputPacket pack = new OutputPacket();
                pack.AddByte(CMD_STREAM_STOP);
                var data = pack.Serialize();
                baseStream?.Write(data, 0, data.Length);
                baseStream?.Flush();
            }
            catch { }
        }

        void StreamReadLoop(Stream stream, StreamReceiver receiver)
        {
            byte[] buffer = new byte[StreamReadBufferSize];

            try
            {
                stream.ReadTimeout = StreamReadTimeoutMs;
            }
            catch { }

            while (!receiver.Finished)
            {
                int read = 0;

                try
                {
                    read = stream.Read(buffer, 0, buffer.Length);

                    if (read == 0)
                    {
                        receiver.Fail(StreamEndReason.Disconnected, "Port closed");
                        break;
                    }
                }
                catch (TimeoutException)
                {
                    read = 0;
                }
                catch (Exception ex)
                {
                    receiver.Fail(streamDisposing ? StreamEndReason.HostStop : StreamEndReason.Disconnected, ex.Message);
                    break;
                }

                if (read > 0)
                {
                    try
                    {
                        receiver.Feed(buffer.AsSpan(0, read));
                    }
                    catch (Exception ex)
                    {
                        receiver.Fail(StreamEndReason.HostError, ex.Message);
                        break;
                    }
                }

                if (streamStopRequested && !receiver.Finished &&
                    Environment.TickCount64 - streamStopRequestedAt > StreamEndTimeoutMs)
                {
                    receiver.Fail(StreamEndReason.Timeout, $"No END packet received {StreamEndTimeoutMs} ms after stop");
                }
            }

            //If the host ended the stream (bad data, sink failure, timeout) the device may still be streaming:
            //stop it and throw away whatever is still in flight so the command channel is clean.
            if (!streamDisposing &&
                (receiver.Reason == StreamEndReason.ProtocolError ||
                 receiver.Reason == StreamEndReason.SequenceError ||
                 receiver.Reason == StreamEndReason.HostError ||
                 receiver.Reason == StreamEndReason.Timeout))
            {
                SendStreamStop();
                DrainInput(500, 10000);
            }

            if (!streamDisposing)
                RecreateReaders();

            streaming = false;
            streamStopRequested = false;

            try
            {
                receiver.CompleteSink();
            }
            catch { }
        }

        void StopStreamForDispose()
        {
            if (!streaming)
                return;

            StopStream();

            //Give the device a chance to finish cleanly, then force the reader out by closing the port.
            var thread = streamThread;
            if (thread != null && !thread.Join(3000))
            {
                streamDisposing = true;
                try { sp?.Close(); } catch { }
                thread.Join(2000);
            }
        }

        /// <summary>Reads a text line directly from the port (no read-ahead), null on timeout.</summary>
        string? ReadRawLine(int timeoutMs)
        {
            if (baseStream == null)
                return null;

            var sb = new StringBuilder();
            long deadline = Environment.TickCount64 + timeoutMs;

            try
            {
                baseStream.ReadTimeout = timeoutMs;

                while (sb.Length < 256)
                {
                    int b;
                    try
                    {
                        b = baseStream.ReadByte();
                    }
                    catch (TimeoutException)
                    {
                        return null;
                    }

                    if (b < 0)
                        return null;

                    if (b == '\n')
                        return sb.ToString().TrimEnd('\r');

                    sb.Append((char)b);

                    if (Environment.TickCount64 > deadline)
                        return null;
                }

                return null;
            }
            finally
            {
                try { baseStream.ReadTimeout = Timeout.Infinite; } catch { }
            }
        }

        /// <summary>Discards input until the line is quiet for quietMs (or maxMs elapsed).</summary>
        void DrainInput(int quietMs, int maxMs)
        {
            if (baseStream == null)
                return;

            byte[] buffer = new byte[64 * 1024];
            long start = Environment.TickCount64;

            try
            {
                baseStream.ReadTimeout = quietMs;

                while (Environment.TickCount64 - start < maxMs)
                {
                    int r;
                    try
                    {
                        r = baseStream.Read(buffer, 0, buffer.Length);
                    }
                    catch (TimeoutException)
                    {
                        break;
                    }

                    if (r <= 0)
                        break;
                }
            }
            catch { }
            finally
            {
                try { baseStream.ReadTimeout = Timeout.Infinite; } catch { }
            }

            RecreateReaders();
        }

        void RecreateReaders()
        {
            try
            {
                if (baseStream == null)
                    return;

                baseStream.ReadTimeout = Timeout.Infinite;
                readResponse = new StreamReader(baseStream);
                readData = new BinaryReader(baseStream);
            }
            catch { }
        }
    }
}
