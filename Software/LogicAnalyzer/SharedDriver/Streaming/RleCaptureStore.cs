using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace SharedDriver
{
    /// <summary>
    /// Disk-backed storage of an RLE (change-only) stream. Runs are appended to a temp file as 32-bit records in the
    /// device format (value in the low ChannelCount bits, length-1 above; first-run correction already applied, runs
    /// longer than one record split into consecutive records with the same value). Cost is proportional to the number
    /// of changes: hours of idle signal take a few bytes.
    ///
    /// Index: every <see cref="BlockRecords"/> records a checkpoint holds the start sample of the block and the OR/AND
    /// of the values in the block, so a sample index is found by binary search and a decimated activity view over a long
    /// range combines whole blocks without reading them.
    ///
    /// The last run is kept open in memory (a run split across packets is merged), it is written when the value changes
    /// or the stream completes.
    /// </summary>
    public sealed class RleCaptureStore : StreamStoreBase, IStreamRunSink
    {
        /// <summary>Records per index block.</summary>
        public const int BlockRecords = 1024;
        const int BlockBytes = BlockRecords * 4;
        /// <summary>Host-side latency margin used to extrapolate the live position.</summary>
        const double LiveLatencySeconds = 0.05;

        readonly long maxRecordLength;
        //Index (one entry per block, the last may be partial)
        readonly List<long> blockStart = new List<long>();
        readonly List<uint> blockOr = new List<uint>();
        readonly List<uint> blockAnd = new List<uint>();

        long recordCount;          //records written to the file
        long committedSamples;     //samples covered by the written records
        //Open (last) run
        bool tailOpen;
        uint tailValue;
        long tailLength;

        readonly byte[] writeBuffer = new byte[64 * 1024];
        int writeLen;

        //Small read cache of complete blocks
        readonly Dictionary<int, uint[]> blockCache = new Dictionary<int, uint[]>();
        readonly Queue<int> cacheOrder = new Queue<int>();
        const int CacheBlocks = 64;
        //The last (still growing) block, valid while its record count is unchanged
        int partialBlock = -1;
        uint[]? partialRecords;

        public override StreamMode Mode => StreamMode.Rle;
        public override long ByteCount => Interlocked.Read(ref recordCount) * 4;
        public override long RecordCount => Interlocked.Read(ref recordCount);
        /// <summary>Number of runs (adjacent records with the same value count once), including the open one.</summary>
        public long RunCount { get; private set; }

        public RleCaptureStore(StreamSession Session, string? TempDirectory = null) : base(Session, TempDirectory, "rle")
        {
            maxRecordLength = StreamReceiver.MaxRecordLength(ChannelCount);
        }

        #region Sinks

        public void OnRuns(ReadOnlySpan<StreamRun> runs, long firstSampleIndex)
        {
            lock (sync)
            {
                if (disposed || IsCompleted)
                    return;

                if (firstSampleIndex != sampleCount)
                    throw new InvalidOperationException($"Non contiguous runs: expected {sampleCount}, got {firstSampleIndex}");

                long added = 0;
                foreach (var run in runs)
                {
                    AppendRun(run.Value & SampleMask, run.Length);
                    added += run.Length;
                }

                FlushWriteBuffer();
                Interlocked.Exchange(ref sampleCount, firstSampleIndex + added);
            }
        }

        /// <summary>Packed samples (e.g. a raw stream stored as runs): converted to runs.</summary>
        public override void OnSamples(ReadOnlySpan<byte> packedWords, long firstSampleIndex, int count)
        {
            lock (sync)
            {
                if (disposed || IsCompleted)
                    return;

                if (firstSampleIndex != sampleCount)
                    throw new InvalidOperationException($"Non contiguous samples: expected {sampleCount}, got {firstSampleIndex}");

                int c = ChannelCount, spw = 32 / c;
                uint mask = SampleMask;
                int remaining = count;
                for (int w = 0; w * 4 < packedWords.Length && remaining > 0; w++)
                {
                    uint word = BinaryPrimitives.ReadUInt32LittleEndian(packedWords.Slice(w * 4));
                    for (int s = 0; s < spw && remaining > 0; s++, remaining--)
                        AppendRun((word >> (s * c)) & mask, 1);
                }

                FlushWriteBuffer();
                Interlocked.Exchange(ref sampleCount, firstSampleIndex + count);
            }
        }

        void AppendRun(uint value, long length)
        {
            if (length <= 0)
                return;

            if (tailOpen && tailValue == value)
            {
                tailLength += length;
                return;
            }

            if (tailOpen)
                CommitTail();

            tailOpen = true;
            tailValue = value;
            tailLength = length;
            RunCount++;
        }

        void CommitTail()
        {
            long left = tailLength;
            while (left > 0)
            {
                long len = Math.Min(left, maxRecordLength);
                WriteRecord(StreamReceiver.EncodeRecord(tailValue, len, ChannelCount), tailValue, len);
                left -= len;
            }
            tailOpen = false;
            tailLength = 0;
        }

        void WriteRecord(uint record, uint value, long length)
        {
            if (recordCount % BlockRecords == 0)
            {
                blockStart.Add(committedSamples);
                blockOr.Add(0);
                blockAnd.Add(SampleMask);
            }

            int b = blockStart.Count - 1;
            blockOr[b] |= value;
            blockAnd[b] &= value;

            BinaryPrimitives.WriteUInt32LittleEndian(writeBuffer.AsSpan(writeLen), record);
            writeLen += 4;
            if (writeLen == writeBuffer.Length)
                FlushWriteBuffer();

            committedSamples += length;
            Interlocked.Increment(ref recordCount);
        }

        void FlushWriteBuffer()
        {
            if (writeLen == 0)
                return;
            file.Write(writeBuffer, 0, writeLen);
            writeLen = 0;
        }

        protected override void Truncate(long totalSamples)
        {
            //Only the open run can be cut (the device never reports fewer samples than the closed runs cover)
            if (tailOpen && totalSamples >= committedSamples)
            {
                tailLength = totalSamples - committedSamples;
                if (tailLength == 0)
                {
                    tailOpen = false;
                    RunCount--;
                }
                Interlocked.Exchange(ref sampleCount, totalSamples);
                return;
            }

            //Rare: rebuild everything up to totalSamples
            FlushWriteBuffer();
            file.Flush();
            var keep = new List<StreamRun>();
            VisitRecordsLocked(0, totalSamples, (v, s, l) => keep.Add(new StreamRun(v, l)));
            file.SetLength(0);
            blockStart.Clear(); blockOr.Clear(); blockAnd.Clear();
            blockCache.Clear(); cacheOrder.Clear();
            partialBlock = -1; partialRecords = null;
            Interlocked.Exchange(ref recordCount, 0);
            committedSamples = 0;
            tailOpen = false;
            RunCount = 0;
            foreach (var r in keep)
                AppendRun(r.Value, r.Length);
            FlushWriteBuffer();
            Interlocked.Exchange(ref sampleCount, totalSamples);
        }

        protected override void FinishWriting()
        {
            if (tailOpen)
                CommitTail();
            FlushWriteBuffer();
            try { file.Flush(); } catch { }
        }

        #endregion

        public override long GetLiveSampleCount()
        {
            return Math.Max(SampleCount, EstimateDeviceSamples(LiveLatencySeconds));
        }

        #region Reading

        /// <summary>Reads the records of block b (complete blocks are cached). Must hold the lock.</summary>
        uint[] ReadBlockLocked(int b)
        {
            if (blockCache.TryGetValue(b, out var cached))
                return cached;

            long first = (long)b * BlockRecords;
            int n = (int)Math.Min(BlockRecords, recordCount - first);
            if (b == partialBlock && n == partialRecords?.Length)
                return partialRecords;
            var records = new uint[Math.Max(0, n)];
            if (n > 0)
            {
                FlushWriteBuffer();
                file.Flush();
                byte[] buf = ArrayPool<byte>.Shared.Rent(n * 4);
                try
                {
                    int read = 0;
                    while (read < n * 4)
                    {
                        int r = RandomAccess.Read(file.SafeFileHandle, buf.AsSpan(read, n * 4 - read), first * 4 + read);
                        if (r <= 0)
                            throw new IOException("Unexpected end of the RLE temp file");
                        read += r;
                    }
                    for (int i = 0; i < n; i++)
                        records[i] = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(i * 4));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buf);
                }
            }

            if (n < BlockRecords)
            {
                partialBlock = b;
                partialRecords = records;
            }
            else
            {
                blockCache[b] = records;
                cacheOrder.Enqueue(b);
                if (cacheOrder.Count > CacheBlocks)
                    blockCache.Remove(cacheOrder.Dequeue());
            }

            return records;
        }

        /// <summary>Block containing a sample index (sample must be below committedSamples). Must hold the lock.</summary>
        int FindBlock(long sample)
        {
            int lo = 0, hi = blockStart.Count - 1;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (blockStart[mid] <= sample) lo = mid; else hi = mid - 1;
            }
            return lo;
        }

        long BlockEnd(int b) => b + 1 < blockStart.Count ? blockStart[b + 1] : committedSamples;

        /// <summary>
        /// Visits records/tail overlapping [from, to), clipped, NOT merged (adjacent records may share a value).
        /// Must hold the lock.
        /// </summary>
        void VisitRecordsLocked(long from, long to, StreamRunVisitor visitor)
        {
            if (to <= from)
                return;

            int c = ChannelCount;
            uint mask = SampleMask;

            if (from < committedSamples && blockStart.Count > 0)
            {
                int b = FindBlock(from);
                for (; b < blockStart.Count && blockStart[b] < to; b++)
                {
                    var records = ReadBlockLocked(b);
                    long pos = blockStart[b];
                    for (int i = 0; i < records.Length && pos < to; i++)
                    {
                        uint w = records[i];
                        long len = (long)(w >> c) + 1;
                        long end = pos + len;
                        if (end > from)
                        {
                            long s = Math.Max(pos, from);
                            long e = Math.Min(end, to);
                            visitor(w & mask, s, e - s);
                        }
                        pos = end;
                    }
                }
            }

            if (tailOpen)
            {
                long s = Math.Max(committedSamples, from);
                long e = Math.Min(committedSamples + tailLength, to);
                if (e > s)
                    visitor(tailValue, s, e - s);
            }
        }

        /// <summary>Visits runs in [from, to) block by block (lock taken per block so the writer is not blocked long).</summary>
        void VisitRecords(long from, long to, StreamRunVisitor visitor)
        {
            const long Step = 1L << 62;
            //Collect per block under lock, then call the visitor outside the lock
            long pos = from;
            var pending = new List<(uint v, long s, long l)>(BlockRecords + 1);
            while (pos < to)
            {
                pending.Clear();
                long next;
                lock (sync)
                {
                    if (disposed)
                        throw new ObjectDisposedException(nameof(RleCaptureStore));

                    if (pos < committedSamples && blockStart.Count > 0)
                    {
                        int b = FindBlock(pos);
                        long blockEnd = Math.Min(BlockEnd(b), to);
                        VisitRecordsLocked(pos, blockEnd, (v, s, l) => pending.Add((v, s, l)));
                        next = blockEnd;
                    }
                    else
                    {
                        VisitRecordsLocked(pos, to, (v, s, l) => pending.Add((v, s, l)));
                        next = Step;
                    }
                }

                foreach (var r in pending)
                    visitor(r.v, r.s, r.l);

                if (next <= pos)
                    break;
                pos = next;
            }
        }

        public override void ForEachRun(long firstSample, long count, StreamRunVisitor visitor)
        {
            long n = ClampCount(firstSample, count);
            if (n == 0)
                return;

            bool have = false;
            uint curV = 0;
            long curS = 0, curL = 0;

            VisitRecords(firstSample, firstSample + n, (v, s, l) =>
            {
                if (have && v == curV)
                {
                    curL += l;
                    return;
                }
                if (have)
                    visitor(curV, curS, curL);
                have = true;
                curV = v; curS = s; curL = l;
            });

            if (have)
                visitor(curV, curS, curL);
        }

        public override int GetSample(long index)
        {
            if (ClampCount(index, 1) == 0)
                throw new ArgumentOutOfRangeException(nameof(index));

            int result = 0;
            VisitRecords(index, index + 1, (v, s, l) => result = (int)v);
            return result;
        }

        public override ushort[] GetSampleValues(long firstSample, int count)
        {
            long n = ClampCount(firstSample, count);
            var result = new ushort[n];
            VisitRecords(firstSample, firstSample + n, (v, s, l) =>
                Array.Fill(result, (ushort)v, (int)(s - firstSample), (int)l));
            return result;
        }

        public override byte[][] GetSamples(long firstSample, int count)
        {
            long n = ClampCount(firstSample, count);
            int c = ChannelCount;
            var result = new byte[c][];
            for (int k = 0; k < c; k++)
                result[k] = new byte[n];

            VisitRecords(firstSample, firstSample + n, (v, s, l) =>
            {
                int off = (int)(s - firstSample);
                for (int k = 0; k < c; k++)
                    if (((v >> k) & 1) != 0)
                        Array.Fill(result[k], (byte)1, off, (int)l);
            });
            return result;
        }

        public override byte[] GetChannelSamples(int channelIndex, long firstSample, int count)
        {
            if (channelIndex < 0 || channelIndex >= ChannelCount)
                throw new ArgumentOutOfRangeException(nameof(channelIndex));

            long n = ClampCount(firstSample, count);
            var result = new byte[n];
            VisitRecords(firstSample, firstSample + n, (v, s, l) =>
            {
                if (((v >> channelIndex) & 1) != 0)
                    Array.Fill(result, (byte)1, (int)(s - firstSample), (int)l);
            });
            return result;
        }

        /// <summary>
        /// Per column activity. Whole blocks inside a column use the block OR/AND masks; partially covered blocks are read.
        /// Cost: O(columns + blocks in range + 2 block reads per column).
        /// </summary>
        public override void GetActivity(long startSample, long endSample, int columns, byte[] dest)
        {
            int c = ChannelCount;
            if (dest.Length < c * columns)
                throw new ArgumentException("Destination too small", nameof(dest));

            Array.Clear(dest, 0, c * columns);

            if (columns <= 0 || endSample <= startSample)
                return;

            double samplesPerColumn = (double)(endSample - startSample) / columns;
            uint mask = SampleMask;

            lock (sync)
            {
                if (disposed)
                    throw new ObjectDisposedException(nameof(RleCaptureStore));

                long total = sampleCount;
                long dataStart = Math.Max(0, startSample);
                long dataEnd = Math.Min(total, endSample);
                if (dataEnd <= dataStart)
                    return;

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

                    uint orAcc = 0, andAcc = mask;
                    bool any = false;
                    long pos = s0;

                    if (pos < committedSamples && blockStart.Count > 0)
                    {
                        int b = FindBlock(pos);
                        while (b < blockStart.Count && pos < s1 && pos < committedSamples)
                        {
                            long bs = blockStart[b], be = BlockEnd(b);
                            //Whole block inside the column, or a block at most half as wide as the column (at most 1/2 of
                            //a column of error at its boundaries, below a pixel): use the block masks without reading it
                            if ((bs >= pos && be <= s1) || (be - bs) * 2 <= samplesPerColumn)
                            {
                                orAcc |= blockOr[b];
                                andAcc &= blockAnd[b];
                                any = true;
                            }
                            else
                            {
                                long to = Math.Min(be, s1);
                                uint o = 0, a = mask;
                                bool got = false;
                                VisitBlockRange(b, pos, to, ref o, ref a, ref got);
                                if (got) { orAcc |= o; andAcc &= a; any = true; }
                            }
                            pos = be;
                            b++;
                        }
                    }

                    if (pos < s1 && tailOpen && s1 > committedSamples)
                    {
                        orAcc |= tailValue;
                        andAcc &= tailValue;
                        any = true;
                    }

                    if (!any)
                        continue;

                    for (int k = 0; k < c; k++)
                    {
                        byte flags = 0;
                        if (((orAcc >> k) & 1) != 0) flags |= 2;
                        if (((andAcc >> k) & 1) == 0) flags |= 1;
                        dest[k * columns + col] = flags;
                    }
                }
            }
        }

        void VisitBlockRange(int b, long from, long to, ref uint orAcc, ref uint andAcc, ref bool any)
        {
            var records = ReadBlockLocked(b);
            int c = ChannelCount;
            uint mask = SampleMask;
            long pos = blockStart[b];
            for (int i = 0; i < records.Length && pos < to; i++)
            {
                uint w = records[i];
                long end = pos + (long)(w >> c) + 1;
                if (end > from)
                {
                    uint v = w & mask;
                    orAcc |= v;
                    andAcc &= v;
                    any = true;
                }
                pos = end;
            }
        }

        #endregion

        #region Edge search

        public override long FindNextEdge(long from, uint channelMask)
        {
            uint mask = channelMask & SampleMask;
            if (mask == 0)
                return -1;
            if (from < 0)
                from = 0;

            lock (sync)
            {
                if (disposed)
                    throw new ObjectDisposedException(nameof(RleCaptureStore));

                if (from >= sampleCount - 1)
                    return -1;

                int c = ChannelCount;
                bool haveT = false;
                uint t = 0;

                if (from < committedSamples && blockStart.Count > 0)
                {
                    for (int b = FindBlock(from); b < blockStart.Count; b++)
                    {
                        //Block where the channels stay at the current level: skip without reading it
                        if (haveT && ((blockOr[b] ^ blockAnd[b]) & mask) == 0 && (blockAnd[b] & mask) == t)
                            continue;

                        var records = ReadBlockLocked(b);
                        long pos = blockStart[b];
                        for (int i = 0; i < records.Length; i++)
                        {
                            uint w = records[i];
                            long end = pos + (long)(w >> c) + 1;
                            if (end > from)
                            {
                                uint v = w & mask;
                                if (!haveT) { t = v; haveT = true; }
                                else if (v != t) return pos;
                            }
                            pos = end;
                        }
                    }
                }

                if (tailOpen && committedSamples + tailLength > from)
                {
                    uint v = tailValue & mask;
                    if (haveT && v != t && committedSamples > from)
                        return committedSamples;
                }

                return -1;
            }
        }

        public override long FindPreviousEdge(long from, uint channelMask)
        {
            uint mask = channelMask & SampleMask;
            if (mask == 0)
                return -1;

            lock (sync)
            {
                if (disposed)
                    throw new ObjectDisposedException(nameof(RleCaptureStore));

                from = Math.Min(from, sampleCount);
                if (from < 2)
                    return -1;

                long q = from - 1; //the edge must lie at or before q
                int c = ChannelCount;
                bool haveU = false;
                uint u = 0;

                if (tailOpen && q >= committedSamples)
                {
                    u = tailValue & mask;
                    haveU = true;
                    q = committedSamples - 1;
                    if (q < 0)
                        return -1;
                }

                if (blockStart.Count == 0)
                    return -1;

                long[] starts = new long[BlockRecords];
                for (int b = FindBlock(q); b >= 0; b--)
                {
                    if (haveU && ((blockOr[b] ^ blockAnd[b]) & mask) == 0 && (blockAnd[b] & mask) == u)
                        continue;

                    var records = ReadBlockLocked(b);
                    long pos = blockStart[b];
                    for (int i = 0; i < records.Length; i++)
                    {
                        starts[i] = pos;
                        pos += (long)(records[i] >> c) + 1;
                    }

                    for (int i = records.Length - 1; i >= 0; i--)
                    {
                        if (starts[i] > q)
                            continue;
                        uint v = records[i] & mask;
                        long end = starts[i] + (long)(records[i] >> c) + 1;
                        if (!haveU) { u = v; haveU = true; }
                        else if (v != u) return end;
                    }
                }

                return -1;
            }
        }

        #endregion

        #region Export

        /// <summary>
        /// Writes the runs as 32-bit little-endian records (device RLE format, first-run correction applied, long runs split)
        /// to `path` and a JSON description to `path` + ".json".
        /// </summary>
        public override void SaveRaw(string path)
        {
            long records;
            long total;
            uint tailV = 0;
            long tailL = 0;
            bool tail;

            lock (sync)
            {
                FlushWriteBuffer();
                file.Flush();
                records = recordCount;
                total = sampleCount;
                tail = tailOpen;
                tailV = tailValue;
                tailL = tailLength;
            }

            long written = 0;
            using (var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
                try
                {
                    long bytes = records * 4, done = 0;
                    while (done < bytes)
                    {
                        int n = (int)Math.Min(buffer.Length, bytes - done);
                        int read;
                        lock (sync)
                        {
                            if (disposed)
                                throw new ObjectDisposedException(nameof(RleCaptureStore));
                            read = RandomAccess.Read(file.SafeFileHandle, buffer.AsSpan(0, n), done);
                        }
                        if (read <= 0)
                            throw new IOException("Unexpected end of the RLE temp file");
                        output.Write(buffer, 0, read);
                        done += read;
                    }
                    written = records;

                    if (tail)
                    {
                        var rec = new byte[4];
                        long left = tailL;
                        while (left > 0)
                        {
                            long len = Math.Min(left, maxRecordLength);
                            BinaryPrimitives.WriteUInt32LittleEndian(rec, StreamReceiver.EncodeRecord(tailV, len, ChannelCount));
                            output.Write(rec);
                            written++;
                            left -= len;
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            var info = BuildFileInfo(total, $"RLE: little-endian 32-bit records, one per run: value = w & ((1 << ChannelCount) - 1) (bit k = channel FirstChannel+k, 0-based, channel 0 = GPIO2), length = (w >> ChannelCount) + 1 samples. Runs are contiguous from sample 0 (the device's virtual first sample is already removed); a run longer than 2^(32-ChannelCount) samples is split into consecutive records with the same value. Sum of lengths = TotalSamples. Sample rate = SysClockHz / CyclesPerSample.");
            info.RecordCount = written;
            WriteFileInfo(path, info);
        }

        #endregion
    }
}
