using SmartGoldbergEmu.Helpers;
using SmartGoldbergEmu.Models;
using Xunit;

namespace SmartGoldbergEmu.Tests.Helpers
{
    public sealed class GameDependencyArchHelperTests
    {
        [Fact]
        public void ShouldSkipInstallScriptProcessEntry_skips_x86_for_64bit_northgard()
        {
            const string northgardPath = @"G:\Steam Games\steamapps\common\Northgard";
            if (!System.IO.Directory.Exists(northgardPath))
                return;

            var game = new GameConfig
            {
                AppId = 466560,
                StartFolder = northgardPath,
                Path = "Northgard.exe",
            };

            Assert.True(GameDependencyArchHelper.TryGetPrimaryExecutableIsX64(game, out bool isX64));
            Assert.True(isX64);
            Assert.True(GameDependencyArchHelper.ShouldSkipInstallScriptProcessEntryForGame(game, "x86"));
            Assert.False(GameDependencyArchHelper.ShouldSkipInstallScriptProcessEntryForGame(game, "x64"));
        }
    }
}