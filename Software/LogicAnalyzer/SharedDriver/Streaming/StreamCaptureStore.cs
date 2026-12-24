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

        /// <summary>Words per index block: the index keeps the OR and AND of the packed words of every block.</summary>
        public const int IndexWords = 1024;
        readonly System.Collections.Generic.List<uint> indexOr = new System.Collections.Generic.List<uint>();
        readonly System.Collections.Generic.List<uint> indexAnd = new System.Collections.Generic.List<uint>();
        //Small cache of complete blocks (words), the growing last block is re-read
        readonly System.Collections.Generic.Dictionary<long, uint[]> blockCache = new System.Collections.Generic.Dictionary<long, uint[]>();
        readonly System.Collections.Generic.Queue<long> cacheOrder = new System.Collections.Generic.Queue<long>();
        const int CacheBlocks = 256;
        readonly uint[] chanMasks;

        public override StreamMode Mode => StreamMode.Raw;
        public int SamplesPerWord { get; }
        public override long ByteCount => Interlocked.Read(ref writtenBytes);
        public override long RecordCount => ByteCount / 4;

        public StreamCaptureStore(StreamSession Session, string? TempDirectory = null) : base(Session, TempDirectory, "bin")
        {
            SamplesPerWord = 32 / ChannelCount;
            chanMasks = new uint[ChannelCount];
            for (int k = 0; k < ChannelCount; k++)
                for (int slot = 0; slot < SamplesPerWord; slot++)
                    chanMasks[k] |= 1u << (slot * ChannelCount + k);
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

                //Index: OR/AND of the words of each block (slots past the valid samples do not count)
                long word = writtenBytes / 4;
                int words = packedWords.Length / 4;
                for (int i = 0; i < words; i++, word++)
                {
                    uint w = BinaryPrimitives.ReadUInt32LittleEndian(packedWords.Slice(i * 4));
                    int valid = (int)Math.Min(SamplesPerWord, (long)sampleCount - (long)i * SamplesPerWord);
                    if (valid <= 0)
                        break;
                    AddToIndex(word, NeutralizePadding(w, valid));
                }

                Interlocked.Add(ref writtenBytes, packedWords.Length);
                Interlocked.Exchange(ref this.sampleCount, firstSampleIndex + sampleCount);
            }
        }

        /// <summary>Replaces the slots from `valid` on with the last valid sample, so they do not change the OR/AND.</summary>
        uint NeutralizePadding(uint w, int valid)
        {
            if (valid >= SamplesPerWord)
                return w;
            int c = ChannelCount;
            uint last = (w >> ((valid - 1) * c)) & SampleMask;
            for (int slot = valid; slot < SamplesPerWord; slot++)
                w = (w & ~(SampleMask << (slot * c))) | (last << (slot * c));
            return w;
        }

        void AddToIndex(long word, uint w)
        {
            if (word % IndexWords == 0)
            {
                indexOr.Add(w);
                indexAnd.Add(w);
            }
            else
            {
                int b = indexOr.Count - 1;
                indexOr[b] |= w;
                indexAnd[b] &= w;
            }
        }

        protected override void Truncate(long totalSamples)
        {
            Interlocked.Exchange(ref sampleCount, totalSamples);

            //Rebuild the index from the block holding the new end (the samples after it no longer count)
            int spw = SamplesPerWord;
            long words = (totalSamples + spw - 1) / spw;
            long firstBlock = Math.Max(0, words - 1) / IndexWords;
            if (firstBlock >= indexOr.Count)
                return;
            indexOr.RemoveRange((int)firstBlock, indexOr.Count - (int)firstBlock);
            indexAnd.RemoveRange((int)firstBlock, indexAnd.Count - (int)firstBlock);
            blockCache.Clear();
            cacheOrder.Clear();
            file.Flush();
            var buf = new byte[4];
            for (long w = firstBlock * IndexWords; w < words; w++)
            {
                RandomAccess.Read(file.SafeFileHandle, buf, w * 4);
                int valid = (int)Math.Min(spw, totalSamples - w * spw);
                AddToIndex(w, NeutralizePadding(BinaryPrimitives.ReadUInt32LittleEndian(buf), valid));
            }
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
        /// Words of index block b (complete blocks cached). Returns the words stored so far for the last block.
        /// </summary>
        uint[] ReadBlock(long b)
        {
            lock (sync)
            {
                if (disposed)
                    throw new ObjectDisposedException(nameof(StreamCaptureStore));

                if (blockCache.TryGetValue(b, out var cached))
                    return cached;

                long totalWords = writtenBytes / 4;
                long first = b * IndexWords;
                int n = (int)Math.Clamp(totalWords - first, 0, IndexWords);
                var words = new uint[n];
                if (n > 0)
                {
                    file.Flush();
                    byte[] buf = ArrayPool<byte>.Shared.Rent(n * 4);
                    try
                    {
                        int read = 0;
                        while (read < n * 4)
                        {
                            int r = RandomAccess.Read(file.SafeFileHandle, buf.AsSpan(read, n * 4 - read), first * 4 + read);
                            if (r <= 0)
                                throw new IOException("Unexpected end of the stream temp file");
                            read += r;
                        }
                        for (int i = 0; i < n; i++)
                            words[i] = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(i * 4));
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buf);
                    }
                }

                if (n == IndexWords)
                {
                    blockCache[b] = words;
                    cacheOrder.Enqueue(b);
                    if (cacheOrder.Count > CacheBlocks)
                        blockCache.Remove(cacheOrder.Dequeue());
                }
                return words;
            }
        }

        /// <summary>OR/AND of the packed words [w0, w1) (w1 &lt;= stored words). approx: partially covered blocks use the block masks.</summary>
        void AccumulateWords(long w0, long w1, bool approx, ref uint orAcc, ref uint andAcc)
        {
            while (w0 < w1)
            {
                long b = w0 / IndexWords;
                long bs = b * IndexWords, be = bs + IndexWords;
                long to = Math.Min(be, w1);
                bool whole = w0 == bs && be <= w1;
                if (whole || approx)
                {
                    lock (sync)
                    {
                        if (b < indexOr.Count && (whole || approx))
                        {
                            orAcc |= indexOr[(int)b];
                            andAcc &= indexAnd[(int)b];
                            w0 = to;
                            continue;
                        }
                    }
                }

                var words = ReadBlock(b);
                for (long w = w0; w < to && w - bs < words.Length; w++)
                {
                    uint v = words[w - bs];
                    orAcc |= v;
                    andAcc &= v;
                }
                w0 = to;
            }
        }

        /// <summary>One sample through the block cache.</summary>
        uint SampleFromBlocks(long s)
        {
            int spw = SamplesPerWord;
            long w = s / spw;
            var words = ReadBlock(w / IndexWords);
            int i = (int)(w % IndexWords);
            if (i >= words.Length)
                return 0;
            return (words[i] >> (int)((s % spw) * ChannelCount)) & SampleMask;
        }

        /// <summary>
        /// Decimated view for drawing: splits [startSample, endSample) into `columns` buckets and reports, per channel and bucket,
        /// whether the channel was low (bit 0) and/or high (bit 1) inside the bucket. 0 = no data.
        /// dest layout: dest[channel * columns + column]. Whole index blocks use the block OR/AND; blocks much narrower than
        /// a column are not read (at most 1/2 column of error at their boundaries), so the cost is bounded by the columns
        /// and the blocks in range, not by the samples.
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
            bool approx = (double)IndexWords * spw * 2 <= samplesPerColumn;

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
                bool havePartial = false, haveFull = false;
                long s = s0;

                if (approx)
                {
                    //Wide columns: whole words (at most one word of error), nothing read sample by sample
                    long wa = s0 / spw, wb = Math.Min((s1 + spw - 1) / spw, (dataEnd + spw - 1) / spw);
                    AccumulateWords(wa, wb, true, ref orAcc, ref andAcc);
                    haveFull = true;
                    s = s1;
                }

                //Leading partial word, per sample
                while (s < s1 && (s % spw) != 0)
                {
                    uint v = SampleFromBlocks(s);
                    orPartial |= v; andPartial &= v; havePartial = true;
                    s++;
                }

                //Full words
                long w0 = s / spw, w1 = s1 / spw;
                if (w1 > w0)
                {
                    AccumulateWords(w0, w1, approx, ref orAcc, ref andAcc);
                    haveFull = true;
                    s = w1 * spw;
                }

                //Trailing partial word
                while (s < s1)
                {
                    uint v = SampleFromBlocks(s);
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

        /// <summary>Value of the masked channels if they are constant in index block b, null otherwise.</summary>
        uint? ConstantInBlock(long b, uint mask)
        {
            uint o, a;
            lock (sync)
            {
                if (b >= indexOr.Count)
                    return null;
                o = indexOr[(int)b];
                a = indexAnd[(int)b];
            }

            uint v = 0;
            for (int k = 0; k < ChannelCount; k++)
            {
                if (((mask >> k) & 1) == 0)
                    continue;
                uint cm = chanMasks[k];
                if ((a & cm) == cm) v |= 1u << k;
                else if ((o & cm) != 0) return null;
            }
            return v;
        }

        public override long FindNextEdge(long from, uint channelMask)
        {
            uint mask = channelMask & SampleMask;
            long total = SampleCount;
            if (mask == 0)
                return -1;
            if (from < 0)
                from = 0;
            if (from >= total - 1)
                return -1;

            int spw = SamplesPerWord;
            long blockSamples = (long)IndexWords * spw;
            uint t = SampleFromBlocks(from) & mask;
            long s = from + 1;
            while (s < total)
            {
                long b = s / blockSamples;
                long blockEnd = Math.Min(total, (b + 1) * blockSamples);
                if (s == b * blockSamples && ConstantInBlock(b, mask) == t && blockEnd == (b + 1) * blockSamples)
                {
                    s = blockEnd;
                    continue;
                }

                var words = ReadBlock(b);
                long baseSample = b * blockSamples;
                for (; s < blockEnd; s++)
                {
                    long off = s - baseSample;
                    int wi = (int)(off / spw);
                    if (wi >= words.Length)
                        return -1;
                    uint v = (words[wi] >> (int)((off % spw) * ChannelCount)) & mask;
                    if (v != t)
                        return s;
                }
            }
            return -1;
        }

        public override long FindPreviousEdge(long from, uint channelMask)
        {
            uint mask = channelMask & SampleMask;
            long total = SampleCount;
            if (mask == 0)
                return -1;
            from = Math.Min(from, total);
            if (from < 2)
                return -1;

            int spw = SamplesPerWord;
            long blockSamples = (long)IndexWords * spw;
            //u = level at from-1; the edge is the end of the first earlier sample with another level
            uint u = SampleFromBlocks(from - 1) & mask;
            long s = from - 2;
            while (s >= 0)
            {
                long b = s / blockSamples;
                long baseSample = b * blockSamples;
                if (s == baseSample + blockSamples - 1 && ConstantInBlock(b, mask) == u)
                {
                    s = baseSample - 1;
                    continue;
                }

                var words = ReadBlock(b);
                for (; s >= baseSample; s--)
                {
                    long off = s - baseSample;
                    uint v = (words[(int)(off / spw)] >> (int)((off % spw) * ChannelCount)) & mask;
                    if (v != u)
                        return s + 1;
                }
            }
            return -1;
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
