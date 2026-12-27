using System.IO;
using SmartGoldbergEmu.Services;
using Xunit;

namespace SmartGoldbergEmu.Tests.StubKit
{
    public sealed class SteamStubPatchTargetTests
    {
        [Fact]
        public void TryResolveSteamStubPatchTarget_finds_ue_shipping_exe_for_boltgun_launcher()
        {
            const string launcher = @"G:\Steam Games\steamapps\common\Boltgun\Warhammer 40,000 Boltgun.exe";
            if (!File.Exists(launcher))
                return;

            Assert.True(StubKitService.TryResolveSteamStubPatchTarget(launcher, out string target));
            Assert.EndsWith("Boltgun-Win64-Shipping.exe", target);
            Assert.True(StubKitService.DetectLooksLikeRemovableSteamStub(target));
        }

        [Fact]
        public void TryResolveSteamStubPatchTarget_returns_launcher_when_it_has_stub()
        {
            const string shipping = @"G:\Steam Games\steamapps\common\Boltgun\Boltgun\Binaries\Win64\Boltgun-Win64-Shipping.exe";
            if (!File.Exists(shipping))
                return;

            Assert.True(StubKitService.TryResolveSteamStubPatchTarget(shipping, out string target));
            Assert.Equal(Path.GetFullPath(shipping), Path.GetFullPath(target));
        }
    }
}