namespace RandySDR
{
    /// <summary>Offline US frequency hints, not a determination of the actual user or authorization.</summary>
    public static class BandChannelLookup
    {
        private readonly record struct Slot(int Hz, string Label, int ToleranceHz = 2_500);
        private readonly record struct Band(int LowHz, int HighHz, string Label);

        private static readonly Slot[] Slots = BuildSlots();
        private static readonly Band[] Bands =
        {
            new(1_800_000, 1_999_999, "160m • Amateur"),
            new(3_500_000, 3_599_999, "80m • CW / data"),
            new(3_600_000, 3_999_999, "80m • Phone / amateur"),
            new(7_000_000, 7_124_999, "40m • CW / data"),
            new(7_125_000, 7_299_999, "40m • Phone / amateur"),
            new(10_100_000, 10_149_999, "30m • Amateur"),
            new(14_000_000, 14_149_999, "20m • CW / data"),
            new(14_150_000, 14_349_999, "20m • Phone / amateur"),
            new(18_068_000, 18_167_999, "17m • Amateur"),
            new(21_000_000, 21_449_999, "15m • Amateur"),
            new(24_890_000, 24_989_999, "12m • Amateur"),
            new(26_965_000, 27_405_000, "CB • 11m"),
            new(28_000_000, 28_050_000, "10m • CW"),
            new(28_050_001, 28_299_999, "10m • CW / data"),
            new(28_300_000, 29_699_999, "10m • Phone / FM"),
            new(50_000_000, 53_999_999, "6m • Amateur"),
            new(108_000_000, 117_999_999, "Airband • Navigation"),
            new(118_000_000, 136_999_999, "Airband • Civil"),
            new(144_000_000, 144_099_999, "2m • CW / weak signal"),
            new(144_100_000, 144_299_999, "2m • Weak signal"),
            new(144_300_000, 145_999_999, "2m • Amateur"),
            new(146_000_000, 147_999_999, "2m • FM / amateur"),
            new(156_000_000, 157_450_000, "Marine VHF • Channel band"),
            new(160_600_000, 162_025_000, "Marine VHF • Coast / duplex"),
            new(225_000_000, 399_999_999, "Airband • Military"),
            new(420_000_000, 431_999_999, "70cm • Amateur"),
            new(432_000_000, 432_299_999, "70cm • Weak signal"),
            new(432_300_000, 434_999_999, "70cm • Amateur"),
            new(435_000_000, 437_999_999, "70cm • Satellite"),
            new(438_000_000, 439_999_999, "70cm • Amateur"),
            new(440_000_000, 449_999_999, "70cm • FM / amateur")
        };

        public static string Format(double frequencyHz)
        {
            if (!double.IsFinite(frequencyHz) || frequencyHz <= 0) return "—";

            Slot? best = null;
            double distance = double.PositiveInfinity;
            foreach (var slot in Slots)
            {
                double delta = Math.Abs(frequencyHz - slot.Hz);
                if (delta <= slot.ToleranceHz && delta < distance)
                {
                    best = slot;
                    distance = delta;
                }
            }
            if (best is { } match)
                return (distance < 1 ? "" : "~") + match.Label;

            // Extended CB bank labels are useful below 10m, but do not override amateur allocation.
            foreach (var channel in CbChannels.Channels)
                if (channel.FrequencyHz < 28_000_000 && Math.Abs(frequencyHz - channel.FrequencyHz) <= 2_500)
                    return (Math.Abs(frequencyHz - channel.FrequencyHz) < 1 ? "" : "~") +
                        $"CB {channel.Label} • {(channel.Label.EndsWith("A", StringComparison.Ordinal) ? "Alpha" : "Export")} / {channel.Mode.ToString().ToUpperInvariant()}";
            foreach (var band in Bands)
                if (frequencyHz >= band.LowHz && frequencyHz <= band.HighHz)
                    return "~" + band.Label;
            return "—";
        }

        private static Slot[] BuildSlots()
        {
            var slots = new List<Slot>();
            foreach (var channel in CbChannels.Channels)
            {
                if (!int.TryParse(channel.Label, out int number) || number is < 1 or > 40 ||
                    channel.FrequencyHz < 26_965_000 || channel.FrequencyHz > 27_405_000) continue;
                string use = number switch
                {
                    9 => "Emergency",
                    19 => "Truckers",
                    38 => "LSB calling",
                    _ => channel.Mode == DemodulationMode.Lsb ? "LSB" : "CB"
                };
                slots.Add(new Slot(channel.FrequencyHz, $"CB {number} • {use}"));
            }
            slots.Add(new Slot(27_555_000, "CB 12H • USB calling"));

            int[] weather = { 162_400_000, 162_425_000, 162_450_000, 162_475_000, 162_500_000, 162_525_000, 162_550_000 };
            for (int i = 0; i < weather.Length; i++)
                slots.Add(new Slot(weather[i], "NOAA WX • " + (weather[i] / 1e6).ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) + " MHz"));

