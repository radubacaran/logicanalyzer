using SharedDriver;

namespace StreamingTests
{
    /// <summary>FindNextEdge / FindPreviousEdge and the decimated (approximate) activity, raw and RLE stores against brute force.</summary>
    public class EdgeSearchTests
    {
        static IStreamCaptureStore Build(bool rle, int c, IList<StreamRun> runs, bool complete = true)
        {
            var session = new StreamSession { ChannelCount = c, Frequency = 1_000_000, Mode = rle ? StreamMode.Rle : StreamMode.Raw };
            IStreamCaptureStore store = StreamStoreFactory.Create(session);
            store.OnRate(new StreamRate(200_000_000, 200));
            if (rle)
            {
                var rs = (RleCaptureStore)store;
                long pos = 0;
                for (int i = 0; i < runs.Count; i += 100)
                {
                    var chunk = runs.Skip(i).Take(100).ToArray();
                    rs.OnRuns(chunk, pos);
                    pos += chunk.Sum(r => r.Length);
                }
            }
            else
            {
                var values = Rle.Expand(runs);
                int spw = 32 / c;
                var payload = new byte[(values.Length + spw - 1) / spw * 4];
                for (int i = 0; i < values.Length; i++)
                {
                    int w = i / spw, slot = i % spw;
                    uint word = BitConverter.ToUInt32(payload, w * 4) | ((uint)values[i] << (slot * c));
                    BitConverter.GetBytes(word).CopyTo(payload, w * 4);
                }
                //Several calls, word aligned
                int chunkWords = 4099;
                for (int w = 0; w * 4 < payload.Length; w += chunkWords)
                {
                    int words = Math.Min(chunkWords, payload.Length / 4 - w);
                    long first = (long)w * spw;
                    int count = (int)Math.Min((long)words * spw, values.Length - first);
                    store.OnSamples(payload.AsSpan(w * 4, words * 4), first, count);
                }
            }
            if (complete)
                store.OnCompleted(StreamEndReason.HostStop, store.SampleCount, null);
            return store;
        }

        static long BruteNext(ushort[] v, long from, uint mask)
        {
            for (long s = Math.Max(1, from + 1); s < v.Length; s++)
                if (((v[s] ^ v[s - 1]) & mask) != 0)
                    return s;
            return -1;
        }

        static long BrutePrev(ushort[] v, long from, uint mask)
        {
            for (long s = Math.Min(from - 1, v.Length - 1); s >= 1; s--)
                if (((v[s] ^ v[s - 1]) & mask) != 0)
                    return s;
            return -1;
        }

        /// <summary>Bursts of edges separated by long idle stretches (several index blocks skipped).</summary>
        static List<StreamRun> Bursty(int seed, int c)
        {
            var rnd = new Random(seed);
            uint mask = (1u << c) - 1;
            var runs = new List<StreamRun>();
            uint v = 0;
            for (int burst = 0; burst < 12; burst++)
            {
                runs.Add(new StreamRun(v, 1 + rnd.Next(50_000, 400_000)));
                for (int i = 0; i < 1500; i++)
                {
                    //Mostly channel 0, sometimes the top channel only
                    v ^= rnd.Next(5) == 0 ? (1u << (c - 1)) : 1u;
                    v &= mask;
                    runs.Add(new StreamRun(v, rnd.Next(1, 40)));
                }
            }
            runs.Add(new StreamRun(v, 100_000));
            return runs;
        }

        [Theory]
        [InlineData(true, 1)]
        [InlineData(true, 4)]
        [InlineData(true, 16)]
        [InlineData(false, 1)]
        [InlineData(false, 8)]
        [InlineData(false, 16)]
        public void Edges_MatchBruteForce(bool rle, int c)
        {
            var runs = Bursty(c * 7 + (rle ? 1 : 0), c);
            var v = Rle.Expand(runs);
            using var store = Build(rle, c, runs);
            Assert.Equal(v.Length, store.SampleCount);

            uint all = (1u << c) - 1;
            uint top = 1u << (c - 1);
            var rnd = new Random(c);
            var froms = new List<long> { 0, 1, 2, v.Length - 2, v.Length - 1, v.Length, v.Length + 5, -3 };
            for (int i = 0; i < 150; i++)
                froms.Add((long)(rnd.NextDouble() * v.Length));

            foreach (var from in froms)
            {
                foreach (var mask in new[] { all, 1u, top })
                {
                    Assert.True(BruteNext(v, from, mask) == store.FindNextEdge(from, mask), $"next from {from} mask {mask:X}");
                    Assert.True(BrutePrev(v, from, mask) == store.FindPreviousEdge(from, mask), $"prev from {from} mask {mask:X}");
                }
            }

            //Walking edge to edge visits every change exactly
            long count = 0, pos = 0;
            while ((pos = store.FindNextEdge(pos, all)) >= 0)
                count++;
            long expected = 0;
            for (int s = 1; s < v.Length; s++)
                if (v[s] != v[s - 1]) expected++;
            Assert.Equal(expected, count);
            Assert.Equal(-1, store.FindNextEdge(0, 0));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Edges_OpenTail_WhileStreaming(bool rle)
        {
            var runs = new List<StreamRun> { new(0, 1000), new(1, 10), new(0, 5000) };
            using var store = Build(rle, 1, runs, complete: false);
            Assert.Equal(1000, store.FindNextEdge(0, 1));
            Assert.Equal(1010, store.FindNextEdge(1000, 1));
            Assert.Equal(-1, store.FindNextEdge(1010, 1));
            Assert.Equal(1010, store.FindPreviousEdge(store.SampleCount, 1));
            Assert.Equal(1000, store.FindPreviousEdge(1010, 1));
            Assert.Equal(-1, store.FindPreviousEdge(1000, 1));
        }

        /// <summary>
        /// Wide columns use whole-block masks: the result is a superset of the exact activity, and any extra flag is
        /// within a block's span of a column boundary.
        /// </summary>
        [Theory]
        [InlineData(true, 4, 50)]
        [InlineData(true, 16, 300)]
        [InlineData(false, 8, 30)]
        [InlineData(false, 2, 64)]
        public void Activity_WideColumns_IsCloseSuperset(bool rle, int c, int columns)
        {
            var runs = Bursty(c + columns, c);
            var v = Rle.Expand(runs);
            using var store = Build(rle, c, runs);
            var dest = new byte[c * columns];
            store.GetActivity(0, v.Length, columns, dest);

            double spc = (double)v.Length / columns;
            int extra = 0;
            for (int col = 0; col < columns; col++)
            {
                long s0 = (long)Math.Ceiling(col * spc), s1 = Math.Min(v.Length, (long)Math.Ceiling((col + 1) * spc));
                for (int k = 0; k < c; k++)
                {
                    byte e = 0;
                    for (long s = s0; s < s1; s++)
                        e |= (byte)(((v[s] >> k) & 1) == 1 ? 2 : 1);
                    byte got = dest[k * columns + col];
                    Assert.True((got & e) == e, $"col {col} ch {k}: exact {e} got {got}");
                    if (got != e)
                    {
                        extra++;
                        //The missing level must exist within spc/2 of the column
                        long a = Math.Max(0, s0 - (long)(spc / 2) - 1), b = Math.Min(v.Length, s1 + (long)(spc / 2) + 1);
                        byte near = 0;
                        for (long s = a; s < b; s++)
                            near |= (byte)(((v[s] >> k) & 1) == 1 ? 2 : 1);
                        Assert.True((near & got) == got, $"col {col} ch {k}: flag {got} not near");
                    }
                }
            }
        }
    }
}
