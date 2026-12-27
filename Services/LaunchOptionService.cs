using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using AppDataKit;
using SmartGoldbergEmu.Constants;
using SmartGoldbergEmu.Forms;
using SmartGoldbergEmu.Helpers;
using SmartGoldbergEmu.Models;

namespace SmartGoldbergEmu.Services
{
    public class LaunchOptionService
    {
        private readonly SteamProductInfoService _steamProductInfo;
        private readonly ThemeService _themeService;

        private const string UserLaunchOptionsSection = "user::launch_options";
        private const string UserLaunchOptionKeyPrefix = "option_";
        private const string UserLaunchOptionNameSuffix = "_name";
        private const string UserLaunchOptionExecutableSuffix = "_executable";
        private const string UserLaunchOptionParametersSuffix = "_parameters";
        private const string UserLaunchOptionWorkingDirSuffix = "_workingdir";

        private string GetUserLaunchOptionsIniPath(ulong appId)
        {
            // Lives in games\{appId}\, beside steam_settings (not inside it).
            var steamSettingsPath = ServiceLocator.EmulatorConfigService.GetGameSteamSettingsPath(appId);
            var gameDir = Path.GetDirectoryName(steamSettingsPath);
            if (string.IsNullOrEmpty(gameDir))
                gameDir = steamSettingsPath;
            return Path.Combine(gameDir, PathConstants.LauncherUserLaunchOptionsIniFileName);
        }

        public LaunchOptionService() : this(ServiceLocator.SteamProductInfoService, ServiceLocator.ThemeService)
        {
        }

        public LaunchOptionService(SteamProductInfoService steamProductInfo, ThemeService themeService)
        {
            _steamProductInfo = steamProductInfo ?? throw new ArgumentNullException(nameof(steamProductInfo));
            _themeService = themeService ?? throw new ArgumentNullException(nameof(themeService));
        }

        public async Task<LaunchOptionResult> ShowLaunchOptionsAsync(GameConfig game, IWin32Window parent = null, CancellationToken cancellationToken = default)
        {
            if (game == null)
                throw new ArgumentNullException(nameof(game));

            var launchOptions = await ExtractLaunchOptionsIncludingUserIniAsync(game, cancellationToken).ConfigureAwait(true);
            ServiceLocator.LogService.LogDebug($"Extracted {launchOptions?.Count ?? 0} launch options for app {game.AppId}");
            
            if (launchOptions == null || launchOptions.Count == 0)
            {
                ServiceLocator.LogService.LogDebug($"No launch options found for app {game.AppId}, launching with default executable");
                return new LaunchOptionResult { LaunchOption = null, SkipLauncher = false, Cancelled = false };
            }

            // Same filter as launch dialog initial list (saved FullLaunchOptions); form may re-filter if user toggles Show Extra.
            // Silent type=none arch variants stay out of the picker unless alternates exist (then the best none is Steam's default Play).
            var filteredOptions = FilterLaunchOptionsForCurrentSettings(launchOptions);

            if (filteredOptions.Count <= 1)
            {
                LaunchOption selected = filteredOptions.Count == 1
                    ? filteredOptions[0]
                    : PickBestAutomaticLaunchOption(launchOptions);

                // type=none auto-picks mimic Steam's first process. Library Path may already name the final
                // binary (e.g. x64\Game.exe) after a 32-bit bootstrap; do not silently override it.
                if (ShouldPreferStoredExecutableOverAutomaticOption(game, selected))
                {
                    ServiceLocator.LogService.LogDebug(
                        $"Found {filteredOptions.Count} user-visible launch option(s) for app {game.AppId}, " +
                        "but library Path differs from the Steam auto entry; using library Path");
                    return new LaunchOptionResult { LaunchOption = null, SkipLauncher = true, Cancelled = false };
                }

                ServiceLocator.LogService.LogDebug(
                    $"Found {filteredOptions.Count} user-visible launch option(s) for app {game.AppId}, auto-selecting without showing form" +
                    (selected != null ? $" -> {selected.Executable ?? selected.Description ?? "(unnamed)"}" : " -> game default"));
                return new LaunchOptionResult { LaunchOption = selected, SkipLauncher = false, Cancelled = false };
            }

            ServiceLocator.LogService.LogDebug($"Found {filteredOptions.Count} launch option(s) after filtering for app {game.AppId}, showing launch options form");
            try
            {
                using (var form = new LaunchOptionsForm(game, launchOptions))
                {
                    var dialogResult = form.ShowDialog(parent);
                    
                    ServiceLocator.LogService.LogDebug($"Launch options form returned: DialogResult={dialogResult}, SkipLauncher={form.SkipLauncher}, SelectedOption={form.SelectedOption?.Description ?? "null"}");
                    
                    if (dialogResult == DialogResult.Cancel)
                    {
                        return new LaunchOptionResult { LaunchOption = null, SkipLauncher = false, Cancelled = true };
                    }
                    
                    if (form.SkipLauncher)
                    {
                        return new LaunchOptionResult { LaunchOption = null, SkipLauncher = true, Cancelled = false };
                    }
                    
                    return new LaunchOptionResult { LaunchOption = form.SelectedOption, SkipLauncher = false, Cancelled = false };
                }
            }
            catch (Exception ex)
            {
                ServiceLocator.LogService.LogError($"Error showing launch options form: {ex.Message}", ex);
                return new LaunchOptionResult { LaunchOption = null, SkipLauncher = false, Cancelled = false };
            }
        }

        public List<LaunchOption> LoadUserLaunchOptions(ulong appId)
        {
            var results = new List<LaunchOption>();
            if (appId == 0)
                return results;

            try
            {
                var iniPath = GetUserLaunchOptionsIniPath(appId);
                if (File.Exists(iniPath))
                    results.AddRange(ReadUserLaunchOptions(ServiceLocator.IniFileService.ParseFile(iniPath)));
            }
            catch (Exception ex)
            {
                ServiceLocator.LogService.LogWarning($"Failed to load user launch options for app {appId}: {ex.Message}");
            }

            return results;
        }

