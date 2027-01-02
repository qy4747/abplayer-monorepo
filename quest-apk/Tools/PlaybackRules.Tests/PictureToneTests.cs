using Xunit;
using ABPlayer;

namespace PlaybackRules.Tests
{
    public sealed class PictureToneTests
    {
        [Fact]
        public void SharpenIsUnsignedAndIndependentOfTonePresetsAndLegacyPreferences()
        {
            Assert.Equal(0, PictureToneRules.ClampSharpen(-5));
            Assert.Equal(100, PictureToneRules.ClampSharpen(105));
            Assert.Equal("65", PictureToneRules.FormatChannelValue(PictureToneRules.SharpenChannel, 65));
            var values = new[] { 0, 0, 40, 0, 0, 65 };
            Assert.True(PictureToneRules.MatchesPreset(values, PictureToneRules.PresetWarm));
            Assert.Equal("0,0,40,0,0", PictureToneRules.Serialize(values));
            Assert.True(PictureToneRules.TryParseSerialized("0,0,0,0", values));
            Assert.Equal(65, values[PictureToneRules.SharpenChannel]);
        }

        [Fact]
        public void ComputeSaturationMultiplier_MapsEndpointsNeutralAndClamps()
        {
            Assert.Equal(0.0f, PictureToneRules.ComputeSaturationMultiplier(-50), 4);
            Assert.Equal(0.0f, PictureToneRules.ComputeSaturationMultiplier(-999), 4);
            Assert.Equal(0.5f, PictureToneRules.ComputeSaturationMultiplier(-25), 4);
            Assert.Equal(1.0f, PictureToneRules.ComputeSaturationMultiplier(0), 6);
            Assert.Equal(1.25f, PictureToneRules.ComputeSaturationMultiplier(25), 4);
            Assert.Equal(1.5f, PictureToneRules.ComputeSaturationMultiplier(50), 4);
            Assert.Equal(1.5f, PictureToneRules.ComputeSaturationMultiplier(999), 4);
        }

        [Fact]
        public void ComputeToneVectors_NeutralAndWarmCoolMatchExpectedGainOffset()
        {
            PictureToneRules.ComputeToneVectors(0, 0, 0, 0, 0,
                out float r0, out float g0, out float b0, out float off0, out float sat0);
            Assert.Equal(1f, r0, 5);
            Assert.Equal(1f, g0, 5);
            Assert.Equal(1f, b0, 5);
            Assert.Equal(0f, off0, 5);
            Assert.Equal(1f, sat0, 5);

            PictureToneRules.ComputeToneVectors(0, 0, 40, 0, 20,
                out float rw, out float gw, out float bw, out float offw, out float satw);
            Assert.Equal(1.06f, rw, 5);
            Assert.Equal(1.0f, gw, 5);
            Assert.Equal(0.78f, bw, 5);
            Assert.Equal(0f, offw, 5);
            Assert.Equal(1.2f, satw, 5);

            PictureToneRules.ComputeToneVectors(-20, 30, -40, 20, -30,
                out float rc, out float gc, out float bc, out float offc, out float satc);
            Assert.Equal(1.21f * 0.78f, rc, 5);
            Assert.Equal(1.21f * 0.93f, gc, 5);
            Assert.Equal(1.21f * 1.06f, bc, 5);
            Assert.Equal(0.5f * (1f - 1.21f) + 0.035f * (-2f), offc, 5);
            Assert.Equal(0.4f, satc, 5);
        }

        [Fact]
        public void Persistence_AcceptsLegacy4ChannelAndRoundTrips5Channel()
        {
            var legacy = new int[PictureToneRules.ChannelCount];
            legacy[4] = 25;
            Assert.True(PictureToneRules.TryParseSerialized("10,-15,40,-5", legacy));
            Assert.Equal(new[] { 10, -15, 40, -5, 0 }, legacy);

            var current = new int[PictureToneRules.ChannelCount];
            Assert.True(PictureToneRules.TryParseSerialized("15,-10,25,-20,35", current));
            Assert.Equal(new[] { 15, -10, 25, -20, 35 }, current);
            Assert.Equal("15,-10,25,-20,35", PictureToneRules.Serialize(current));

            var clamped = new int[PictureToneRules.ChannelCount];
            Assert.True(PictureToneRules.TryParseSerialized("80,-90,0,0,-75", clamped));
            Assert.Equal(new[] { 50, -50, 0, 0, -50 }, clamped);

            var preserved = new[] { 1, 2, 3, 4, 5 };
            Assert.False(PictureToneRules.TryParseSerialized("1,2,3", preserved));
            Assert.False(PictureToneRules.TryParseSerialized("1,2,3,4,5,6", preserved));
            Assert.False(PictureToneRules.TryParseSerialized("1,bad,3,4,5", preserved));
            Assert.Equal(new[] { 1, 2, 3, 4, 5 }, preserved);
        }

        [Fact]
        public void PresetsAndNeutrality_AccountForSaturationChannel()
        {
            var neutral = new[] { 0, 0, 0, 0, 0 };
            Assert.True(PictureToneRules.IsNeutral(neutral));
            Assert.True(PictureToneRules.MatchesPreset(neutral, PictureToneRules.PresetOriginal));
            Assert.False(PictureToneRules.MatchesPreset(neutral, PictureToneRules.PresetWarm));

            var satOnly = new[] { 0, 0, 0, 0, 15 };
            Assert.False(PictureToneRules.IsNeutral(satOnly));
            Assert.False(PictureToneRules.MatchesPreset(satOnly, PictureToneRules.PresetOriginal));

            var warmWithSat = new[] { 0, 0, 40, 0, -10 };
            Assert.False(PictureToneRules.MatchesPreset(warmWithSat, PictureToneRules.PresetWarm));

            var warmExact = new[] { 0, 0, 40, 0, 0 };
            Assert.True(PictureToneRules.MatchesPreset(warmExact, PictureToneRules.PresetWarm));

            var coolExact = new[] { 0, 0, -40, 0, 0 };
            Assert.True(PictureToneRules.MatchesPreset(coolExact, PictureToneRules.PresetCool));
        }

        [Fact]
        public void FormatChannelValue_FormatsAll5ChannelsConsistently()
        {
            Assert.Equal("0", PictureToneRules.FormatChannelValue(PictureToneRules.SaturationChannel, 0));
            Assert.Equal("+20", PictureToneRules.FormatChannelValue(PictureToneRules.SaturationChannel, 20));
            Assert.Equal("-35", PictureToneRules.FormatChannelValue(PictureToneRules.SaturationChannel, -35));
            Assert.Equal("暖 +40", PictureToneRules.FormatChannelValue(PictureToneRules.TemperatureChannel, 40));
            Assert.Equal("冷 -40", PictureToneRules.FormatChannelValue(PictureToneRules.TemperatureChannel, -40));
            Assert.Equal("紫 +15", PictureToneRules.FormatChannelValue(PictureToneRules.TintChannel, 15));
            Assert.Equal("绿 -15", PictureToneRules.FormatChannelValue(PictureToneRules.TintChannel, -15));
        }
    }
}
