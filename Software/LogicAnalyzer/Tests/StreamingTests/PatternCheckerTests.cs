using SharedDriver;

namespace StreamingTests
{
    public class PatternCheckerTests
    {
        static List<StreamRun> Sparse(int skipRuns, int count, long firstCut = 0)
        {
            var runs = new List<StreamRun>();
            for (long k = skipRuns; k < skipRuns + count; k++)
                runs.Add(new StreamRun((uint)(k & 1), (k % 64) + 1));
            if (firstCut > 0)
                runs[0] = new StreamRun(runs[0].Value, Math.Max(1, runs[0].Length - firstCut));
            return runs;
        }

        static byte[] Pack1(ushort[] values)
        {
            var p = new byte[(values.Length + 31) / 32 * 4];
            for (int i = 0; i < values.Length; i++)
                if (values[i] != 0) p[i / 8] |= (byte)(1 << (i % 8));
            return p;
        }

        [Theory]
        [InlineData(0, 0)]
        [InlineData(17, 5)]  //starts mid-pattern with a cut first run
        [InlineData(63, 0)]
        public void Sparse_CorrectPattern_NoErrors_RunsAndPacked(int skip, int cut)
        {
            var runs = Sparse(skip, 1000, cut);
            //runs (split arbitrarily)
            var c1 = new SparsePatternChecker();
            long pos = 0;
            foreach (var chunk in runs.Chunk(7))
            {
                c1.CheckRuns(chunk, pos);
                pos += chunk.Sum(r => r.Length);
            }
            c1.Finish();
            Assert.Equal(0, c1.ErrorCount);
            Assert.Equal(pos, c1.CheckedSamples);

            //packed, last run cut by the stop
            var values = Rle.Expand(runs).SkipLast(3).ToArray();
            var c2 = new SparsePatternChecker();
            c2.Check(Pack1(values), 0, values.Length);
            c2.Finish();
            Assert.Equal(0, c2.ErrorCount);
        }

        [Fact]
        public void Sparse_DetectsWrongRunLength_AndRelocks()
        {
            var runs = Sparse(0, 500);
            runs[200] = new StreamRun(runs[200].Value, runs[200].Length + 1);
            var c = new SparsePatternChecker();
            c.CheckRuns(runs.ToArray(), 0);
            c.Finish();
            Assert.Equal(2, c.ErrorCount); //the bad run and the next one (relocked on the bad length)
            Assert.Equal(runs.Take(200).Sum(r => r.Length), c.FirstErrorIndex);
        }

        [Fact]
        public void Sparse_DetectsSingleSampleGlitch()
        {
            var values = Rle.Expand(Sparse(0, 300));
            values[5000] ^= 1;
            var c = new SparsePatternChecker();
            c.Check(Pack1(values), 0, values.Length);
            c.Finish();
            Assert.True(c.ErrorCount > 0);
        }

        [Fact]
        public void Dense_ChecksEveryRun()
        {
            var runs = Enumerable.Range(0, 10000).Select(i => new StreamRun((uint)(i & 1), 1)).ToList();
            var c = new DensePatternChecker();
            c.CheckRuns(runs.ToArray(), 0);
            c.Finish();
            Assert.Equal(0, c.ErrorCount);

            runs[5000] = new StreamRun(runs[4999].Value, 1); //two equal samples
            var values = Rle.Expand(runs);
            c = new DensePatternChecker();
            c.Check(Pack1(values), 0, values.Length);
            c.Finish();
            Assert.True(c.ErrorCount > 0);
            Assert.Equal(4999, c.FirstErrorIndex);
        }

        [Fact]
        public void Counter_CheckRuns()
        {
            var c = new CounterPatternChecker(4);
            c.CheckRuns(Enumerable.Range(5, 100).Select(i => new StreamRun((uint)i & 15, 1)).ToArray(), 0);
            Assert.Equal(0, c.ErrorCount);
            c.CheckRuns(new[] { new StreamRun(9, 2) }, 100);
            Assert.True(c.ErrorCount > 0);
        }

        [Fact]
        public void Factory()
        {
            Assert.Null(StreamPatternChecker.Create(new StreamSession { Source = StreamSource.Pins }));
            Assert.IsType<CounterPatternChecker>(StreamPatternChecker.Create(new StreamSession { ChannelCount = 8, Source = StreamSource.Counter }));
            Assert.IsType<SparsePatternChecker>(StreamPatternChecker.Create(new StreamSession { ChannelCount = 1, Source = StreamSource.Sparse }));
            Assert.IsType<DensePatternChecker>(StreamPatternChecker.Create(new StreamSession { ChannelCount = 1, Source = StreamSource.Dense }));
        }
    }
}
