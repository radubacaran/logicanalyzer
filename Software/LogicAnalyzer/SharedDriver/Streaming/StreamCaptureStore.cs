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
    public sealed class StreamCaptureStore : StreamStoreBase
    {
        long writtenBytes;      //bytes appended (some may still be in the FileStream buffer)

        public override StreamMode Mode => StreamMode.Raw;
        public int SamplesPerWord { get; }
        public override long ByteCount => Interlocked.Read(ref writtenBytes);
        public override long RecordCount => ByteCount / 4;

        public StreamCaptureStore(StreamSession Session, string? TempDirectory = null) : base(Session, TempDirectory, "bin")
        {
            SamplesPerWord = 32 / ChannelCount;
        }

        #region IStreamSink

        public override void OnSamples(ReadOnlySpan<byte> packedWords, long firstSampleIndex, int sampleCount)
        {
            lock (sync)
            {
                if (disposed || IsCompleted)
                    return;

                long expected = (writtenBytes / 4) * SamplesPerWord;
                if (firstSampleIndex != expected)
                    throw new InvalidOperationException($"Non contiguous samples: expected {expected}, got {firstSampleIndex}");

                file.Write(packedWords);
                Interlocked.Add(ref writtenBytes, packedWords.Length);
                Interlocked.Exchange(ref this.sampleCount, firstSampleIndex + sampleCount);
            }
        }

        protected override void Truncate(long totalSamples)
        {
            Interlocked.Exchange(ref sampleCount, totalSamples);
        }

        protected override void FinishWriting()
        {
            try { file.Flush(); } catch { }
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
        public override int GetSample(long index)
        {
            if (ClampCount(index, 1) == 0)
                throw new ArgumentOutOfRangeException(nameof(index));

            byte[] buffer = new byte[4];
            ReadWords(index, 1, buffer, out int offset);
            uint word = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
            return (int)((word >> (offset * ChannelCount)) & SampleMask);
        }

        /// <summary>
        /// Returns raw sample values (bit k = channel FirstChannel+k) for a range, clamped to the stored samples.
        /// </summary>
        public override ushort[] GetSampleValues(long firstSample, int count)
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
        public override byte[][] GetSamples(long firstSample, int count)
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
        public override byte[] GetChannelSamples(int channelIndex, long firstSample, int count)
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
        public override void GetActivity(long startSample, long endSample, int columns, byte[] dest)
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

        #region Runs and export

        public override void ForEachRun(long firstSample, long count, StreamRunVisitor visitor)
        {
            long n = ClampCount(firstSample, count);
            const int Chunk = 1 << 20;
            long runStart = firstSample;
            int last = -1;

            for (long done = 0; done < n; done += Chunk)
            {
                var values = GetSampleValues(firstSample + done, (int)Math.Min(Chunk, n - done));
                for (int i = 0; i < values.Length; i++)
                {
                    int v = values[i];
                    if (v == last)
                        continue;
                    long idx = firstSample + done + i;
                    if (last >= 0)
                        visitor((uint)last, runStart, idx - runStart);
                    last = v;
                    runStart = idx;
                }
            }

            if (last >= 0)
                visitor((uint)last, runStart, firstSample + n - runStart);
        }

        /// <summary>
        /// Writes the raw packed data (protocol word format, truncated to SampleCount) to `path` and a JSON description
        /// next to it (`path` + ".json").
        /// </summary>
        public override void SaveRaw(string path)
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

            WriteFileInfo(path, BuildFileInfo(total, "Little-endian 32-bit words, 32/ChannelCount samples per word, earliest sample in the least significant bits; bit k of a sample = channel FirstChannel+k (0-based, channel 0 = GPIO2). Last word may contain padding beyond TotalSamples. Sample rate = SysClockHz / CyclesPerSample."));
        }

        #endregion
    }
}
