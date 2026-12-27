using System;
using System.Drawing;

namespace SmartGoldbergEmu.Helpers
{
    // Brand icon/logo embedded in the main assembly (no loose Resources folder beside the exe).
    internal static class AppBrandAssets
    {
        private const string IconResourceFileName = "SteamGoldx128.ico";
        private const string LogoResourceFileName = "SteamGoldx128.png";

        private static readonly object CacheLock = new object();
        private static Icon _steamGoldIcon128;
        private static Bitmap _goldSteamLogo128;

        public static Icon SteamGoldIcon128
        {
            get
            {
                lock (CacheLock)
                {
                    if (_steamGoldIcon128 != null)
                        return _steamGoldIcon128;

                    if (!EmbeddedAssemblyResourceHelper.TryLoadIcon(typeof(AppBrandAssets), IconResourceFileName, out Icon loaded))
                        return null;

                    _steamGoldIcon128 = loaded;
                    return _steamGoldIcon128;
                }
            }
        }

        public static Bitmap GoldSteamLogo128
        {
            get
            {
                lock (CacheLock)
                {
                    if (_goldSteamLogo128 != null)
                        return _goldSteamLogo128;

                    if (!EmbeddedAssemblyResourceHelper.TryLoadBitmap(typeof(AppBrandAssets), LogoResourceFileName, out Bitmap loaded))
                        return null;

                    _goldSteamLogo128 = loaded;
                    return _goldSteamLogo128;
                }
            }
        }

        public static bool IsSharedGoldSteamLogo(Image image)
        {
            if (image == null)
                return false;
            Bitmap shared = GoldSteamLogo128;
            return shared != null && ReferenceEquals(image, shared);
        }
    }
}