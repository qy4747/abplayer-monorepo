using ABPlayer;
using ABPlayer.SceneKit;
using Xunit;

namespace PlaybackRules.Tests
{
    public class SceneFoveationTests
    {
        [Fact]
        public void PassthroughModes_IgnoreSceneFoveation()
        {
            Assert.Equal(
                SceneFoveationRules.PassthroughPlayback,
                SceneFoveationRules.Resolve(envActiveOrEntering: false, panelMode: false, SceneFoveation.Off));
            Assert.Equal(
                SceneFoveationRules.PassthroughPanel,
                SceneFoveationRules.Resolve(envActiveOrEntering: false, panelMode: true, SceneFoveation.High));
        }

        [Theory]
        [InlineData(SceneFoveation.Default, FoveationTier.Medium, false)]
        [InlineData(SceneFoveation.Off, FoveationTier.Off, false)]
        [InlineData(SceneFoveation.Low, FoveationTier.Low, false)]
        [InlineData(SceneFoveation.Medium, FoveationTier.Medium, false)]
        [InlineData(SceneFoveation.High, FoveationTier.High, false)]
        [InlineData(SceneFoveation.LowDynamic, FoveationTier.Low, true)]
        [InlineData(SceneFoveation.MediumDynamic, FoveationTier.Medium, true)]
        [InlineData(SceneFoveation.HighDynamic, FoveationTier.High, true)]
        public void VirtualEnvironment_StrictlyHonorsDeclaredFoveation(
            SceneFoveation declared, FoveationTier expectedTier, bool expectedDynamic)
        {
            var playback = SceneFoveationRules.Resolve(envActiveOrEntering: true, panelMode: false, declared);
            var panel = SceneFoveationRules.Resolve(envActiveOrEntering: true, panelMode: true, declared);

            var expected = new FoveationConfig(expectedTier, expectedDynamic);
            Assert.Equal(expected, playback);
            Assert.Equal(expected, panel);
        }

        [Theory]
        [InlineData((SceneFoveation)(-1))]
        [InlineData((SceneFoveation)99)]
        public void OutOfRangeEnum_SanitizesToHostDefault(SceneFoveation raw)
        {
            Assert.False(SceneFoveationRules.IsDefined(raw));
            Assert.Equal(SceneFoveation.Default, SceneFoveationRules.Sanitize(raw));
            Assert.Equal(
                SceneFoveationRules.DefaultVirtualEnvironment,
                SceneFoveationRules.Resolve(envActiveOrEntering: true, panelMode: false, raw));
        }

        [Fact]
        public void ResolveEffective_LayersTuningOverSceneDeclaration()
        {
            Assert.Equal(SceneFoveation.Off, SceneFoveationRules.ResolveEffective(SceneFoveation.Off, null));
            Assert.Equal(SceneFoveation.Low, SceneFoveationRules.ResolveEffective(SceneFoveation.Off, SceneFoveation.Low));
            Assert.Equal(SceneFoveation.Default, SceneFoveationRules.ResolveEffective(SceneFoveation.Off, SceneFoveation.Default));
            Assert.Equal(SceneFoveation.Default, SceneFoveationRules.ResolveEffective((SceneFoveation)42, null));
        }

        [Theory]
        [InlineData("default", SceneFoveation.Default)]
        [InlineData("AUTO", SceneFoveation.Default)]
        [InlineData("off", SceneFoveation.Off)]
        [InlineData("None", SceneFoveation.Off)]
        [InlineData("low", SceneFoveation.Low)]
        [InlineData("medium", SceneFoveation.Medium)]
        [InlineData("med", SceneFoveation.Medium)]
        [InlineData("high", SceneFoveation.High)]
        [InlineData("lowDynamic", SceneFoveation.LowDynamic)]
        [InlineData("low-dynamic", SceneFoveation.LowDynamic)]
        [InlineData("low_dynamic", SceneFoveation.LowDynamic)]
        [InlineData("dynamic low", SceneFoveation.LowDynamic)]
        [InlineData("medium-dynamic", SceneFoveation.MediumDynamic)]
        [InlineData("high_dynamic", SceneFoveation.HighDynamic)]
        [InlineData("0", SceneFoveation.Default)]
        [InlineData("1", SceneFoveation.Off)]
        [InlineData("5", SceneFoveation.LowDynamic)]
        [InlineData("7", SceneFoveation.HighDynamic)]
        public void TryParse_AcceptsValidNamesAliasesAndIntegers(string raw, SceneFoveation expected)
        {
            Assert.True(SceneFoveationRules.TryParse(raw, out var parsed));
            Assert.Equal(expected, parsed);
            Assert.True(SceneFoveationRules.TryParse(SceneFoveationRules.FormatCanonical(parsed), out var roundTripped));
            Assert.Equal(expected, roundTripped);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("ultra")]
        [InlineData("hightop")]
        [InlineData("-1")]
        [InlineData("8")]
        [InlineData("999")]
        public void TryParse_RejectsInvalidValues(string raw)
        {
            Assert.False(SceneFoveationRules.TryParse(raw, out _));
        }
    }
}