        // Named entries in file order; the first entry wins when a name repeats.
        private static List<LaunchOption> ReadUserLaunchOptions(IniFile iniFile)
        {
            var byIndex = new Dictionary<int, UserLaunchOptionParts>();
            foreach (var line in iniFile.Lines)
            {
                if (line == null || line.Type != IniLineType.KeyValue || string.IsNullOrEmpty(line.Key))
                    continue;
                if (!string.Equals(line.Section, UserLaunchOptionsSection, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (TryParseUserLaunchOptionKey(line.Key, out int idx, out UserLaunchOptionField field))
                    ApplyUserLaunchOptionField(GetOrCreateUserLaunchOptionParts(byIndex, idx), field, line.Value);
            }

            var results = new List<LaunchOption>();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var parts in byIndex.Values)
            {
                var name = parts.Name != null ? parts.Name.Trim() : string.Empty;
                if (string.IsNullOrWhiteSpace(name) || !seenNames.Add(name))
                    continue;

                results.Add(new LaunchOption
                {
                    Type = "user",
                    Description = name,
                    Executable = parts.Executable ?? string.Empty,
                    Parameters = parts.Parameters ?? string.Empty,
                    WorkingDir = parts.WorkingDir ?? string.Empty
                });
            }

            return results;
        }

        // Moves [user::launch_options] out of a legacy per-game configs.user.ini; names already in the target win.
        // The target is written before the source is rewritten, so a failure never loses entries.
        internal static int MoveLegacyUserLaunchOptions(string legacyIniPath, string targetIniPath)
        {
            if (!File.Exists(legacyIniPath))
                return 0;

            var iniService = ServiceLocator.IniFileService;
            var legacyIni = iniService.ParseFile(legacyIniPath);
            if (!legacyIni.Lines.Any(l => l.Type == IniLineType.Section &&
                                          string.Equals(l.Section, UserLaunchOptionsSection, StringComparison.OrdinalIgnoreCase)))
                return 0;

            var targetIni = iniService.ParseFile(targetIniPath);
            int moved = 0;
            foreach (var option in ReadUserLaunchOptions(legacyIni))
            {
                if (FindUserLaunchOptionIndicesByName(targetIni, option.Description).Count > 0)
                    continue;

                SetUserLaunchOptionFields(targetIni, FindNextUserLaunchOptionIndex(targetIni),
                    option.Description, option.Executable, option.Parameters, option.WorkingDir);
                moved++;
            }

            if (moved > 0)
            {
                var targetDir = Path.GetDirectoryName(targetIniPath);
                if (!string.IsNullOrEmpty(targetDir))
                    Directory.CreateDirectory(targetDir);
                iniService.WriteFile(targetIni, targetIniPath);
            }

            RemoveUserLaunchOptionsSections(legacyIni);
            if (legacyIni.Lines.Any(l => l.Type == IniLineType.KeyValue))
                iniService.WriteFile(legacyIni, legacyIniPath);
            else
                File.Delete(legacyIniPath);

            return moved;
        }

        private static void RemoveUserLaunchOptionsSections(IniFile iniFile)
        {
            bool inSection = false;
            iniFile.Lines.RemoveAll(line =>
            {
                if (line.Type == IniLineType.Section)
                    inSection = string.Equals(line.Section, UserLaunchOptionsSection, StringComparison.OrdinalIgnoreCase);
                return inSection;
            });
        }

        public void SaveUserLaunchOption(ulong appId, string customName, string executable, string parameters, string workingDir)
        {
            if (appId == 0)
                return;
            if (string.IsNullOrWhiteSpace(customName))
                return;

            customName = customName.Trim();
            executable = executable ?? string.Empty;
            parameters = parameters ?? string.Empty;
            workingDir = workingDir ?? string.Empty;

            try
            {
                var iniPath = GetUserLaunchOptionsIniPath(appId);
                var gameDir = Path.GetDirectoryName(iniPath);
                if (!string.IsNullOrEmpty(gameDir))
                    Directory.CreateDirectory(gameDir);

                var iniFile = ServiceLocator.IniFileService.ParseFile(iniPath);

                // Keep the first entry for this name and remove any duplicates.
                var existingIndices = FindUserLaunchOptionIndicesByName(iniFile, customName);
                int index;
                if (existingIndices.Count > 0)
                {
                    index = existingIndices[0];
                    for (int i = 1; i < existingIndices.Count; i++)
                        RemoveUserLaunchOptionIndex(iniFile, existingIndices[i]);
                }
                else
                {
                    index = FindNextUserLaunchOptionIndex(iniFile);
                }

                SetUserLaunchOptionFields(iniFile, index, customName, executable, parameters, workingDir);
                ServiceLocator.IniFileService.WriteFile(iniFile, iniPath);
            }
            catch (Exception ex)
            {
                ServiceLocator.LogService.LogWarning($"Failed to save user launch option '{customName}' for app {appId}: {ex.Message}");
            }
        }

        public bool RemoveUserLaunchOption(ulong appId, string customName)
        {
            if (appId == 0)
                return false;
            if (string.IsNullOrWhiteSpace(customName))
                return false;

            customName = customName.Trim();

            try
            {
                return TryRemoveFromIni(GetUserLaunchOptionsIniPath(appId), customName);
            }
            catch (Exception ex)
            {
                ServiceLocator.LogService.LogWarning($"Failed to remove user launch option '{customName}' for app {appId}: {ex.Message}");
                return false;
            }
        }

        private bool TryRemoveFromIni(string iniPath, string customName)
        {
            if (string.IsNullOrEmpty(iniPath) || !File.Exists(iniPath))
                return false;

            var iniFile = ServiceLocator.IniFileService.ParseFile(iniPath);
            var indices = FindUserLaunchOptionIndicesByName(iniFile, customName);
            if (indices.Count == 0)
                return false;

            for (int i = 0; i < indices.Count; i++)
                RemoveUserLaunchOptionIndex(iniFile, indices[i]);

            ServiceLocator.IniFileService.WriteFile(iniFile, iniPath);
            return true;
        }

        private enum UserLaunchOptionField
        {
            Name,
            Executable,
            Parameters,
            WorkingDir
        }

        private class UserLaunchOptionParts
        {
            public string Name;
            public string Executable;
            public string Parameters;
            public string WorkingDir;
        }

        private static UserLaunchOptionParts GetOrCreateUserLaunchOptionParts(Dictionary<int, UserLaunchOptionParts> byIndex, int index)
        {
            if (!byIndex.TryGetValue(index, out UserLaunchOptionParts parts))
                byIndex[index] = parts = new UserLaunchOptionParts();
            return parts;
        }

        private static void ApplyUserLaunchOptionField(UserLaunchOptionParts parts, UserLaunchOptionField field, string value)
        {
            switch (field)
            {
                case UserLaunchOptionField.Name:
                    parts.Name = value;
                    break;
                case UserLaunchOptionField.Executable:
                    parts.Executable = value;
                    break;
                case UserLaunchOptionField.Parameters:
                    parts.Parameters = value;
                    break;
                case UserLaunchOptionField.WorkingDir:
                    parts.WorkingDir = value;
                    break;
            }
        }

        private static bool TryParseUserLaunchOptionKey(string key, out int index, out UserLaunchOptionField field)
        {
            index = -1;
            field = UserLaunchOptionField.Name;
            if (TryParseUserLaunchOptionIndex(key, UserLaunchOptionNameSuffix, out index))
            {
                field = UserLaunchOptionField.Name;
                return true;
            }
            if (TryParseUserLaunchOptionIndex(key, UserLaunchOptionExecutableSuffix, out index))
            {
                field = UserLaunchOptionField.Executable;
                return true;
            }
            if (TryParseUserLaunchOptionIndex(key, UserLaunchOptionParametersSuffix, out index))
            {
                field = UserLaunchOptionField.Parameters;
                return true;
            }
            if (TryParseUserLaunchOptionIndex(key, UserLaunchOptionWorkingDirSuffix, out index))
            {
                field = UserLaunchOptionField.WorkingDir;
                return true;
            }
            return false;
        }

        private static bool TryParseUserLaunchOptionIndex(string key, string suffix, out int index)
        {
            index = -1;
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(suffix))
                return false;

            if (!key.StartsWith(UserLaunchOptionKeyPrefix, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return false;

            // key format: option_<index>_<suffix>
            var mid = key.Substring(UserLaunchOptionKeyPrefix.Length, key.Length - UserLaunchOptionKeyPrefix.Length - suffix.Length);
            int parsed;
            if (!int.TryParse(mid, out parsed))
                return false;

            index = parsed;
            return true;
        }

        private static int FindNextUserLaunchOptionIndex(IniFile iniFile)
        {
            int maxIndex = 0;
            for (int i = 0; i < iniFile.Lines.Count; i++)
            {
                var line = iniFile.Lines[i];
                if (line == null)
                    continue;

                if (line.Type != IniLineType.KeyValue)
                    continue;
                if (!string.Equals(line.Section, UserLaunchOptionsSection, StringComparison.OrdinalIgnoreCase))
                    continue;

                int idx;
                if (TryParseUserLaunchOptionIndex(line.Key, UserLaunchOptionNameSuffix, out idx))
                {
                    if (idx > maxIndex)
                        maxIndex = idx;
                }
            }

            return maxIndex + 1;
        }

        private static List<int> FindUserLaunchOptionIndicesByName(IniFile iniFile, string customName)
        {
            var indices = new List<int>();
            var nameToFind = customName.Trim();

            for (int i = 0; i < iniFile.Lines.Count; i++)
            {
                var line = iniFile.Lines[i];
                if (line == null)
                    continue;

                if (line.Type != IniLineType.KeyValue)
                    continue;
                if (!string.Equals(line.Section, UserLaunchOptionsSection, StringComparison.OrdinalIgnoreCase))
                    continue;

                int idx;
                if (!TryParseUserLaunchOptionIndex(line.Key, UserLaunchOptionNameSuffix, out idx))
                    continue;

                if (!string.IsNullOrEmpty(line.Value) &&
                    string.Equals(line.Value.Trim(), nameToFind, StringComparison.OrdinalIgnoreCase))
                {
                    indices.Add(idx);
                }
            }

            return indices;
        }

        private static void SetUserLaunchOptionFields(IniFile iniFile, int index, string customName, string executable, string parameters, string workingDir)
        {
            string nameKey = UserLaunchOptionKeyPrefix + index + UserLaunchOptionNameSuffix;
            string exeKey = UserLaunchOptionKeyPrefix + index + UserLaunchOptionExecutableSuffix;
            string prmKey = UserLaunchOptionKeyPrefix + index + UserLaunchOptionParametersSuffix;
            string wdKey = UserLaunchOptionKeyPrefix + index + UserLaunchOptionWorkingDirSuffix;

            ServiceLocator.IniFileService.SetValue(iniFile, UserLaunchOptionsSection, nameKey, customName);
            ServiceLocator.IniFileService.SetValue(iniFile, UserLaunchOptionsSection, exeKey, executable);
            ServiceLocator.IniFileService.SetValue(iniFile, UserLaunchOptionsSection, prmKey, parameters);
            ServiceLocator.IniFileService.SetValue(iniFile, UserLaunchOptionsSection, wdKey, workingDir);
        }

        private static void RemoveUserLaunchOptionIndex(IniFile iniFile, int index)
        {
            string nameKey = UserLaunchOptionKeyPrefix + index + UserLaunchOptionNameSuffix;
            string exeKey = UserLaunchOptionKeyPrefix + index + UserLaunchOptionExecutableSuffix;
            string prmKey = UserLaunchOptionKeyPrefix + index + UserLaunchOptionParametersSuffix;
            string wdKey = UserLaunchOptionKeyPrefix + index + UserLaunchOptionWorkingDirSuffix;

            ServiceLocator.IniFileService.SetValue(iniFile, UserLaunchOptionsSection, nameKey, null, true);
            ServiceLocator.IniFileService.SetValue(iniFile, UserLaunchOptionsSection, exeKey, null, true);
            ServiceLocator.IniFileService.SetValue(iniFile, UserLaunchOptionsSection, prmKey, null, true);
            ServiceLocator.IniFileService.SetValue(iniFile, UserLaunchOptionsSection, wdKey, null, true);
        }

        // Async PICS fetch so callers can await without blocking the WinForms message pump.
        // Prefer catalog / in-memory / on-disk JSON, then resources/{appId}.vdf, then live PICS.
        public async Task<List<LaunchOption>> ExtractLaunchOptionsAsync(GameConfig game, CancellationToken cancellationToken = default)
        {
            if (TryGetEmptyListIfInvalidGame(game, out List<LaunchOption> early))
                return early;

            using (_steamProductInfo.HoldSession())
            {
                try
                {
                    AppInfoKeyValue appInfo = ResolveExistingAppInfo(game)
                        ?? await _steamProductInfo.WarmGameConfigAppInfoAsync(game, cancellationToken).ConfigureAwait(false);
                    return FinishExtractLaunchOptions(game, appInfo);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    ServiceLocator.LogService.LogError($"Failed to extract launch options for app {game.AppId}: {ex.Message}", ex);
                    return new List<LaunchOption>();
                }
            }
        }

        private static AppInfoKeyValue ResolveExistingAppInfo(GameConfig game)
        {
            if (game.Catalog?.AppInfo != null)
                return game.Catalog.AppInfo;

            if (game.AppInfo != null)
                return game.AppInfo;

            if (game.AppId != 0
                && AppCatalogSnapshotStore.TryLoad(game.AppId, out AppCatalogSnapshot snapshot)
                && snapshot?.AppInfo != null)
            {
                return snapshot.AppInfo;
            }

            return null;
        }

        // Same Steam/PICS extraction plus user.launch.options.ini merge as used before LaunchOptionsForm.
        public async Task<List<LaunchOption>> ExtractLaunchOptionsIncludingUserIniAsync(GameConfig game, CancellationToken cancellationToken = default)
        {
            List<LaunchOption> all = await ExtractLaunchOptionsAsync(game, cancellationToken).ConfigureAwait(false);
            if (all == null)
                all = new List<LaunchOption>();

            if (game != null && game.AppId != 0)
            {
                List<LaunchOption> userOptions = LoadUserLaunchOptions(game.AppId);
                if (userOptions != null && userOptions.Count > 0)
                    all.AddRange(userOptions);
            }

            return all;
        }

        private static bool TryGetEmptyListIfInvalidGame(GameConfig game, out List<LaunchOption> empty)
        {
            if (game == null)
            {
                ServiceLocator.LogService.LogWarning("ExtractLaunchOptions: game is null");
                empty = new List<LaunchOption>();
                return true;
            }
            if (game.AppId == 0)
            {
                empty = new List<LaunchOption>();
                return true;
            }
            empty = null;
            return false;
        }

        private List<LaunchOption> FinishExtractLaunchOptions(GameConfig game, AppInfoKeyValue appInfo)
        {
            if (appInfo == null)
            {
                ServiceLocator.LogService.LogWarning($"ExtractLaunchOptions: game assets AppInfoKeyValue root is null for app {game.AppId}");
                return new List<LaunchOption>();
            }

            var options = ExtractLaunchOptionsFromAppInfo(appInfo);
            ServiceLocator.LogService.LogDebug(
                $"ExtractLaunchOptions: app {game.AppId} ({game.AppName}) -> {options.Count} Windows launch option(s)");
            return options;
        }

        private List<LaunchOption> ExtractLaunchOptionsFromAppInfo(AppInfoKeyValue root)
        {
            var launchOptions = new List<LaunchOption>();
            if (!HasKvChildren(root))
                return launchOptions;

            AppInfoKeyValue appInfoNode = FindKvChild(root, SteamPicsKeyNames.AppInfo);
            AppInfoKeyValue targetNode = HasKvChildren(appInfoNode) ? appInfoNode : root;

            if (!HasKvChildren(targetNode))
                return launchOptions;

            ResolveLaunchNode(targetNode, out AppInfoKeyValue launchNode, out string launchPath);
            if (launchNode == null || !HasKvChildren(launchNode))
                return launchOptions;

            foreach (AppInfoKeyValue entry in launchNode.Children)
                TryAddLaunchOptionFromEntry(entry, launchPath, launchOptions);

            return launchOptions;
        }

        private void ResolveLaunchNode(AppInfoKeyValue targetNode, out AppInfoKeyValue launchNode, out string launchPath)
        {
            launchNode = null;
            launchPath = string.Empty;

            AppInfoKeyValue configNode = FindKvChild(targetNode, SteamPicsKeyNames.Config);
            if (HasKvChildren(configNode))
            {
                launchNode = FindKvChild(configNode, SteamPicsKeyNames.LaunchOverride);
                if (launchNode != null)
                {
                    launchPath = "config/launch_override";
                    return;
                }
                launchNode = FindKvChild(configNode, SteamPicsKeyNames.Launch);
                if (launchNode != null)
                {
                    launchPath = "config/launch";
                    return;
                }
            }

            AppInfoKeyValue commonNode = FindKvChild(targetNode, PathConstants.SteamAppsCommonDirectoryName);
            if (HasKvChildren(commonNode))
            {
                launchNode = FindKvChild(commonNode, SteamPicsKeyNames.Launch);
                if (launchNode != null)
                {
                    launchPath = "common/launch";
                    return;
                }
            }

            launchNode = FindKvChild(targetNode, SteamPicsKeyNames.Launch);
            if (launchNode != null)
                launchPath = "root/launch";
        }

        private void TryAddLaunchOptionFromEntry(AppInfoKeyValue launchOptionNode, string launchPath, List<LaunchOption> launchOptions)
        {
            if (!HasKvChildren(launchOptionNode))
                return;

            string entryKey = launchOptionNode.Name ?? string.Empty;
            var opt = new LaunchOption
            {
                Description = FindKvChild(launchOptionNode, SteamPicsKeyNames.Description)?.Value,
                Executable = KvValueOrAlternateKey(launchOptionNode, SteamPicsKeyNames.Executable, SteamPicsKeyNames.Launch),
                Type = FindKvChild(launchOptionNode, SteamPicsKeyNames.Type)?.Value,
                Parameters = KvValueOrAlternateKey(launchOptionNode, SteamPicsKeyNames.Arguments, SteamPicsKeyNames.CommandLine),
                WorkingDir = FindKvChild(launchOptionNode, SteamPicsKeyNames.WorkingDir)?.Value
            };

            bool isWindows = true;
            AppInfoKeyValue cfg = FindKvChild(launchOptionNode, SteamPicsKeyNames.Config);
            if (HasKvChildren(cfg))
            {
                AppInfoKeyValue oslistNode = FindKvChild(cfg, SteamPicsKeyNames.OsList);
                if (oslistNode != null)
                {
                    string oslist = oslistNode.Value ?? string.Empty;
                    isWindows = oslist.ToLowerInvariant().Contains("windows");
                }

                string betaKey = GetKvChildStringCaseInsensitive(cfg, SteamPicsKeyNames.BetaKey);
                if (!string.IsNullOrEmpty(betaKey))
                    opt.BetaKey = betaKey;

                string osArchCfg = GetKvChildStringCaseInsensitive(cfg, SteamPicsKeyNames.OsArch);
                if (!string.IsNullOrEmpty(osArchCfg))
                    opt.OsArch = osArchCfg;
            }

            if (string.IsNullOrEmpty(opt.OsArch))
            {
                string rootOsArch = GetKvChildStringCaseInsensitive(launchOptionNode, SteamPicsKeyNames.OsArch);
                if (!string.IsNullOrEmpty(rootOsArch))
                    opt.OsArch = rootOsArch;
            }

            bool osArchOk = HostMatchesLaunchOsArch(opt.OsArch);
            if (isWindows && osArchOk && (!string.IsNullOrEmpty(opt.Description) || !string.IsNullOrEmpty(opt.Executable)))
                launchOptions.Add(opt);
            else
            {
                string skipReason = !isWindows ? "not Windows" : (!osArchOk ? "osarch mismatch" : "missing description/executable");
                ServiceLocator.LogService.LogDebug(
                    $"Launch option skipped ({skipReason}) entry={entryKey} section={launchPath}");
            }
        }

        private static string KvValueOrAlternateKey(AppInfoKeyValue parent, string primaryKey, string fallbackKey)
        {
            AppInfoKeyValue primary = FindKvChild(parent, primaryKey);
            if (primary != null)
                return primary.Value;
            return FindKvChild(parent, fallbackKey)?.Value;
        }

        private static bool HasKvChildren(AppInfoKeyValue k) => k?.Children != null && k.Children.Count > 0;

        private static AppInfoKeyValue FindKvChild(AppInfoKeyValue parent, string name)
        {
            if (parent?.Children == null || string.IsNullOrEmpty(name))
                return null;
            foreach (AppInfoKeyValue c in parent.Children)
            {
                if (c != null && string.Equals(c.Name, name, StringComparison.Ordinal))
                    return c;
            }
            return null;
        }

        private static string GetKvChildStringCaseInsensitive(AppInfoKeyValue parent, string keyName)
        {
            if (parent?.Children == null || string.IsNullOrEmpty(keyName))
                return null;
            foreach (AppInfoKeyValue c in parent.Children)
            {
                if (c != null && c.Name.Equals(keyName, StringComparison.OrdinalIgnoreCase))
                {
                    string s = c.Value;
                    return string.IsNullOrEmpty(s) ? null : s.Trim();
                }
            }
            return null;
        }

        public bool ShouldExcludeRestrictedLaunchTypes(AppDataService appDataService = null)
        {
            var appData = appDataService ?? ServiceLocator.AppDataService;
            return !appData.LoadApplicationSettings().FullLaunchOptions;
        }

        public List<LaunchOption> FilterLaunchOptionsForCurrentSettings(List<LaunchOption> allOptions, AppDataService appDataService = null)
        {
            return FilterLaunchOptionsForUi(allOptions, ShouldExcludeRestrictedLaunchTypes(appDataService));
        }

        public List<LaunchOption> FilterLaunchOptionsForUi(List<LaunchOption> options, bool excludeRestrictedTypes)
        {
            if (options == null)
                return new List<LaunchOption>();

            // Selectable rows only (silent type=none stripped). Restricted types honor Show Extra / FullLaunchOptions.
            var filtered = FilterOptions(options, excludeRestrictedTypes);

            // Steam: when alternates exist, the best silent type=none becomes the default "Play" row beside them.
            // Arch-only type=none lists stay empty here so launch auto-picks without a dialog.
            if (filtered.Count > 0)
            {
                LaunchOption bestAuto = PickBestAutomaticLaunchOption(
                    options.Where(IsSteamPlatformAutoLaunchOption).ToList());
                if (bestAuto != null && !filtered.Any(o => ReferenceEquals(o, bestAuto)))
                    filtered.Insert(0, bestAuto);
            }

            return filtered
                .OrderBy(GetLaunchOptionUiSortRank)
                .ToList();
        }

        // Match a LAN invite hint to a local option so Accept can skip the picker.
        // Prefer executable, then description; type / osarch / betakey break ties. Ambiguous → false.
        // When the hint executable includes a directory, require a relative-path match (no filename-only fallback).
        public static bool TryMatchLaunchOptionHint(
            IReadOnlyList<LaunchOption> candidates,
            LanLaunchOptionHint hint,
            out LaunchOption matched)
        {
            matched = null;
            if (hint == null || hint.PreferLibraryPath || candidates == null || candidates.Count == 0)
                return false;
            if (!hint.HasMatchableFields)
                return false;

            string wantExe = LanLaunchOptionHint.NormalizeExecutableKey(hint.Executable);
            string wantDesc = string.IsNullOrWhiteSpace(hint.Description) ? string.Empty : hint.Description.Trim();
            string wantType = string.IsNullOrWhiteSpace(hint.Type) ? string.Empty : hint.Type.Trim();
            string wantArch = string.IsNullOrWhiteSpace(hint.OsArch) ? string.Empty : hint.OsArch.Trim();
            string wantBeta = string.IsNullOrWhiteSpace(hint.BetaKey) ? string.Empty : hint.BetaKey.Trim();

            List<LaunchOption> pool = candidates.Where(o => o != null).ToList();
            if (pool.Count == 0)
                return false;

            if (!string.IsNullOrEmpty(wantExe))
            {
                var byExe = pool
                    .Where(o => string.Equals(
                        LanLaunchOptionHint.NormalizeExecutableKey(o.Executable),
                        wantExe,
                        StringComparison.OrdinalIgnoreCase))
                    .ToList();

                // Bare filename only: allow matching by file name when relative paths differ across installs.
                if (byExe.Count == 0 && wantExe.IndexOf('\\') < 0)
                {
                    byExe = pool
                        .Where(o => string.Equals(
                            Path.GetFileName(LanLaunchOptionHint.NormalizeExecutableKey(o.Executable)),
                            wantExe,
                            StringComparison.OrdinalIgnoreCase))
                        .ToList();
                }

                if (byExe.Count == 1)
                {
                    if (!AllowsSilentInviteLaunch(byExe[0]))
                        return false;
                    matched = byExe[0];
                    return true;
                }

                if (byExe.Count > 1)
                    pool = byExe;
                else
                    return false;
            }
            else if (!string.IsNullOrEmpty(wantDesc))
            {
                var byDesc = pool
                    .Where(o => string.Equals(
                        (o.Description ?? string.Empty).Trim(),
                        wantDesc,
                        StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (byDesc.Count == 0)
                    return false;
                pool = byDesc;
            }
            else
            {
                return false;
            }

            if (!string.IsNullOrEmpty(wantDesc) && pool.Count > 1)
            {
                var narrowed = pool
                    .Where(o => string.Equals(
                        (o.Description ?? string.Empty).Trim(),
                        wantDesc,
                        StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (narrowed.Count > 0)
                    pool = narrowed;
            }

            if (!string.IsNullOrEmpty(wantType) && pool.Count > 1)
            {
                var narrowed = pool
                    .Where(o => string.Equals(
                        (o.Type ?? string.Empty).Trim(),
                        wantType,
                        StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (narrowed.Count > 0)
                    pool = narrowed;
            }

            if (!string.IsNullOrEmpty(wantArch) && pool.Count > 1)
            {
                var narrowed = pool
                    .Where(o => string.Equals(
                        (o.OsArch ?? string.Empty).Trim(),
                        wantArch,
                        StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (narrowed.Count > 0)
                    pool = narrowed;
            }

            if (!string.IsNullOrEmpty(wantBeta) && pool.Count > 1)
            {
                var narrowed = pool
                    .Where(o => string.Equals(
                        (o.BetaKey ?? string.Empty).Trim(),
                        wantBeta,
                        StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (narrowed.Count > 0)
                    pool = narrowed;
            }

            if (pool.Count != 1)
                return false;

            matched = pool[0];
            if (!AllowsSilentInviteLaunch(matched))
            {
                matched = null;
                return false;
            }

            return true;
        }

        // Restricted / user / beta options stay a conscious picker choice — never silent from a peer hint.
        public static bool AllowsSilentInviteLaunch(LaunchOption option)
        {
            if (option == null)
                return false;

            if (!string.IsNullOrWhiteSpace(option.BetaKey))
                return false;

            if (LaunchOption.IsRestrictedLaunchOptionType(option.Type))
                return false;

            if (!string.IsNullOrEmpty(option.Type)
                && option.Type.Equals(SteamPicsKeyNames.LaunchOptionTypeUser, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return true;
        }

        // Silent type=none (no description): OS/arch routing. Described type=none stays selectable like Steam.
        public static bool IsSteamPlatformAutoLaunchOption(LaunchOption option)
        {
            return option != null && option.IsSteamPlatformAutoLaunchType();
        }

        // default / silent none first (Steam's primary Play), then untitled, then named extras.
        private static int GetLaunchOptionUiSortRank(LaunchOption opt)
        {
            if (opt == null)
                return 100;

            string t = opt.Type != null ? opt.Type.Trim() : string.Empty;
            if (t.Equals(SteamPicsKeyNames.Default, StringComparison.OrdinalIgnoreCase))
                return 0;
            if (opt.IsSteamPlatformAutoLaunchType())
                return 1;
            if (string.IsNullOrEmpty(t))
                return 2;
            return 3;
        }

        // Prefer games.ini Path when a type=none Steam entry would start a different existing executable.
        public static bool ShouldPreferStoredExecutableOverAutomaticOption(GameConfig game, LaunchOption automaticOption)
        {
            if (game == null || automaticOption == null || !IsSteamPlatformAutoLaunchOption(automaticOption))
                return false;
            if (string.IsNullOrWhiteSpace(automaticOption.Executable))
                return false;
            if (!GameFolderPathHelper.TryResolveStoredExecutable(game, out string storedExe))
                return false;

            string baseFolder = GameFolderPathHelper.GetLaunchBaseGameFolder(game);
            if (!PathValidationHelper.TryResolveAndValidatePath(baseFolder, automaticOption.Executable.Trim(), out string optionExe)
                || !File.Exists(optionExe))
                return false;

            return !string.Equals(
                Path.GetFullPath(storedExe),
                Path.GetFullPath(optionExe),
                StringComparison.OrdinalIgnoreCase);
        }

        // When the picker has nothing user-visible, Steam still launches: prefer default, then native osarch among type=none.
        public static LaunchOption PickBestAutomaticLaunchOption(IList<LaunchOption> options)
        {
            if (options == null || options.Count == 0)
                return null;

            LaunchOption best = null;
            int bestScore = int.MinValue;
            for (int i = 0; i < options.Count; i++)
            {
                LaunchOption opt = options[i];
                if (opt == null)
                    continue;
                int score = ScoreAutomaticLaunchOption(opt);
                if (best == null || score > bestScore)
                {
                    best = opt;
                    bestScore = score;
                }
            }
            return best;
        }

        private static int ScoreAutomaticLaunchOption(LaunchOption opt)
        {
            int score = 0;
            string t = opt.Type != null ? opt.Type.Trim() : string.Empty;
            if (t.Equals(SteamPicsKeyNames.Default, StringComparison.OrdinalIgnoreCase))
                score += 1000;
            else if (t.Equals(SteamPicsKeyNames.LaunchOptionTypeNone, StringComparison.OrdinalIgnoreCase))
                score += 100;
            else if (string.IsNullOrEmpty(t))
                score += 50;

            score += ScoreOsArchPreference(opt.OsArch);
            if (string.IsNullOrWhiteSpace(opt.Parameters))
                score += 8;
            return score;
        }

        // Prefer native arch; 32-bit remains eligible on 64-bit Windows but loses to 64-bit / unspecified.
        private static int ScoreOsArchPreference(string osArchFromVdf)
        {
            bool osIs64Bit = Environment.Is64BitOperatingSystem;
            if (string.IsNullOrWhiteSpace(osArchFromVdf))
                return osIs64Bit ? 40 : 50;

            string s = osArchFromVdf.Trim().ToLowerInvariant();
            bool is64 = s == "64" || s == "win64" || s == "x64" || s == "amd64" ||
                        (s.IndexOf("64", StringComparison.Ordinal) >= 0 && s.IndexOf("32", StringComparison.Ordinal) < 0);
            bool is32 = s == "32" || s == "win32" || s == "x86" || s == "i386" ||
                        (s.IndexOf("32", StringComparison.Ordinal) >= 0 && s.IndexOf("64", StringComparison.Ordinal) < 0);

            if (osIs64Bit)
            {
                if (is64)
                    return 50;
                if (is32)
                    return 10;
                return 30;
            }

            if (is32)
                return 50;
            if (is64)
                return 0;
            return 40;
        }

        public static int FindDefaultLaunchOptionIndex(IList<LaunchOption> options)
        {
            if (options == null || options.Count == 0)
                return 0;
            for (int i = 0; i < options.Count; i++)
            {
                string t = options[i].Type;
                if (!string.IsNullOrEmpty(t) && t.Equals("default", StringComparison.OrdinalIgnoreCase))
                    return i;
            }

            // Northgard-like titles expose only option1 rows on Windows (no default type).
            for (int i = 0; i < options.Count; i++)
            {
                LaunchOption opt = options[i];
                if (opt == null)
                    continue;
                string t = opt.Type != null ? opt.Type.Trim() : string.Empty;
                if (!t.Equals("option1", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (string.IsNullOrWhiteSpace(opt.Description))
                    continue;
                if (!string.IsNullOrWhiteSpace(opt.Parameters))
                    continue;
                return i;
            }

            return 0;
        }

        public static bool LaunchOptionMatchesFields(LaunchOption option, string executable, string parameters, string workingDir)
        {
            if (option == null)
                return false;
            return string.Equals(NormalizeLaunchToken(option.Executable), NormalizeLaunchToken(executable), StringComparison.OrdinalIgnoreCase)
                && string.Equals(NormalizeLaunchToken(option.Parameters), NormalizeLaunchToken(parameters), StringComparison.OrdinalIgnoreCase)
                && string.Equals(NormalizeLaunchToken(option.WorkingDir), NormalizeLaunchToken(workingDir), StringComparison.OrdinalIgnoreCase);
        }

        public static string NormalizeLaunchToken(string value)
        {
            if (string.IsNullOrEmpty(value))
                return string.Empty;
            return value.Trim().Replace('/', Path.DirectorySeparatorChar);
        }

        public static string ToDisplayPathForGameFolder(string launchPath, string gameFolder)
        {
            string normalized = NormalizeLaunchToken(launchPath);
            if (string.IsNullOrEmpty(normalized))
                return string.Empty;

            if (!string.IsNullOrEmpty(gameFolder) &&
                Directory.Exists(gameFolder) &&
                Path.IsPathRooted(normalized))
            {
                return PathValidationHelper.ToDisplayPathRelativeToGameFolder(normalized, gameFolder);
            }

            return normalized;
        }

        public static string FormatLaunchOptionComboLabel(LaunchOption option, string gameDisplayName)
        {
            if (option == null)
                return string.Empty;

            string baseLabel;
            if (!string.IsNullOrEmpty(option.Description))
                baseLabel = option.Description.Trim();
            else if (!string.IsNullOrWhiteSpace(gameDisplayName))
                baseLabel = gameDisplayName.Trim();
            else if (!string.IsNullOrEmpty(option.Executable))
                baseLabel = option.Executable.Trim();
            else
                baseLabel = "Launch option";

            if (!option.IsHiddenWhenFullLaunchOptionsOff())
                return baseLabel;

            var tags = new List<string>();

            if (!string.IsNullOrEmpty(option.BetaKey))
                tags.Add("beta");

            if (!string.IsNullOrEmpty(option.Type))
            {
                string t = option.Type.Trim();
                if (!t.Equals(SteamPicsKeyNames.Default, StringComparison.OrdinalIgnoreCase))
                {
                    if (t.Equals(SteamPicsKeyNames.LaunchOptionTypeBetaKey, StringComparison.OrdinalIgnoreCase) ||
                        t.Equals(SteamPicsKeyNames.LaunchOptionTypeBeta, StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.IsNullOrEmpty(option.BetaKey))
                            tags.Add("beta");
                    }
                    else if (t.Equals(SteamPicsKeyNames.LaunchOptionTypeDeveloper, StringComparison.OrdinalIgnoreCase))
                    {
                        tags.Add("dev");
                    }
                    else
                    {
                        tags.Add(t.ToLowerInvariant());
                    }
                }
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var unique = new List<string>();
            foreach (var tag in tags)
            {
                if (seen.Add(tag))
                    unique.Add(tag);
            }

            if (unique.Count == 0)
                return baseLabel;

            return string.Join(" ", unique.Select(x => "[" + x + "]")) + " - " + baseLabel;
        }

        public static bool LaunchFieldsMatchBaseline(string executable, string parameters, string workingDir, GameConfig baseline)
        {
            if (baseline == null)
                return true;

            var baselineOption = new LaunchOption
            {
                Executable = baseline.Path,
                Parameters = baseline.Parameters,
                WorkingDir = baseline.WorkingDirectory
            };

            return LaunchOptionMatchesFields(
                baselineOption,
                executable ?? string.Empty,
                parameters ?? string.Empty,
                workingDir ?? string.Empty);
        }

        public static int FindBestMatchingLaunchOptionIndex(IList<LaunchOption> options, string executable, string parameters, string workingDir)
        {
            if (options == null || options.Count == 0)
                return -1;

            string exe = executable != null ? executable.Trim() : string.Empty;
            string prm = parameters != null ? parameters.Trim() : string.Empty;
            string wd = workingDir != null ? workingDir.Trim() : string.Empty;

            for (int i = 0; i < options.Count; i++)
            {
                if (LaunchOptionMatchesFields(options[i], exe, prm, wd))
                    return i;
            }

            return -1;
        }

        public static string ResolveGameDisplayName(string formGameName, string configGameName)
        {
            if (!string.IsNullOrWhiteSpace(formGameName))
                return formGameName.Trim();
            if (!string.IsNullOrWhiteSpace(configGameName))
                return configGameName.Trim();
            return string.Empty;
        }

        public static bool IsUserLaunchOption(LaunchOption option)
        {
            return option != null &&
                   !string.IsNullOrEmpty(option.Type) &&
                   option.Type.Equals("user", StringComparison.OrdinalIgnoreCase);
        }

        public static ulong ResolveLaunchOptionAppId(GameConfig game, string appIdText)
        {
            ulong appId = game != null ? game.AppId : 0;
            if (appId == 0 && !string.IsNullOrWhiteSpace(appIdText) && ulong.TryParse(appIdText.Trim(), out ulong parsed))
                appId = parsed;
            return appId;
        }

        public static bool IsMatchingUserLaunchOption(LaunchOption option, string customName)
        {
            return IsUserLaunchOption(option) &&
                   string.Equals(option.Description ?? string.Empty, customName ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        public static int FindUserLaunchOptionIndexByName(IList<LaunchOption> options, string customName)
        {
            if (options == null || options.Count == 0 || string.IsNullOrWhiteSpace(customName))
                return -1;

            for (int i = 0; i < options.Count; i++)
            {
                if (IsMatchingUserLaunchOption(options[i], customName))
                    return i;
            }

            return -1;
        }

        public static string NormalizeCustomLaunchOptionName(string customName)
        {
            return string.IsNullOrWhiteSpace(customName) ? string.Empty : customName.Trim();
        }

        private List<LaunchOption> FilterOptions(List<LaunchOption> options, bool excludeConfigType)
        {
            if (options == null)
                return new List<LaunchOption>();

            return options.Where(opt =>
            {
                if (opt == null)
                    return false;

                // Silent type=none stays out of the base list; FilterLaunchOptionsForUi may re-add the best one.
                if (opt.IsSteamPlatformAutoLaunchType())
                    return false;

                if (!excludeConfigType)
                    return true;

                // User options are tagged "hidden" but must never be filtered out by the "extra options" checkbox.
                if (!string.IsNullOrEmpty(opt.Type) && opt.Type.Equals("user", StringComparison.OrdinalIgnoreCase))
                    return true;

                return !opt.IsHiddenWhenFullLaunchOptionsOff();
            }).ToList();
        }

        private static bool HostCpuIsArm64()
        {
            try
            {
                return RuntimeInformation.OSArchitecture == Architecture.Arm64;
            }
            catch
            {
                return false;
            }
        }

        // Steam shows 32-bit options on 64-bit Windows (WoW64). Only 64-bit-only and arm64-only entries are host-gated.
        private static bool HostMatchesLaunchOsArch(string osArchFromVdf)
        {
            if (string.IsNullOrWhiteSpace(osArchFromVdf))
                return true;

            string s = osArchFromVdf.Trim().ToLowerInvariant();
            bool osIs64Bit = Environment.Is64BitOperatingSystem;

            if (s == "arm64" || s == "aarch64")
                return HostCpuIsArm64();

            if (s == "64" || s == "win64" || s == "x64" || s == "amd64")
                return osIs64Bit;

            if (s == "32" || s == "win32" || s == "x86" || s == "i386")
                return true;

            if (s.IndexOf("arm64", StringComparison.Ordinal) >= 0 || s.IndexOf("aarch64", StringComparison.Ordinal) >= 0)
                return HostCpuIsArm64();

            bool has64 = s.IndexOf("64", StringComparison.Ordinal) >= 0;
            bool has32 = s.IndexOf("32", StringComparison.Ordinal) >= 0;
            if (has64 && !has32)
                return osIs64Bit;
            if (has32 && !has64)
                return true;

            return true;
        }

    }
}

