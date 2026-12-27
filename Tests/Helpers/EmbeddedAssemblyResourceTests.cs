using System.Reflection;
using SmartGoldbergEmu.Helpers;
using Xunit;

namespace SmartGoldbergEmu.Tests.Helpers
{
    public sealed class EmbeddedAssemblyResourceTests
    {
        private static readonly Assembly MainAssembly = typeof(AppBrandAssets).Assembly;

        [Fact]
        public void Main_assembly_embeds_brand_and_tile_assets()
        {
            Assert.True(EmbeddedAssemblyResourceHelper.ContainsResource(MainAssembly, "SteamGoldx128.ico"));
            Assert.True(EmbeddedAssemblyResourceHelper.ContainsResource(MainAssembly, "SteamGoldx128.png"));
            Assert.True(EmbeddedAssemblyResourceHelper.ContainsResource(MainAssembly, "achievement.png"));
            Assert.True(EmbeddedAssemblyResourceHelper.ContainsResource(MainAssembly, "FallbackTileArt.csv"));
        }

        [Fact]
        public void AppBrandAssets_load_without_loose_Resources_folder()
        {
            Assert.NotNull(AppBrandAssets.SteamGoldIcon128);
            Assert.NotNull(AppBrandAssets.GoldSteamLogo128);
        }
    }
}