            int[] frs =
            {
                462_562_500, 462_587_500, 462_612_500, 462_637_500, 462_662_500, 462_687_500, 462_712_500,
                467_562_500, 467_587_500, 467_612_500, 467_637_500, 467_662_500, 467_687_500, 467_712_500,
                462_550_000, 462_575_000, 462_600_000, 462_625_000, 462_650_000, 462_675_000, 462_700_000, 462_725_000
            };
            for (int i = 0; i < frs.Length; i++)
            {
                string use = i < 14 ? "Shared simplex" : "Simplex / repeater out";
                slots.Add(new Slot(frs[i], $"FRS/GMRS {i + 1} • {use}"));
            }
            int[] gmrsInputs = { 467_550_000, 467_575_000, 467_600_000, 467_625_000, 467_650_000, 467_675_000, 467_700_000, 467_725_000 };
            for (int i = 0; i < gmrsInputs.Length; i++)
                slots.Add(new Slot(gmrsInputs[i], $"GMRS {i + 15} • Repeater input"));

            int[] murs = { 151_820_000, 151_880_000, 151_940_000, 154_570_000, 154_600_000 };
            for (int i = 0; i < murs.Length; i++)
                slots.Add(new Slot(murs[i], $"MURS {i + 1} • Simplex"));

            slots.AddRange(new[]
            {
                new Slot(156_300_000, "Marine 6 • Intership"),
                new Slot(156_450_000, "Marine 9 • Calling"),
                new Slot(156_650_000, "Marine 13 • Bridge-to-bridge"),
                new Slot(156_800_000, "Marine 16 • Distress / calling"),
                new Slot(156_850_000, "Marine 17 • State control"),
                new Slot(157_100_000, "Marine 22A • Coast Guard"),
                new Slot(156_525_000, "Marine 70 • DSC"),
                new Slot(156_425_000, "Marine 68 • Noncommercial"),
                new Slot(156_475_000, "Marine 69 • Noncommercial"),
                new Slot(156_575_000, "Marine 71 • Noncommercial"),
                new Slot(156_625_000, "Marine 72 • Intership"),
                new Slot(156_725_000, "Marine 74 • Port operations"),
                new Slot(156_750_000, "Marine 15 • Environmental"),
                new Slot(156_875_000, "Marine 77 • Intership"),
                new Slot(156_925_000, "Marine 78A • Noncommercial"),
                new Slot(161_975_000, "Marine 87B • AIS"),
                new Slot(162_025_000, "Marine 88B • AIS"),
                new Slot(121_500_000, "Airband • Civil guard"),
                new Slot(123_450_000, "Airband • Air-to-air"),
                new Slot(243_000_000, "Airband • Military guard"),
                new Slot(146_520_000, "2m • Simplex call"),
                new Slot(146_550_000, "2m • Simplex"),
                new Slot(146_580_000, "2m • Simplex"),
                new Slot(144_200_000, "2m • SSB call"),
                new Slot(446_000_000, "70cm • Simplex call"),
                new Slot(432_100_000, "70cm • SSB call"),
                new Slot(50_125_000, "6m • SSB call"),
                new Slot(28_400_000, "10m • SSB calling"),
                new Slot(29_600_000, "10m • FM call"),
                new Slot(52_525_000, "6m • FM call"),
                new Slot(3_573_000, "80m • FT8", 200),
                new Slot(5_330_500, "60m • USB dial", 200),
                new Slot(5_332_000, "60m • Channel center", 200),
                new Slot(5_346_500, "60m • USB dial", 200),
                new Slot(5_348_000, "60m • Channel center", 200),
                new Slot(5_357_000, "60m • USB dial", 200),
                new Slot(5_358_500, "60m • Channel center", 200),
                new Slot(5_371_500, "60m • USB dial", 200),
                new Slot(5_373_000, "60m • Channel center", 200),
                new Slot(5_403_500, "60m • USB dial", 200),
                new Slot(5_405_000, "60m • Channel center", 200),
                new Slot(7_074_000, "40m • FT8", 200),
                new Slot(14_074_000, "20m • FT8", 200),
                new Slot(14_230_000, "20m • SSTV", 500),
                new Slot(14_300_000, "20m • Maritime nets", 500),
                new Slot(21_074_000, "15m • FT8", 200),
                new Slot(28_074_000, "10m • FT8", 200),
                new Slot(50_313_000, "6m • FT8", 200),
                new Slot(146_400_000, "2m • Simplex"),
                new Slot(154_280_000, "Fire • Mutual aid"),
                new Slot(155_475_000, "Police • Interoperability"),
                new Slot(155_160_000, "SAR • Search and rescue"),
                new Slot(151_625_000, "Business • Itinerant"),
                new Slot(154_545_000, "Business • Itinerant"),
                new Slot(464_500_000, "Business • Itinerant"),
                new Slot(464_550_000, "Business • Itinerant")
            });
            return slots.ToArray();
        }
    }
}
