using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using AppDataKit;
using SmartGoldbergEmu.Constants;
using SteamKit;
using SmartGoldbergEmu.Models;
using SmartGoldbergEmu.Services;
using Xunit;

namespace SmartGoldbergEmu.Tests.Services
{
    public sealed class LaunchOptionNorthgardBoltgunTests
    {
        private static string ReleaseGamesDir =>
            Path.GetFullPath(Path.Combine(
                Path.GetDirectoryName(typeof(LaunchOptionNorthgardBoltgunTests).Assembly.Location),
                "..", "..", "..", "..", "bin", "Release", "games"));

        [Fact]
        public async Task ExtractLaunchOptions_Northgard_vdf_has_windows_play_modes()
        {
            if (!File.Exists(Path.Combine(ReleaseGamesDir, "466560", "resources", "466560.vdf")))
                return;

            var game = LoadGameFromExportedVdf(466560, "Northgard");
            using (var pics = new SteamProductInfoService())
            {
                var service = new LaunchOptionService(pics, new ThemeService());
                List<LaunchOption> options = await service.ExtractLaunchOptionsAsync(game);
                Assert.True(options.Count >= 2);
                Assert.Contains(options, o => o.Description == "Northgard DirectX");
                Assert.Contains(options, o => o.Executable == "Northgard.exe");
            }
        }

        [Fact]
        public void FilterLaunchOptions_Northgard_shows_multiple_option1_entries()
        {
            var service = new LaunchOptionService(new SteamProductInfoService(), new ThemeService());
            var options = new List<LaunchOption>
            {
                new LaunchOption { Description = "Northgard DirectX", Executable = "Northgard.exe", Type = "option1", OsArch = "64" },
                new LaunchOption { Description = "Northgard OpenGL", Executable = "Northgard.exe", Type = "option1", OsArch = "64", Parameters = "sdlboot.dat" },
                new LaunchOption { Description = "Northgard DirectX 32bits", Executable = "ng32/Northgard.exe", Type = "option1", OsArch = "32" },
            };

            var filtered = service.FilterLaunchOptionsForUi(options, excludeRestrictedTypes: true);
            Assert.Equal(3, filtered.Count);
        }

        [Fact]
        public void FindDefaultLaunchOptionIndex_Northgard_prefers_directx_option1()
        {
            var options = new System.Collections.Generic.List<LaunchOption>
            {
                new LaunchOption { Description = "Northgard OpenGL", Executable = "Northgard.exe", Type = "option1", OsArch = "64", Parameters = "sdlboot.dat" },
                new LaunchOption { Description = "Northgard DirectX", Executable = "Northgard.exe", Type = "option1", OsArch = "64" },
            };

            int idx = LaunchOptionService.FindDefaultLaunchOptionIndex(options);
            Assert.Equal(1, idx);
        }

        [Fact]
        public void PickBestAutomaticLaunchOption_Northgard_prefers_64bit_directx_without_args()
        {
            var options = new List<LaunchOption>
            {
                new LaunchOption { Description = "Northgard OpenGL", Executable = "Northgard.exe", Type = "option1", OsArch = "64", Parameters = "sdlboot.dat" },
                new LaunchOption { Description = "Northgard DirectX", Executable = "Northgard.exe", Type = "option1", OsArch = "64" },
                new LaunchOption { Description = "Northgard DirectX 32bits", Executable = "ng32/Northgard.exe", Type = "option1", OsArch = "32" },
            };

            var picked = LaunchOptionService.PickBestAutomaticLaunchOption(options);
            Assert.NotNull(picked);
            Assert.Equal("Northgard DirectX", picked.Description);
        }

        [Fact]
        public async Task ExtractLaunchOptions_Boltgun_default_is_root_launcher()
        {
            if (!File.Exists(Path.Combine(ReleaseGamesDir, "2005010", "resources", "2005010.vdf")))
                return;

            var game = LoadGameFromExportedVdf(2005010, "Boltgun");
            using (var pics = new SteamProductInfoService())
            {
                var service = new LaunchOptionService(pics, new ThemeService());
                List<LaunchOption> options = await service.ExtractLaunchOptionsAsync(game);
                Assert.Single(options);
                Assert.Equal("Warhammer 40,000 Boltgun.exe", options[0].Executable);
                Assert.Equal("default", options[0].Type);
            }
        }

        private static GameConfig LoadGameFromExportedVdf(ulong appId, string name)
        {
            string vdfPath = PathConstants.CombineGamesPerAppValveDataFilePath(ReleaseGamesDir, appId.ToString());
            KeyValue kv = KeyValue.ParseVdf(File.ReadAllBytes(vdfPath));
            return new GameConfig
            {
                AppId = appId,
                AppName = name,
                StartFolder = appId == 466560
                    ? @"G:\Steam Games\steamapps\common\Northgard"
                    : @"G:\Steam Games\steamapps\common\Boltgun",
                Path = appId == 466560 ? "Northgard.exe" : "Warhammer 40,000 Boltgun.exe",
                AppInfo = AppDataKitBridgeService.ConvertFromSteamKit(kv)
            };
        }
    }
}