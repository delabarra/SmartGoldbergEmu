using SmartGoldbergEmu.Models;
using SmartGoldbergEmu.Validation;

namespace SmartGoldbergEmu.Helpers
{
    // Match Steam install-script arch rows to the game's primary executable bitness.
    public static class GameDependencyArchHelper
    {
        public static bool TryGetPrimaryExecutableIsX64(GameConfig game, out bool isX64)
        {
            isX64 = false;
            if (game == null)
                return false;

            if (!GameFolderPathHelper.TryResolvePrimaryExecutable(game, out string primaryExe))
                return false;

            if (!SteamApiValidator.TryDetectExecutableIsX64(primaryExe, out isX64))
                return false;

            return true;
        }

        // Steam VC/DirectX scripts use x86 / x64 Run Process keys; skip rows the game executable will not use.
        public static bool ShouldSkipInstallScriptProcessEntryForGame(GameConfig game, string processEntryName)
        {
            if (string.IsNullOrWhiteSpace(processEntryName) || game == null)
                return false;
            if (!TryGetPrimaryExecutableIsX64(game, out bool gameIsX64))
                return false;

            string name = processEntryName.Trim();
            if (gameIsX64)
            {
                return name.Equals("x86", System.StringComparison.OrdinalIgnoreCase)
                    || name.Equals("win32", System.StringComparison.OrdinalIgnoreCase);
            }

            return name.Equals("x64", System.StringComparison.OrdinalIgnoreCase)
                || name.Equals("win64", System.StringComparison.OrdinalIgnoreCase);
        }
    }
}