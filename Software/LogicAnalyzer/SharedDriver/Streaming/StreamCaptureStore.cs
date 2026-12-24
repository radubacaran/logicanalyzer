using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace SharedDriver
{
    /// <summary>
    /// Disk-backed storage for a streamed capture. Packed sample words (protocol format) are appended to a temp file
    /// so a capture can run for hours; random access by sample range is available while streaming (live view)
    /// and afterwards (conversion to a CaptureSession window, raw export).
    /// Thread-safe: one writer (driver reader thread) and any number of readers.
    /// </summary>
    public sealed class StreamCaptureStore : IStreamSink, IDisposable
    {
        readonly object sync = new object();
        readonly FileStream file;
        readonly string filePath;
        long writtenBytes;      //bytes appended (some may still be in the FileStream buffer)
        long sampleCount;       //valid samples
        bool disposed;

        public int FirstChannel { get; }
        public int ChannelCount { get; }
        public int Frequency { get; }
        public bool TestPattern { get; }
        public int SamplesPerWord { get; }
        public DateTime StartTime { get; } = DateTime.Now;
        public string FilePath => filePath;

        /// <summary>Number of valid samples stored so far.</summary>
        public long SampleCount => Interlocked.Read(ref sampleCount);
        public long ByteCount => Interlocked.Read(ref writtenBytes);
        public double Duration => (double)SampleCount / Frequency;

        public bool IsCompleted { get; private set; }
        public StreamEndReason EndReason { get; private set; }
        public string? EndError { get; private set; }
        public DateTime? EndTime { get; private set; }

        /// <summary>Raised (on the driver thread) after OnCompleted has been processed.</summary>
        public event EventHandler? Completed;

        public StreamCaptureStore(StreamSession Session, string? TempDirectory = null)
        {
            if (!StreamSession.IsValidChannelCount(Session.ChannelCount))
                throw new ArgumentOutOfRangeException(nameof(Session));

            FirstChannel = Session.FirstChannel;
            ChannelCount = Session.ChannelCount;
            Frequency = Session.Frequency;
            TestPattern = Session.TestPattern;
            SamplesPerWord = 32 / ChannelCount;

            string dir = TempDirectory ?? Path.GetTempPath();
            Directory.CreateDirectory(dir);
            filePath = Path.Combine(dir, $"la_stream_{Environment.ProcessId}_{Guid.NewGuid():N}.bin");
            file = new FileStream(filePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 1 << 20, FileOptions.DeleteOnClose);
        }

        #region IStreamSink

        public void OnSamples(ReadOnlySpan<byte> packedWords, long firstSampleIndex, int sampleCount)
        {
            lock (sync)
            {
                if (disposed || IsCompleted)
                    return;

                long expected = (writtenBytes / 4) * SamplesPerWord;
                if (firstSampleIndex != expected)
                    throw new InvalidOperationException($"Non contiguous samples: expected {expected}, got {firstSampleIndex}");

                file.Write(packedWords);
                writtenBytes += packedWords.Length;
                Interlocked.Exchange(ref this.sampleCount, firstSampleIndex + sampleCount);
            }
        }

        public void OnCompleted(StreamEndReason reason, long totalSamples, string? error)
        {
            lock (sync)
            {
                if (disposed)
                    return;

                if (totalSamples < sampleCount)
                    Interlocked.Exchange(ref sampleCount, Math.Max(0, totalSamples));

                try { file.Flush(); } catch { }

                EndReason = reason;
                EndError = error;
                EndTime = DateTime.Now;
                IsCompleted = true;
            }

            Completed?.Invoke(this, EventArgs.Empty);
        }

        #endregion

        #region Random access

        /// <summary>
        /// Reads the packed words covering samples [firstSample, firstSample + count) into a pooled buffer.
        /// Returns the number of bytes read and the bit offset of firstSample in the first word (in samples).
        /// </summary>
        int ReadWords(long firstSample, long count, byte[] buffer, out int sampleOffsetInFirstWord)
        {
            long firstWord = firstSample / SamplesPerWord;
            long lastWord = (firstSample + count - 1) / SamplesPerWord;
            int bytes = (int)((lastWord - firstWord + 1) * 4);
            sampleOffsetInFirstWord = (int)(firstSample - firstWord * SamplesPerWord);

            lock (sync)
            {
                if (disposed)
                    throw new ObjectDisposedException(nameof(StreamCaptureStore));

                file.Flush();
                int read = 0;
                long offset = firstWord * 4;
                while (read < bytes)
                {
                    int r = RandomAccess.Read(file.SafeFileHandle, buffer.AsSpan(read, bytes - read), offset + read);
                    if (r <= 0)
                        break;
                    read += r;
                }
                return read;
            }
        }

        long ClampCount(long firstSample, long count)
        {
            long total = SampleCount;
            if (firstSample < 0 || firstSample >= total || count <= 0)
                return 0;
            return Math.Min(count, total - firstSample);
        }

        /// <summary>
        /// Visits samples [firstSample, firstSample+count) in chunks. The callback receives the packed words of the chunk,
        /// the sample offset in the first word and the number of samples in the chunk.
        /// </summary>
        void ForEachChunk(long firstSample, long count, Action<byte[], int, int, long> chunkAction)
        {
            const int ChunkWords = 256 * 1024;
            long chunkSamples = (long)ChunkWords * SamplesPerWord;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(ChunkWords * 4 + 8);
            try
            {
                long done = 0;
                while (done < count)
                {
                    long start = firstSample + done;
                    //Align chunk end to a word boundary so the next chunk starts at a word boundary
                    long n = Math.Min(count - done, chunkSamples - (start % SamplesPerWord));
                    ReadWords(start, n, buffer, out int offset);
                    chunkAction(buffer, offset, (int)n, done);
                    done += n;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        /// <summary>Returns one sample (all channels, bit k = channel FirstChannel+k).</summary>
        public int GetSample(long index)
        {
            if (ClampCount(index, 1) == 0)
                throw new ArgumentOutOfRangeException(nameof(index));

            byte[] buffer = new byte[4];
            ReadWords(index, 1, buffer, out int offset);
            uint word = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
            return (int)((word >> (offset * ChannelCount)) & SampleMask);
        }

        uint SampleMask => ChannelCount == 32 ? 0xFFFFFFFF : (1u << ChannelCount) - 1;

        /// <summary>
        /// Returns raw sample values (bit k = channel FirstChannel+k) for a range, clamped to the stored samples.
        /// </summary>
        public ushort[] GetSampleValues(long firstSample, int count)
        {
            long n = ClampCount(firstSample, count);
            var result = new ushort[n];
            uint mask = SampleMask;
            int c = ChannelCount;
            ForEachChunk(firstSample, n, (buf, offset, samples, dest) =>
            {
                int wordIdx = 0;
                uint word = BinaryPrimitives.ReadUInt32LittleEndian(buf);
                int slot = offset;
                for (int i = 0; i < samples; i++)
                {
                    if (slot == SamplesPerWord)
                    {
                        slot = 0;
                        wordIdx++;
                        word = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(wordIdx * 4));
                    }
                    result[dest + i] = (ushort)((word >> (slot * c)) & mask);
                    slot++;
                }
            });
            return result;
        }

        /// <summary>
        /// Returns per-channel sample arrays (one byte 0/1 per sample, the app's AnalyzerChannel.Samples format)
        /// for a range, clamped to the stored samples. result[k] = channel FirstChannel+k.
        /// </summary>
        public byte[][] GetSamples(long firstSample, int count)
        {
            long n = ClampCount(firstSample, count);
            var result = new byte[ChannelCount][];
            for (int k = 0; k < ChannelCount; k++)
                result[k] = new byte[n];

            int c = ChannelCount;
            ForEachChunk(firstSample, n, (buf, offset, samples, dest) =>
            {
                int wordIdx = 0;
                uint word = BinaryPrimitives.ReadUInt32LittleEndian(buf) >> (offset * c);
                int slot = offset;
                for (int i = 0; i < samples; i++)
                {
                    if (slot == SamplesPerWord)
                    {
                        slot = 0;
                        wordIdx++;
                        word = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(wordIdx * 4));
                    }
                    long d = dest + i;
                    for (int k = 0; k < c; k++)
                        result[k][d] = (byte)((word >> k) & 1);
                    word >>= c;
                    slot++;
                }
            });
            return result;
        }

        /// <summary>Returns the samples of one channel (index 0..ChannelCount-1) for a range.</summary>
        public byte[] GetChannelSamples(int channelIndex, long firstSample, int count)
        {
            if (channelIndex < 0 || channelIndex >= ChannelCount)
                throw new ArgumentOutOfRangeException(nameof(channelIndex));

            long n = ClampCount(firstSample, count);
            var result = new byte[n];
            int c = ChannelCount;
            ForEachChunk(firstSample, n, (buf, offset, samples, dest) =>
            {
                int wordIdx = 0;
                uint word = BinaryPrimitives.ReadUInt32LittleEndian(buf) >> (offset * c + channelIndex);
                int slot = offset;
                for (int i = 0; i < samples; i++)
                {
                    if (slot == SamplesPerWord)
                    {
                        slot = 0;
                        wordIdx++;
                        word = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(wordIdx * 4)) >> channelIndex;
                    }
                    result[dest + i] = (byte)(word & 1);
                    word >>= c;
                    slot++;
                }
            });
            return result;
        }

        /// <summary>
        /// Decimated view for drawing: splits [startSample, endSample) into `columns` buckets and reports, per channel and bucket,
        /// whether the channel was low (bit 0) and/or high (bit 1) inside the bucket. 0 = no data.
        /// dest layout: dest[channel * columns + column]. Cost is proportional to the sample range (word-wise OR/AND).
        /// </summary>
        public void GetActivity(long startSample, long endSample, int columns, byte[] dest)
        {
            int c = ChannelCount;
            if (dest.Length < c * columns)
                throw new ArgumentException("Destination too small", nameof(dest));

            Array.Clear(dest, 0, c * columns);

            long total = SampleCount;
            if (columns <= 0 || endSample <= startSample)
                return;

            long dataStart = Math.Max(0, startSample);
            long dataEnd = Math.Min(total, endSample);
            if (dataEnd <= dataStart)
                return;

            double samplesPerColumn = (double)(endSample - startSample) / columns;
            int spw = SamplesPerWord;
            uint sMask = SampleMask;

            //Per channel masks selecting that channel's bit in every slot of a word
            uint[] chanMasks = new uint[c];
            for (int k = 0; k < c; k++)
                for (int s = 0; s < spw; s++)
                    chanMasks[k] |= 1u << (s * c + k);

            //Bounded read: at most ~32 MB of packed data per call
            const long MaxBytes = 32L << 20;
            if ((dataEnd - dataStart) / spw * 4 > MaxBytes)
                dataStart = dataEnd - MaxBytes / 4 * spw;

            byte[] buffer = ArrayPool<byte>.Shared.Rent((int)((dataEnd - dataStart) / spw + 2) * 4);
            try
            {
                ReadWords(dataStart, dataEnd - dataStart, buffer, out _);
                long baseWord = dataStart / spw;

                int firstCol = (int)Math.Max(0, Math.Floor((dataStart - startSample) / samplesPerColumn) - 2);
                for (int col = firstCol; col < columns; col++)
                {
                    long s0 = startSample + (long)Math.Ceiling(col * samplesPerColumn);
                    long s1 = startSample + (long)Math.Ceiling((col + 1) * samplesPerColumn);
                    if (s1 <= s0) s1 = s0 + 1;
                    if (s0 < dataStart) s0 = dataStart;
                    if (s1 > dataEnd) s1 = dataEnd;
                    if (s0 >= s1)
                    {
                        if (s0 >= dataEnd) break;
                        continue;
                    }

                    uint orAcc = 0, andAcc = 0xFFFFFFFF;
                    uint orPartial = 0, andPartial = sMask;
                    bool havePartial = false;
                    long s = s0;

                    //Leading partial word, per sample
                    while (s < s1 && (s % spw) != 0)
                    {
                        uint w = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan((int)(s / spw - baseWord) * 4));
                        uint v = (w >> (int)((s % spw) * c)) & sMask;
                        orPartial |= v; andPartial &= v; havePartial = true;
                        s++;
                    }

                    //Full words
                    bool haveFull = false;
                    while (s + spw <= s1)
                    {
                        uint w = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan((int)(s / spw - baseWord) * 4));
                        orAcc |= w; andAcc &= w; haveFull = true;
                        s += spw;
                    }

                    //Trailing partial word
                    while (s < s1)
                    {
                        uint w = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan((int)(s / spw - baseWord) * 4));
                        uint v = (w >> (int)((s % spw) * c)) & sMask;
                        orPartial |= v; andPartial &= v; havePartial = true;
                        s++;
                    }

                    for (int k = 0; k < c; k++)
                    {
                        byte flags = 0;
                        if (haveFull)
                        {
                            if ((orAcc & chanMasks[k]) != 0) flags |= 2;
                            if ((andAcc & chanMasks[k]) != chanMasks[k]) flags |= 1;
                        }
                        if (havePartial)
                        {
                            if ((orPartial & (1u << k)) != 0) flags |= 2;
                            if ((andPartial & (1u << k)) == 0) flags |= 1;
                        }
                        dest[k * columns + col] = flags;
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        #endregion

        #region Conversion and export

        /// <summary>
        /// Default maximum number of samples converted into a CaptureSession (the regular viewer and decoders keep one byte
        /// per sample per channel in memory).
        /// </summary>
        public const int DefaultMaxConvertSamples = 10_000_000;

        /// <summary>
        /// Converts a window of the stream into the app's regular capture representation.
        /// </summary>
        public CaptureSession ToCaptureSession(long firstSample, int count, string[]? channelNames = null)
        {
            var samples = GetSamples(firstSample, count);
            int n = samples.Length > 0 ? samples[0].Length : 0;

            var channels = new AnalyzerChannel[ChannelCount];
            for (int k = 0; k < ChannelCount; k++)
            {
                channels[k] = new AnalyzerChannel
                {
                    ChannelNumber = FirstChannel + k,
                    ChannelName = channelNames != null && k < channelNames.Length && !string.IsNullOrWhiteSpace(channelNames[k]) ? channelNames[k] : "",
                    Samples = samples[k]
                };
            }

            return new CaptureSession
            {
                Frequency = Frequency,
                PreTriggerSamples = 0,
                PostTriggerSamples = n,
                LoopCount = 0,
                MeasureBursts = false,
                TriggerType = TriggerType.Edge,
                TriggerChannel = FirstChannel,
                CaptureChannels = channels
            };
        }

        /// <summary>
        /// Writes the raw packed data (protocol word format, truncated to SampleCount) to `path` and a JSON description
        /// next to it (`path` + ".json").
        /// </summary>
        public void SaveRaw(string path)
        {
            long total = SampleCount;
            long bytes = (total + SamplesPerWord - 1) / SamplesPerWord * 4;

            using (var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
                try
                {
                    long done = 0;
                    while (done < bytes)
                    {
                        int n = (int)Math.Min(buffer.Length, bytes - done);
                        int read;
                        lock (sync)
                        {
                            file.Flush();
                            read = RandomAccess.Read(file.SafeFileHandle, buffer.AsSpan(0, n), done);
                        }
                        if (read <= 0)
                            break;
                        output.Write(buffer, 0, read);
                        done += read;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            var meta = new StreamRawFileInfo
            {
                FirstChannel = FirstChannel,
                ChannelCount = ChannelCount,
                Frequency = Frequency,
                TotalSamples = total,
                TestPattern = TestPattern,
                StartTime = StartTime,
                EndReason = IsCompleted ? EndReason.ToString() : null,
                Format = "Little-endian 32-bit words, 32/ChannelCount samples per word, earliest sample in the least significant bits; bit k of a sample = channel FirstChannel+k (0-based, channel 0 = GPIO2). Last word may contain padding beyond TotalSamples."
            };

            File.WriteAllText(path + ".json", JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }));
        }

        #endregion

        public void Dispose()
        {
            lock (sync)
            {
                if (disposed)
                    return;
                disposed = true;
                try { file.Dispose(); } catch { }
            }
        }
    }

    public class StreamRawFileInfo
    {
        public int FirstChannel { get; set; }
        public int ChannelCount { get; set; }
        public int Frequency { get; set; }
        public long TotalSamples { get; set; }
        public bool TestPattern { get; set; }
        public DateTime StartTime { get; set; }
        public string? EndReason { get; set; }
        public string? Format { get; set; }
    }
}
