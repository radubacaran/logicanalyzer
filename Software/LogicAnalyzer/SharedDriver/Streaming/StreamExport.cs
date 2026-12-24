using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace SharedDriver
{
    /// <summary>
    /// Change-based exports of a stream (any mode). Both walk the store's runs, so an RLE stream is exported in time
    /// proportional to its number of changes. Timestamps use the exact device rate (sysClockHz / cyclesPerSample).
    /// </summary>
    public static class StreamExport
    {
        /// <summary>VCD timescale exponent: ns if every sample falls on a whole ns, else ps (exact for the usual 100/125/200 MHz clocks, rounded otherwise).</summary>
        public static int VcdTimescaleExponent(StreamRate rate)
        {
            return rate.IsExactIn(9) ? 9 : 12;
        }

        static StreamRate EffectiveRate(IStreamCaptureStore store)
        {
            //Fallback for a stream without RATE (should not happen with v2 firmware): requested frequency over 1 s
            return store.Rate ?? new StreamRate((uint)Math.Max(1, store.Frequency), 1);
        }

        static string ChannelName(IStreamCaptureStore store, string[]? names, int k)
        {
            if (names != null && k < names.Length && !string.IsNullOrWhiteSpace(names[k]))
                return names[k].Replace(' ', '_');
            return $"CH{store.FirstChannel + k + 1}";
        }

        /// <summary>Writes a VCD with one timestamp per change.</summary>
        public static void WriteVcd(IStreamCaptureStore store, string path, string[]? channelNames = null)
        {
            int c = store.ChannelCount;
            var rate = EffectiveRate(store);
            int exp = VcdTimescaleExponent(rate);
            string unit = exp == 9 ? "ns" : "ps";

            using var sw = new StreamWriter(path, false, new UTF8Encoding(false), 1 << 20);
            string Id(int k) => ((char)('!' + k)).ToString();

            sw.Write($"$date {store.StartTime:yyyy-MM-dd HH:mm:ss} $end\n");
            sw.Write("$version LogicAnalyzer stream $end\n");
            sw.Write($"$comment sample rate {rate.SysClockHz} / {rate.CyclesPerSample} Hz ({rate.Hz.ToString("0.######", CultureInfo.InvariantCulture)} Hz), {store.Mode} stream $end\n");
            sw.Write($"$timescale 1 {unit} $end\n");
            sw.Write("$scope module logic $end\n");
            for (int k = 0; k < c; k++)
                sw.Write($"$var wire 1 {Id(k)} {ChannelName(store, channelNames, k)} $end\n");
            sw.Write("$upscope $end\n");
            sw.Write("$enddefinitions $end\n");

            long total = store.SampleCount;
            long last = -1;
            var sb = new StringBuilder(256);

            store.ForEachRun(0, total, (v, start, len) =>
            {
                sb.Clear();
                sb.Append('#').Append(rate.TicksOf(start, exp)).Append('\n');
                for (int k = 0; k < c; k++)
                {
                    long bit = (v >> k) & 1;
                    if (last < 0 || ((last >> k) & 1) != bit)
                        sb.Append(bit).Append(Id(k)).Append('\n');
                }
                sw.Write(sb);
                last = v;
            });

            if (total > 0)
                sw.Write($"#{rate.TicksOf(total, exp)}\n");
        }

        /// <summary>Writes a CSV with one row per change: sample index, time in seconds, one column per channel.</summary>
        public static void WriteCsv(IStreamCaptureStore store, string path, string[]? channelNames = null)
        {
            int c = store.ChannelCount;
            var rate = EffectiveRate(store);
            var inv = CultureInfo.InvariantCulture;

            using var sw = new StreamWriter(path, false, new UTF8Encoding(false), 1 << 20);
            sw.Write("sample,time_s," + string.Join(",", Enumerable.Range(0, c).Select(k => ChannelName(store, channelNames, k))) + "\n");

            var sb = new StringBuilder(256);
            store.ForEachRun(0, store.SampleCount, (v, start, len) =>
            {
                sb.Clear();
                //Time in integer picoseconds (exact for the usual clocks) → seconds with up to 12 decimals
                long ps = rate.TicksOf(start, 12);
                sb.Append(start).Append(',').Append((ps / 1_000_000_000_000L).ToString(inv));
                long frac = ps % 1_000_000_000_000L;
                if (frac != 0)
                    sb.Append('.').Append(frac.ToString("D12", inv).TrimEnd('0'));
                for (int k = 0; k < c; k++)
                    sb.Append(',').Append((v >> k) & 1);
                sb.Append('\n');
                sw.Write(sb);
            });
        }
    }
}
