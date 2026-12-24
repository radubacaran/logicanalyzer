using CommandLine;

namespace CLCapture
{
    [Verb(name: "stream", HelpText = "Continuous streaming capture over USB (needs streaming capable firmware). Runs until the duration elapses or Ctrl+C.")]
    public class CLStreamOptions
    {
        [Value(0, Required = true, HelpText = "Device's serial port (or \"emulator\" for the built-in software device).")]
        public string? Port { get; set; }

        [Option('f', "freq", Required = true, HelpText = "Sampling frequency in Hz.")]
        public int Frequency { get; set; }

        [Option('s', "first", Default = 1, HelpText = "First channel of the block (1-based, same numbering as the capture verb).")]
        public int FirstChannel { get; set; }

        [Option('c', "channels", Default = 8, HelpText = "Number of consecutive channels: 1, 2, 4, 8 or 16.")]
        public int ChannelCount { get; set; }

        [Option('d', "duration", Default = 0.0, HelpText = "Duration in seconds (0 = until Ctrl+C).")]
        public double Duration { get; set; }

        [Option('o', "output", HelpText = "Raw output file (.bin: packed sample words, or RLE run records with --rle; a .json description is written next to it).")]
        public string? OutputFile { get; set; }

        [Option("csv", HelpText = "Also export a CSV with one row per change (sample,time,channels...).")]
        public string? CsvFile { get; set; }

        [Option("vcd", HelpText = "Also export a VCD (value change dump) file.")]
        public string? VcdFile { get; set; }

        [Option('t', "test-pattern", Default = false, HelpText = "Stream the device's internal counter instead of the inputs and verify every sample (same as --source counter, raw mode only).")]
        public bool TestPattern { get; set; }

        [Option("source", Default = "pins", HelpText = "Sample source: pins, counter (raw only), sparse or dense (1 channel test patterns on GPIO0). Test sources are verified sample by sample.")]
        public string Source { get; set; } = "pins";

        [Option("rle", Default = false, HelpText = "Change-only (RLE) mode: the device sends one record per change, so the rate is limited by STREAMRLEMAXFREQ and the edge rate, not by the channel count.")]
        public bool Rle { get; set; }

        [Option("emulator-overflow", Default = 0.0, HelpText = "Emulator only: simulate a device overflow after N seconds.")]
        public double EmulatorOverflow { get; set; }
    }
}
