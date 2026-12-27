using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AppDataKit;
using SmartGoldbergEmu.JsonKit;
using SmartGoldbergEmu.Abstractions;
using SmartGoldbergEmu.Constants;
using SmartGoldbergEmu.Helpers;
using SmartGoldbergEmu.Models;
using SmartGoldbergEmu;

namespace SmartGoldbergEmu.Services
{
    public class AchievementService
    {
        private enum SteamAchievementFetchStatus
        {
            InvalidApiKey,
            Success,
            EmptyList,
            ApiError
        }

        private struct SteamAchievementFetchResult
        {
            public SteamAchievementFetchStatus Status;
            public List<CAchievement> Achievements;
            public string ApiErrorCode;
            public Exception Failure;
            public AchievementsSection Section;
        }

        // Progress UI differs by caller: main menu (per-image), add-game status bar only, or add-game with step text.
        private enum AchievementProgressMode
        {
            None,
            Menu,
            AddSaveBarOnly,
            AddSaveVerbose
        }

        private static bool ProgressActive(AchievementProgressMode mode) => mode != AchievementProgressMode.None;

        private static bool ProgressIsMenu(AchievementProgressMode mode) => mode == AchievementProgressMode.Menu;

        private static bool ProgressIsAddSave(AchievementProgressMode mode) =>
            mode == AchievementProgressMode.AddSaveBarOnly || mode == AchievementProgressMode.AddSaveVerbose;

        private static bool ProgressBarOnly(AchievementProgressMode mode) =>
            mode == AchievementProgressMode.AddSaveBarOnly;

        private static string GetAddSaveGameDisplayName(GameConfig app)
        {
            if (app == null || string.IsNullOrWhiteSpace(app.AppName))
                return "game";
            return app.AppName.Trim();
        }

        private void ReportAddSaveDownloadingIconsProgress(
            GameConfig app,
            AchievementProgressMode progressMode,
            int current,
            int total)
        {
            ReportAddSaveStep(
                progressMode,
                AddGameStatusMessages.DownloadingAchievementIcons(GetAddSaveGameDisplayName(app), current, total));
        }

        private void ReportAddSaveStep(AchievementProgressMode progressMode, string message)
        {
            if (_taskReportService == null || !ProgressBarOnly(progressMode))
                return;
            _taskReportService.SetMessage(message);
        }

        private readonly ITaskReportService _taskReportService;
        private readonly string _language;

        private static string GetSteamSettingsFolder(GameConfig app) =>
            PathConstants.GetGameSteamSettingsPath(app.AppId);

        private static string GetAchievementsFilePath(GameConfig app) =>
            Path.Combine(GetSteamSettingsFolder(app), AchievementConstants.AchievementsFileName);

        private static string GetAchievementImagesFolder(GameConfig app) =>
            Path.Combine(GetSteamSettingsFolder(app), AchievementConstants.AchievementImagesFolder);

        private static string _cachedPlaceholderImagePath;
        private static readonly object _placeholderPathLock = new object();
        private static byte[] _placeholderJpegBytes;
        private static readonly object _placeholderJpegBytesLock = new object();

        private static bool TryLoadAchievementPlaceholderBitmap(out Bitmap bitmap)
        {
            bitmap = null;
            if (EmbeddedAssemblyResourceHelper.TryLoadBitmap(
                    typeof(AchievementService),
                    PathConstants.LauncherAchievementPlaceholderImageFileName,
                    out Bitmap embedded))
            {
                bitmap = embedded;
                return true;
            }

            string diskPath = ResolveAchievementPlaceholderImagePathOnDisk();
            if (string.IsNullOrEmpty(diskPath))
                return false;

            try
            {
                bitmap = new Bitmap(diskPath);
                return true;
            }
            catch
            {
                return false;
            }
        }

        // Dev/layout fallback when running without a full build embed (e.g. loose file in repo tree).
        private static string ResolveAchievementPlaceholderImagePathOnDisk()
        {
            if (_cachedPlaceholderImagePath != null)
                return _cachedPlaceholderImagePath;
            lock (_placeholderPathLock)
            {
                if (_cachedPlaceholderImagePath != null)
                    return _cachedPlaceholderImagePath;
                var baseDir = AppDomain.CurrentDomain.BaseDirectory;
                var assemblyDir = Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location);
                var paths = new[]
                {
                    Path.Combine(baseDir, PathConstants.LauncherResourcesFolderName, PathConstants.LauncherImagesSubfolderName, PathConstants.LauncherAchievementPlaceholderImageFileName),
                    Path.Combine(assemblyDir ?? "", PathConstants.LauncherResourcesFolderName, PathConstants.LauncherImagesSubfolderName, PathConstants.LauncherAchievementPlaceholderImageFileName),
                    Path.Combine(baseDir, "..", "..", PathConstants.LauncherResourcesFolderName, PathConstants.LauncherImagesSubfolderName, PathConstants.LauncherAchievementPlaceholderImageFileName)
                };
                _cachedPlaceholderImagePath = paths.FirstOrDefault(File.Exists);
                return _cachedPlaceholderImagePath;
            }
        }

        private static string GetAchievementImageRelativePath(string achievementName, bool grayscale) =>
            AchievementConstants.AchievementImagesFolder + "/" + achievementName + (grayscale ? "_gray" : "") + ".jpg";

        private static string JString(JsonObject o, string key)
        {
            var t = o?[key];
            return t != null ? t.ToString() : string.Empty;
        }

        private static string JStringFirst(JsonObject o, params string[] keys)
        {
            if (o == null || keys == null)
                return string.Empty;
            foreach (var key in keys)
            {
                var t = o[key];
                if (t != null)
                    return t.ToString();
            }
            return string.Empty;
        }

        private static bool BoolFromFirstPresentKey(JsonObject o, string[] keys)
        {
            if (o == null)
                return false;
            foreach (var key in keys)
            {
                if (o[key] != null)
                    return ToBool(o[key]);
            }
            return false;
        }

        private static bool AnyPositiveLongKey(JsonObject o, string[] keys)
        {
            if (o == null)
                return false;
            foreach (var key in keys)
            {
                if (o[key] != null && ToLong(o[key]) > 0)
                    return true;
            }
            return false;
        }

        private static bool TryWritePlaceholderJpeg(string destPath)
        {
            byte[] jpeg = GetPlaceholderJpegBytes();
            if (jpeg == null || jpeg.Length == 0)
                return false;

            try
            {
                File.WriteAllBytes(destPath, jpeg);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static byte[] GetPlaceholderJpegBytes()
        {
            lock (_placeholderJpegBytesLock)
            {
                if (_placeholderJpegBytes != null)
                    return _placeholderJpegBytes;

                if (!TryLoadAchievementPlaceholderBitmap(out Bitmap bmp) || bmp == null)
                    return null;

                try
                {
                    using (bmp)
                    using (var ms = new MemoryStream())
                    {
                        bmp.Save(ms, ImageFormat.Jpeg);
                        _placeholderJpegBytes = ms.ToArray();
                    }
                }
                catch
                {
                    return null;
                }

                return _placeholderJpegBytes;
            }
        }

        private static bool IsPlaceholderAchievementImage(string localPath)
        {
            try
            {
                byte[] placeholder = GetPlaceholderJpegBytes();
                if (placeholder == null || placeholder.Length == 0 || !File.Exists(localPath))
                    return false;

                var info = new FileInfo(localPath);
                if (info.Length != placeholder.Length)
                    return false;

                using (var stream = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    var buffer = new byte[4096];
                    int offset = 0;
                    while (offset < placeholder.Length)
                    {
                        int toRead = Math.Min(buffer.Length, placeholder.Length - offset);
                        int read = stream.Read(buffer, 0, toRead);
                        if (read <= 0)
                            return false;
                        for (int i = 0; i < read; i++)
                        {
                            if (buffer[i] != placeholder[offset + i])
                                return false;
                        }
                        offset += read;
                    }

                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool TrySavePlaceholderAsJpeg(string destPath)
        {
            byte[] placeholder = GetPlaceholderJpegBytes();
            if (placeholder == null || placeholder.Length == 0)
                return false;

            try
            {
                File.WriteAllBytes(destPath, placeholder);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public AchievementService(
            ITaskReportService feedbackReporter = null,
            string language = null)
        {
            _taskReportService = feedbackReporter;
            _language = language ?? "english";
        }

        private void ShowFeedbackAndClear(string message, bool showProgress, TaskReportKind? type = null)
        {
            if (!showProgress || _taskReportService == null)
                return;

            if (type.HasValue)
                _taskReportService.SetMessageWithAutoClear(message, type.Value);
            else
                _taskReportService.SetMessageWithAutoClear(message);
            _taskReportService.SetProgress(0, 0);
        }

        private void ClearAddSaveAchievementProgress()
        {
            _taskReportService?.SetMessage(string.Empty);
            _taskReportService?.SetProgress(0, 0);
        }

        private async Task<SteamAchievementFetchResult> FetchAchievementSchemaFromSteamAsync(
            ulong appId,
            bool showRetrieveStatusMessage)
        {
            Program.LogService?.LogDebug($"Fetching achievements with language: {_language}");
            if (showRetrieveStatusMessage)
                _taskReportService?.SetMessage("Retrieving achievement data... Please wait.");

            try
            {
                AchievementsSection section = await ServiceLocator.AppDataKitBridgeService
                    .FetchAchievementsAsync(appId, _language)
                    .ConfigureAwait(false);

                return ClassifyAchievementsSection(section);
            }
            catch (OperationCanceledException)
            {
                return new SteamAchievementFetchResult
                {
                    Failure = new RequestTimeoutException("AppDataKit achievements")
                };
            }
            catch (Exception ex)
            {
                var errorMsg = $"Unexpected error: {ex.Message}";
                Program.LogService?.LogError(errorMsg, ex);
                return new SteamAchievementFetchResult
                {
                    Failure = new AchievementException(errorMsg, appId.ToString(), ex)
                };
            }
        }

        private static SteamAchievementFetchResult ClassifyAchievementsSection(AchievementsSection section)
        {
            if (section == null)
                return new SteamAchievementFetchResult { Status = SteamAchievementFetchStatus.EmptyList };

            if (section.Status == SnapshotSectionStatus.Unavailable
                && !string.IsNullOrEmpty(section.Error)
                && section.Error.IndexOf("API key", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return new SteamAchievementFetchResult { Status = SteamAchievementFetchStatus.InvalidApiKey, Section = section };
            }

            if (section.Status == SnapshotSectionStatus.Error)
            {
                return new SteamAchievementFetchResult
                {
                    Status = SteamAchievementFetchStatus.ApiError,
                    ApiErrorCode = string.IsNullOrWhiteSpace(section.Error) ? "error" : section.Error,
                    Section = section
                };
            }

            List<CAchievement> achievements = MapKitAchievements(section);
            if (achievements == null || achievements.Count == 0)
                return new SteamAchievementFetchResult { Status = SteamAchievementFetchStatus.EmptyList, Section = section };

            return new SteamAchievementFetchResult
            {
                Status = SteamAchievementFetchStatus.Success,
                Achievements = achievements,
                Section = section
            };
        }

        private static List<CAchievement> MapKitAchievements(AchievementsSection section)
        {
            if (section?.Items == null || section.Items.Count == 0)
                return null;

            var list = new List<CAchievement>(section.Items.Count);
            foreach (AchievementSchemaEntry entry in section.Items)
            {
                if (entry == null || string.IsNullOrWhiteSpace(entry.Name))
                    continue;

                list.Add(new CAchievement
                {
                    name = entry.Name,
                    displayName = entry.DisplayName ?? string.Empty,
                    description = entry.Description ?? string.Empty,
                    hidden = entry.Hidden ? 1 : 0,
                    icon = entry.IconUrl ?? string.Empty,
                    icongray = entry.IconGrayUrl ?? string.Empty,
                    icon_gray = entry.IconGrayUrl ?? string.Empty,
                    unlock_percentage = entry.UnlockPercentage
                });
            }

            return list;
        }

        // Add-mode preview is in-memory only; strip Steam CDN URLs so UI does not try to load remote icons.
        private static void ClearAchievementIconUrlsForPreview(List<CAchievement> achievements)
        {
            if (achievements == null)
                return;
            foreach (CAchievement achievement in achievements)
            {
                if (achievement == null)
                    continue;
                achievement.icon = string.Empty;
                achievement.icongray = string.Empty;
                achievement.icon_gray = string.Empty;
            }
        }

        private async Task<bool> CompleteDummyGenerationAsync(
            GameConfig app,
            AchievementProgressMode progressMode,
            DummyAchievementReason reason,
            string successMessage,
            string failureMessage)
        {
            bool active = ProgressActive(progressMode);
            ReportAddSaveStep(progressMode, AddGameStatusMessages.CreatingPlaceholderAchievement(GetAddSaveGameDisplayName(app)));
            bool created = EnsureDummyAchievementAndFiles(app, reason, progressMode);
            if (active && ProgressIsAddSave(progressMode) && created)
            {
                if (ProgressBarOnly(progressMode))
                {
                    _taskReportService?.SetProgress(1, 1);
                    return created;
                }

                _taskReportService?.SetMessage("Generating achievements 1/1");
                _taskReportService?.SetProgress(1, 1);
                ClearAddSaveAchievementProgress();
                return created;
            }

            ShowFeedbackAndClear(
                created ? successMessage : failureMessage,
                active,
                created ? (TaskReportKind?)null : TaskReportKind.Error);
            return created;
        }

        #region Achievement Checking

        // gbe_fork runtime progress file (%AppData%\GSE Saves\{appId}\achievements.json), not steam_settings schema.
        public HashSet<string> LoadUserUnlockedAchievementKeysFromSaves(ulong appId)
        {
            var unlocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                var emulatorConfigService = ServiceLocator.EmulatorConfigService;
                if (emulatorConfigService == null)
                    return unlocked;

                string savesPath = emulatorConfigService.GetGameSavesPath(appId);
                if (string.IsNullOrEmpty(savesPath))
                    return unlocked;

                string path = Path.Combine(savesPath, AchievementConstants.AchievementsFileName);
                if (!File.Exists(path))
                    return unlocked;

                string json;
                // Goldberg may keep this file open while the game is running.
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(fs))
                    json = reader.ReadToEnd();

                if (string.IsNullOrWhiteSpace(json))
                    return unlocked;

                var token = JsonValue.Parse(json);
                var root = token as JsonObject;
                if (root == null)
                    return unlocked;

                // Flat { "ACH_NAME": {...} } or wrapped { "achievements": { ... } } depending on emulator build.
                JsonObject data = root;
                JsonValue nested = root["achievements"];
                if (nested != null && nested.Type == JsonValueKind.Object)
                    data = (JsonObject)nested;

                foreach (var prop in data.Properties())
                {
                    if (IsUserSavesAchievementUnlocked(prop.Value))
                        unlocked.Add(prop.Name);
                }
            }
            catch
            {
                return unlocked;
            }

            return unlocked;
        }

        public void ApplyUserUnlockStateFromSaves(List<AchievementPreviewData> achievements, ulong appId)
        {
            if (achievements == null || achievements.Count == 0 || appId == 0)
                return;

            var userUnlockedKeys = LoadUserUnlockedAchievementKeysFromSaves(appId);
            if (userUnlockedKeys == null || userUnlockedKeys.Count == 0)
                return;

            for (int i = 0; i < achievements.Count; i++)
            {
                var achievement = achievements[i];
                if (achievement == null || achievement.IsUnlocked)
                    continue;

                if (!string.IsNullOrEmpty(achievement.Name) && userUnlockedKeys.Contains(achievement.Name))
                {
                    achievement.IsUnlocked = true;
                    continue;
                }

                // Dummy achievements use Goldberg placeholder keys instead of a Steam API name.
                string key3 = string.Format("ACHIEVEMENT_{0:D3}", i);
                if (userUnlockedKeys.Contains(key3))
                {
                    achievement.IsUnlocked = true;
                    continue;
                }

                string keyPlain = "ACHIEVEMENT_" + i.ToString();
                if (userUnlockedKeys.Contains(keyPlain))
                    achievement.IsUnlocked = true;
            }
        }

        public List<AchievementPreviewData> ParseAchievementPreviewData(string achievementsJson)
        {
            var result = new List<AchievementPreviewData>();
            if (string.IsNullOrWhiteSpace(achievementsJson))
                return result;

            try
            {
                var token = JsonValue.Parse(achievementsJson);
                var achievementsArray = token as JsonArray;
                if (achievementsArray == null)
                    return result;

                foreach (var achievementToken in achievementsArray.OfType<JsonObject>())
                {
                    bool isUnlocked = ParseAchievementUnlockedState(achievementToken);
                    bool isHidden = ParseAchievementHiddenState(achievementToken);
                    result.Add(new AchievementPreviewData
                    {
                        Name = JString(achievementToken, "name"),
                        DisplayName = JString(achievementToken, "displayName"),
                        Description = JString(achievementToken, "description"),
                        IconPath = JString(achievementToken, "icon"),
                        GrayIconPath = JStringFirst(achievementToken, "icon_gray", "icongray"),
                        IsUnlocked = isUnlocked,
                        IsHidden = isHidden
                    });
                }
            }
            catch
            {
                return new List<AchievementPreviewData>();
            }

            return result;
        }

        public static AchievementPreviewData ToPreviewData(
            string name,
            string displayName,
            string description,
            string iconPath,
            string grayIconPath,
            bool isUnlocked,
            bool isHidden)
        {
            return new AchievementPreviewData
            {
                Name = name,
                DisplayName = displayName,
                Description = description,
                IconPath = iconPath,
                GrayIconPath = grayIconPath,
                IsUnlocked = isUnlocked,
                IsHidden = isHidden
            };
        }

        public static string GetPreviewTitle(AchievementPreviewData achievement)
        {
            if (achievement == null)
                return "(unnamed)";
            return !string.IsNullOrWhiteSpace(achievement.DisplayName)
                ? achievement.DisplayName
                : (!string.IsNullOrWhiteSpace(achievement.Name) ? achievement.Name : "(unnamed)");
        }

        public Image LoadAchievementPreviewIcon(string steamSettingsPath, string iconRelativePath, Size imageSize)
        {
            if (string.IsNullOrWhiteSpace(iconRelativePath))
                return LoadPlaceholderAchievementIcon(imageSize);

            string fullPath = ResolveAchievementIconPath(steamSettingsPath, iconRelativePath);
            if (string.IsNullOrEmpty(fullPath) || !File.Exists(fullPath))
                return LoadPlaceholderAchievementIcon(imageSize);

            try
            {
                using (var fileStream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var sourceImage = Image.FromStream(fileStream))
                {
                    return new Bitmap(sourceImage, imageSize);
                }
            }
            catch
            {
                return LoadPlaceholderAchievementIcon(imageSize);
            }
        }

        public Image LoadPlaceholderAchievementIcon(Size imageSize)
        {
            if (TryLoadAchievementPlaceholderBitmap(out Bitmap source) && source != null)
            {
                try
                {
                    using (source)
                    {
                        return new Bitmap(source, imageSize);
                    }
                }
                catch
                {
                }
            }

            return CreateDimGrayAchievementIcon(imageSize);
        }

        public AchievementPreviewTextResult BuildAchievementPreviewText(AchievementPreviewData achievement, int index, ISet<string> revealedKeys)
        {
            string revealKey = GetAchievementPreviewRevealKey(achievement, index);
            bool isRevealed = revealedKeys != null && revealedKeys.Contains(revealKey);
            string title = GetPreviewTitle(achievement);
            string description = achievement != null ? (achievement.Description ?? string.Empty) : string.Empty;

            // Hidden until the user selects the row; unlocked secrets keep the real title and only mask the description.
            if (achievement != null && achievement.IsHidden && !isRevealed)
            {
                if (!achievement.IsUnlocked)
                {
                    title = "Hidden achievement";
                    description = "Click or select to reveal.";
                }
                else
                {
                    description = new string('\u2588', 20);
                }
            }

            return new AchievementPreviewTextResult
            {
                RevealKey = revealKey,
                Title = title,
                Description = description,
                Tooltip = BuildAchievementPreviewTooltip(achievement, isRevealed)
            };
        }

        // gbe_fork progress entries use inconsistent field names across versions.
        private static bool IsUserSavesAchievementUnlocked(JsonValue token)
        {
            if (token == null)
                return false;

            if (token.Type == JsonValueKind.Boolean)
                return token.ToBoolean();

            if (token.Type == JsonValueKind.Integer || token.Type == JsonValueKind.Float)
                return token.ToDouble() > 0;

            var obj = token as JsonObject;
            if (obj == null)
                return false;

            if (obj["earned"] != null)
                return ToBool(obj["earned"]);
            if (obj["achieved"] != null)
                return ToBool(obj["achieved"]);
            if (obj["unlocked"] != null)
                return ToBool(obj["unlocked"]);
            if (obj["is_unlocked"] != null)
                return ToBool(obj["is_unlocked"]);

            if (obj["earned_time"] != null && ToLong(obj["earned_time"]) > 0)
                return true;
            if (obj["unlock_time"] != null && ToLong(obj["unlock_time"]) > 0)
                return true;
            if (obj["unlockTime"] != null && ToLong(obj["unlockTime"]) > 0)
                return true;
            if (obj["time_unlocked"] != null && ToLong(obj["time_unlocked"]) > 0)
                return true;

            return false;
        }

        private static bool ParseAchievementUnlockedState(JsonObject achievementToken)
        {
            if (achievementToken == null)
                return false;

            foreach (var key in new[] { "achieved", "unlocked", "earned", "is_unlocked" })
            {
                if (achievementToken[key] != null)
                    return ToBool(achievementToken[key]);
            }

            return AnyPositiveLongKey(achievementToken, new[] { "unlockTime", "unlock_time", "time_unlocked", "state" });
        }

        private static bool ParseAchievementHiddenState(JsonObject achievementToken)
        {
            return BoolFromFirstPresentKey(achievementToken, new[] { "hidden", "is_hidden", "secret", "client_secret" });
        }

        private static string ResolveAchievementIconPath(string steamSettingsPath, string iconRelativePath)
        {
            if (string.IsNullOrWhiteSpace(iconRelativePath))
                return string.Empty;

            if (Path.IsPathRooted(iconRelativePath))
                return iconRelativePath;

            string normalizedPath = iconRelativePath
                .Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar);
            return Path.Combine(steamSettingsPath, normalizedPath);
        }

        private static string GetAchievementPreviewRevealKey(AchievementPreviewData achievement, int index)
        {
            if (achievement != null && !string.IsNullOrEmpty(achievement.Name))
                return achievement.Name;
            return "idx:" + index.ToString();
        }

        private static string BuildAchievementPreviewTooltip(AchievementPreviewData achievement, bool isRevealed)
        {
            if (achievement == null || !achievement.IsHidden)
                return string.Empty;

            var tip = new List<string> { "Secret achievement" };
            if (isRevealed)
            {
                if (!string.IsNullOrWhiteSpace(achievement.Name))
                    tip.Add("API name: " + achievement.Name);
                if (!achievement.IsUnlocked)
                    tip.Add("Locked — not unlocked in game yet.");
            }
            else if (achievement.IsUnlocked)
            {
                tip.Add("Click or select the row to show the description.");
            }
            else
            {
                tip.Add("Click or select the row to reveal title and description.");
            }

            return string.Join(Environment.NewLine, tip);
        }

        private static Image CreateDimGrayAchievementIcon(Size imageSize)
        {
            var bitmap = new Bitmap(imageSize.Width, imageSize.Height);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.DimGray);
                graphics.DrawRectangle(Pens.Gray, 0, 0, bitmap.Width - 1, bitmap.Height - 1);
            }
            return bitmap;
        }

        private static bool ToBool(JsonValue token)
        {
            if (token == null)
                return false;

            if (token.Type == JsonValueKind.Boolean)
                return token.ToBoolean();

            if (token.Type == JsonValueKind.Integer || token.Type == JsonValueKind.Float)
                return token.ToDouble() > 0;

            var value = token.ToString().Trim();
            return value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase) || value.Equals("yes", StringComparison.OrdinalIgnoreCase);
        }

        private static long ToLong(JsonValue token)
        {
            if (token == null)
                return 0;

            if (token.Type == JsonValueKind.Integer || token.Type == JsonValueKind.Float)
                return token.ToInt64();

            long parsed;
            return long.TryParse(token.ToString().Trim(), out parsed) ? parsed : 0;
        }

        #endregion

        #region Achievement Generation

        // Returns the schema section achievements.json was built from (fetched or prefetched) so callers can patch the catalog.
        public Task<AchievementsSection> GenerateAchievementsAsync(
            GameConfig app,
            bool showProgress = true,
            AchievementsSection prefetchedSchema = null)
        {
            AchievementProgressMode mode = showProgress ? AchievementProgressMode.Menu : AchievementProgressMode.None;
            return GenerateAchievementsCoreAsync(app, mode, prefetchedSchema);
        }

        // prefetchedSchema must already be in this service's language; null fetches live.
        private async Task<AchievementsSection> GenerateAchievementsCoreAsync(
            GameConfig app,
            AchievementProgressMode progressMode,
            AchievementsSection prefetchedSchema)
        {
            try
            {
                if (ProgressIsMenu(progressMode) && _taskReportService != null)
                {
                    _taskReportService.SetMessage("Generating achievements... Please wait.");
                    _taskReportService.SetProgress(0, 100);
                }

                string achievementsFile = GetAchievementsFilePath(app);
                string imagesFolder = GetAchievementImagesFolder(app);

                try
                {
                    if (File.Exists(achievementsFile))
                        File.Delete(achievementsFile);
                }
                catch (Exception)
                {
                    if (ProgressIsMenu(progressMode))
                        _taskReportService?.SetMessage("Could not clean up old files.", TaskReportKind.Warning);
                }

                EnsureSteamSettingsFolder(app);

                if (prefetchedSchema == null)
                    ReportAddSaveStep(progressMode, AddGameStatusMessages.FetchingAchievementSchema(GetAddSaveGameDisplayName(app)));

                SteamAchievementFetchResult fetch = prefetchedSchema != null
                    ? ClassifyAchievementsSection(prefetchedSchema)
                    : await FetchAchievementSchemaFromSteamAsync(
                        app.AppId,
                        showRetrieveStatusMessage: ProgressIsMenu(progressMode)).ConfigureAwait(false);

                if (fetch.Failure != null)
                {
                    if (ProgressIsMenu(progressMode))
                    {
                        if (fetch.Failure is RequestTimeoutException)
                            _taskReportService?.SetMessage("Request timed out.", TaskReportKind.Error);
                        else
                            _taskReportService?.SetMessage(fetch.Failure.Message, TaskReportKind.Error);
                    }

                    throw fetch.Failure;
                }

                if (fetch.Status == SteamAchievementFetchStatus.InvalidApiKey)
                {
                    if (ProgressIsMenu(progressMode))
                        _taskReportService?.SetMessage("No achievement schema available - creating placeholder");
                    await CompleteDummyGenerationAsync(
                        app,
                        progressMode,
                        DummyAchievementReason.NoApiKey,
                        "Placeholder achievement created successfully",
                        "Failed to create placeholder achievement");
                    return fetch.Section;
                }

                if (fetch.Status == SteamAchievementFetchStatus.ApiError)
                {
                    await HandleApiError("ERROR:" + fetch.ApiErrorCode, app, progressMode);
                    return fetch.Section;
                }

                if (fetch.Status == SteamAchievementFetchStatus.EmptyList)
                {
                    await CompleteDummyGenerationAsync(
                        app,
                        progressMode,
                        DummyAchievementReason.NoAchievements,
                        "No achievements available - placeholder created",
                        "No achievements available - failed to create placeholder");
                    return fetch.Section;
                }

                bool success = await GenerateAchievementFilesAsync(
                    app,
                    fetch.Achievements,
                    achievementsFile,
                    imagesFolder,
                    progressMode).ConfigureAwait(false);

                if (success && ProgressIsMenu(progressMode) && _taskReportService != null)
                {
                    _taskReportService.SetMessageWithAutoClear("Achievement generation successful");
                    _taskReportService.SetProgress(0, 0);
                }

                return fetch.Section;
            }
            catch (Exception ex)
            {
                Program.LogService?.LogError("Achievement generation failed", ex);
                if (ProgressActive(progressMode) && _taskReportService != null)
                {
                    if (ProgressBarOnly(progressMode))
                        _taskReportService.SetProgress(0, 0);
                    else if (ProgressIsAddSave(progressMode))
                        ClearAddSaveAchievementProgress();
                    else
                    {
                        _taskReportService.SetMessage("Achievement generation failed.", TaskReportKind.Error);
                        _taskReportService.SetProgress(0, 0);
                    }
                }

                throw;
            }
        }

        // prefetchedSchema (RealList only) must be in this service's language; null fetches live.
        public async Task GenerateAchievementsForAddSaveAsync(
            GameConfig app,
            AchievementPreviewKind previewKind,
            AchievementsSection prefetchedSchema,
            bool showProgress = true,
            bool progressOnlyNoMessages = false)
        {
            if (app == null || app.AppId == 0)
                return;

            AchievementProgressMode progressMode = !showProgress
                ? AchievementProgressMode.None
                : progressOnlyNoMessages
                    ? AchievementProgressMode.AddSaveBarOnly
                    : AchievementProgressMode.AddSaveVerbose;

            switch (previewKind)
            {
                case AchievementPreviewKind.NoApiKey:
                    await CompleteDummyGenerationAsync(
                        app,
                        progressMode,
                        DummyAchievementReason.NoApiKey,
                        "Placeholder achievement created successfully",
                        "Failed to create placeholder achievement").ConfigureAwait(false);
                    break;
                case AchievementPreviewKind.NoAchievementsOnSteam:
                    await CompleteDummyGenerationAsync(
                        app,
                        progressMode,
                        DummyAchievementReason.NoAchievements,
                        "No achievements on Steam — placeholder created",
                        "Failed to create placeholder achievement").ConfigureAwait(false);
                    break;
                default:
                    await GenerateAchievementsCoreAsync(app, progressMode, prefetchedSchema).ConfigureAwait(false);
                    break;
            }
        }

        // prefetchedSchema must already be in this service's language; null fetches live.
        public async Task<AchievementAddModePreview> BuildAddModePreviewAsync(GameConfig app, AchievementsSection prefetchedSchema)
        {
            if (app == null || app.AppId == 0)
                return CreateDummyAddModePreview(AchievementPreviewKind.NoApiKey, DummyAchievementReason.NoApiKey);

            try
            {
                SteamAchievementFetchResult fetch = prefetchedSchema != null
                    ? ClassifyAchievementsSection(prefetchedSchema)
                    : await FetchAchievementSchemaFromSteamAsync(
                        app.AppId,
                        showRetrieveStatusMessage: false).ConfigureAwait(false);

                if (fetch.Failure != null)
                {
                    Program.LogService?.LogWarning(
                        $"Add-mode achievement preview failed for app {app.AppId}: {fetch.Failure.Message}");
                    return CreateDummyAddModePreview(AchievementPreviewKind.NoApiKey, DummyAchievementReason.NoApiKey);
                }

                if (fetch.Status == SteamAchievementFetchStatus.InvalidApiKey)
                    return CreateDummyAddModePreview(AchievementPreviewKind.NoApiKey, DummyAchievementReason.NoApiKey);

                if (fetch.Status == SteamAchievementFetchStatus.ApiError)
                {
                    if (fetch.ApiErrorCode == "404")
                        return CreateDummyAddModePreview(AchievementPreviewKind.NoAchievementsOnSteam, DummyAchievementReason.NoAchievements);

                    return CreateDummyAddModePreview(AchievementPreviewKind.NoApiKey, DummyAchievementReason.NoApiKey);
                }

                if (fetch.Status == SteamAchievementFetchStatus.EmptyList)
                    return CreateDummyAddModePreview(AchievementPreviewKind.NoAchievementsOnSteam, DummyAchievementReason.NoAchievements);

                ClearAchievementIconUrlsForPreview(fetch.Achievements);
                return new AchievementAddModePreview
                {
                    Kind = AchievementPreviewKind.RealList,
                    PreviewJson = JsonConvert.SerializeObject(fetch.Achievements, JsonFormatting.Indented),
                    Schema = fetch.Section,
                    Language = _language
                };
            }
            catch (Exception ex)
            {
                Program.LogService?.LogWarning($"Add-mode achievement preview failed for app {app.AppId}: {ex.Message}");
                return CreateDummyAddModePreview(AchievementPreviewKind.NoApiKey, DummyAchievementReason.NoApiKey);
            }
        }

        private AchievementAddModePreview CreateDummyAddModePreview(AchievementPreviewKind kind, DummyAchievementReason reason)
        {
            return new AchievementAddModePreview
            {
                Kind = kind,
                PreviewJson = AchievementPreviewHelper.BuildDummyPreviewJson(reason),
                Language = _language
            };
        }

        private async Task<bool> HandleApiError(string result, GameConfig app, AchievementProgressMode progressMode)
        {
            var statusCode = result.Substring("ERROR:".Length).Trim();
            string msg = $"Failed to get achievements definition. Error code: {statusCode}";

            if (statusCode == "401" || statusCode == "403")
            {
                msg += "\n\nYour WebAPI key may be invalid or has expired. Go to setting menu to update your key.";
                Program.LogService?.LogError(msg);
                if (ProgressIsMenu(progressMode))
                    _taskReportService?.SetMessage(msg);
                throw new InvalidApiKeyException(msg);
            }
            if (statusCode == "404")
            {
                return await CompleteDummyGenerationAsync(
                    app,
                    progressMode,
                    DummyAchievementReason.NoAchievements,
                    "No achievements available - placeholder created",
                    "No achievements available - failed to create placeholder");
            }
            if (statusCode == "502")
            {
                msg = "Bad Gateway error while trying to access Steam API.\n\nPlease try again later.";
                if (ProgressIsMenu(progressMode))
                    _taskReportService?.SetMessage(msg);
                throw new NetworkException(msg);
            }

            Program.LogService?.LogError(msg);
            if (ProgressIsMenu(progressMode))
                _taskReportService?.SetMessage(msg);
            if (!int.TryParse(statusCode, out var statusCodeInt))
                statusCodeInt = 0;
            throw new AchievementApiException(msg, statusCodeInt, app.AppId.ToString());
        }

        private async Task<bool> GenerateAchievementFilesAsync(
            GameConfig app,
            List<CAchievement> achievements,
            string achievementsFile,
            string imagesFolder,
            AchievementProgressMode progressMode)
        {
            int achievementCount = achievements.Count;
            int totalImages = achievementCount * 2;
            int imagesDownloaded = 0;
            int achievementsCompleted = 0;

            if (ProgressActive(progressMode))
            {
                if (progressMode == AchievementProgressMode.AddSaveVerbose)
                {
                    _taskReportService?.SetMessage($"Generating achievements 0/{achievementCount}");
                    _taskReportService?.SetProgress(0, achievementCount);
                }
                else if (progressMode == AchievementProgressMode.AddSaveBarOnly)
                {
                    ReportAddSaveDownloadingIconsProgress(app, progressMode, 0, achievementCount);
                    _taskReportService?.SetProgress(0, achievementCount);
                }
                else
                {
                    _taskReportService?.SetMessage($"Generating {achievementCount} achievements... Please wait.");
                    _taskReportService?.SetProgress(0, totalImages);
                }
            }

            if (!Directory.Exists(imagesFolder))
                Directory.CreateDirectory(imagesFolder);

            using (IHttpService http = HttpServiceFactory.Create(TimeSpan.FromSeconds(AchievementConstants.HttpRequestLongTimeout)))
            {
                await Task.WhenAll(achievements.Select(achievement => DownloadAchievementIconsWithProgressAsync(
                    achievement,
                    imagesFolder,
                    http,
                    app,
                    progressMode,
                    achievementCount,
                    totalImages,
                    () => Interlocked.Increment(ref achievementsCompleted),
                    imagesForAchievement => Interlocked.Add(ref imagesDownloaded, imagesForAchievement)))).ConfigureAwait(false);
            }

            ReportAddSaveStep(progressMode, AddGameStatusMessages.WritingAchievementsFile(GetAddSaveGameDisplayName(app)));
            File.WriteAllText(achievementsFile, JsonConvert.SerializeObject(achievements, JsonFormatting.Indented), Encoding.UTF8);
            TryEnsureUserSavesAchievementsProgressFile(app.AppId, achievements);

            if (progressMode == AchievementProgressMode.AddSaveVerbose)
                ClearAddSaveAchievementProgress();
            else if (ProgressIsMenu(progressMode))
            {
                _taskReportService?.SetMessage($"Successfully generated {achievementCount} achievements.");
                _taskReportService?.SetProgress(totalImages, totalImages);
            }

            return true;
        }

        private async Task DownloadAchievementIconsWithProgressAsync(
            CAchievement achievement,
            string imagesFolder,
            IHttpService http,
            GameConfig app,
            AchievementProgressMode progressMode,
            int achievementCount,
            int totalImages,
            Func<int> onAchievementCompleted,
            Func<int, int> onImagesDownloaded)
        {
            int imagesForThisAchievement = await DownloadAchievementImagesAsync(achievement, imagesFolder, http)
                .ConfigureAwait(false);
            int newImagesDownloaded = onImagesDownloaded(imagesForThisAchievement);
            int newAchievementsCompleted = onAchievementCompleted();
            if (!ProgressActive(progressMode))
                return;

            if (ProgressIsAddSave(progressMode))
            {
                _taskReportService?.SetProgress(newAchievementsCompleted, achievementCount);
                if (progressMode == AchievementProgressMode.AddSaveVerbose)
                    _taskReportService?.SetMessage($"Generating achievements {newAchievementsCompleted}/{achievementCount}");
                else if (ProgressBarOnly(progressMode))
                    ReportAddSaveDownloadingIconsProgress(app, progressMode, newAchievementsCompleted, achievementCount);
            }
            else
            {
                _taskReportService?.SetProgress(newImagesDownloaded, totalImages);
                _taskReportService?.SetMessage($"{newAchievementsCompleted}/{achievementCount} achievements generated... Please wait.");
            }
        }

        private async Task<bool> EnsureAchievementImageAsync(string url, string localPath, IHttpService http)
        {
            // Skip only real icons; placeholder JPGs from prior failed downloads must be retried.
            if (File.Exists(localPath) && !IsPlaceholderAchievementImage(localPath))
                return true;

            if (http == null)
                return TrySavePlaceholderAsJpeg(localPath);

            var candidateUrls = ServiceLocator.SteamStaticCdnPreferenceService.GetAchievementIconCandidateUrls(url);
            foreach (var candidateUrl in candidateUrls)
            {
                if (string.IsNullOrEmpty(candidateUrl) || !PathValidationHelper.IsSafeUrl(candidateUrl))
                    continue;

                try
                {
                    await HttpHelpers.DownloadFileAtomicAsync(http, candidateUrl, localPath).ConfigureAwait(false);
                    return true;
                }
                catch (Exception)
                {
                    // Try the next CDN mirror.
                }
            }

            return TrySavePlaceholderAsJpeg(localPath);
        }

        private async Task<int> DownloadAchievementImagesAsync(
            CAchievement achievement,
            string imagesFolder,
            IHttpService http)
        {
            string iconPath = Path.Combine(imagesFolder, achievement.name + ".jpg");
            string iconGrayPath = Path.Combine(imagesFolder, achievement.name + "_gray.jpg");

            bool[] downloaded = await Task.WhenAll(
                EnsureAchievementImageAsync(achievement.icon, iconPath, http),
                EnsureAchievementImageAsync(achievement.icongray, iconGrayPath, http)).ConfigureAwait(false);
            bool colorOk = downloaded[0];
            bool grayOk = downloaded[1];

            // Replace Steam CDN URLs with steam_settings-relative paths written into achievements.json.
            achievement.icon = GetAchievementImageRelativePath(achievement.name, false);
            achievement.icongray = GetAchievementImageRelativePath(achievement.name, true);
            achievement.icon_gray = achievement.icongray;

            int imagesProcessed = 0;
            if (colorOk)
                imagesProcessed++;
            if (grayOk)
                imagesProcessed++;
            return imagesProcessed;
        }

        private void EnsureSteamSettingsFolder(GameConfig app)
        {
            string steamSettings = GetSteamSettingsFolder(app);
            if (!Directory.Exists(steamSettings))
                Directory.CreateDirectory(steamSettings);
        }

        // User progress JSON under %AppData%\GSE Saves\{appId}\ (gbe_fork runtime contract); separate from steam_settings schema.
        private static void TryEnsureUserSavesAchievementsProgressFile(ulong appId, IList<CAchievement> achievements)
        {
            if (appId == 0 || achievements == null || achievements.Count == 0)
                return;

            string savesDirectory = PathConstants.GetUserSavesPath(PathConstants.GseSavesFolderName, appId);
            if (string.IsNullOrEmpty(savesDirectory))
                return;

            string path = Path.Combine(savesDirectory, AchievementConstants.AchievementsFileName);
            if (File.Exists(path))
                return;

            string progressJson = BuildUserSavesAchievementsProgressJson(achievements);
            if (string.IsNullOrEmpty(progressJson))
                return;

            try
            {
                Directory.CreateDirectory(savesDirectory);
                File.WriteAllText(path, progressJson, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                Program.LogService?.LogWarning(
                    $"Failed to create user saves {AchievementConstants.AchievementsFileName} for app {appId}: {ex.Message}");
            }
        }

        private static string BuildUserSavesAchievementsProgressJson(IEnumerable<CAchievement> achievements)
        {
            var root = new JsonObject();
            foreach (CAchievement achievement in achievements)
            {
                if (achievement == null || string.IsNullOrWhiteSpace(achievement.name))
                    continue;

                root[achievement.name.Trim()] = new JsonObject
                {
                    ["earned"] = new JsonBool(false),
                    ["earned_time"] = new JsonNumber(0L)
                };
            }

            return root.Count == 0 ? null : JsonConvert.SerializeObject(root, JsonFormatting.Indented);
        }

        private bool EnsureDummyAchievementAndFiles(GameConfig app, DummyAchievementReason reason, AchievementProgressMode progressMode)
        {
            try
            {
                if (app == null)
                {
                    Program.LogService?.LogError("Cannot create dummy achievement: GameConfig is null");
                    return false;
                }

                string steamSettingsFolder = GetSteamSettingsFolder(app);
                if (string.IsNullOrEmpty(steamSettingsFolder))
                {
                    Program.LogService?.LogError("Cannot create dummy achievement: Game folder path is null or empty");
                    return false;
                }

                string achievementsFile = GetAchievementsFilePath(app);
                string imagesFolder = GetAchievementImagesFolder(app);

                try
                {
                    if (!Directory.Exists(steamSettingsFolder))
                        Directory.CreateDirectory(steamSettingsFolder);
                    if (!Directory.Exists(imagesFolder))
                        Directory.CreateDirectory(imagesFolder);
                }
                catch (Exception dirEx)
                {
                    Program.LogService?.LogError($"Failed to create achievement directories: {dirEx.Message}", dirEx);
                    return false;
                }

                var dummyText = AchievementPreviewHelper.GetDummyFields(reason);
                string achievementName = dummyText.name;
                string displayName = dummyText.displayName;
                string description = dummyText.description;

                var dummyAchievement = new CAchievement
                {
                    name = achievementName,
                    displayName = displayName,
                    description = description,
                    hidden = 0,
                    icon = "",
                    icongray = "",
                    icon_gray = ""
                };

                string iconPath = Path.Combine(imagesFolder, achievementName + ".jpg");
                bool imagesCreated = false;
                if (GetPlaceholderJpegBytes() != null)
                {
                    if (ProgressActive(progressMode) && !ProgressBarOnly(progressMode))
                        _taskReportService?.SetMessage("Creating achievement image...");
                    if (TryWritePlaceholderJpeg(iconPath))
                    {
                        imagesCreated = true;
                        Program.LogService?.LogDebug("Successfully created dummy achievement image");
                    }
                    else
                    {
                        Program.LogService?.LogWarning("Failed to create achievement image from embedded achievement.png.");
                        if (ProgressActive(progressMode) && !ProgressBarOnly(progressMode))
                            _taskReportService?.SetProgress(0, 100);
                    }
                }
                else
                {
                    Program.LogService?.LogWarning(
                        "Could not load embedded achievement.png. Creating achievement without images.");
                }

                // One placeholder JPEG serves as both locked and unlocked icon paths.
                if (imagesCreated)
                {
                    string imagePath = GetAchievementImageRelativePath(achievementName, false);
                    dummyAchievement.icon = imagePath;
                    dummyAchievement.icongray = imagePath;
                    dummyAchievement.icon_gray = imagePath;
                }
                else
                {
                    dummyAchievement.icon = "";
                    dummyAchievement.icongray = "";
                    dummyAchievement.icon_gray = "";
                }

                try
                {
                    var achievements = new List<CAchievement> { dummyAchievement };
                    string json = JsonConvert.SerializeObject(achievements, JsonFormatting.Indented);
                    File.WriteAllText(achievementsFile, json, Encoding.UTF8);
                    TryEnsureUserSavesAchievementsProgressFile(app.AppId, achievements);

                    Program.LogService?.LogDebug("Successfully created dummy achievement file");
                    return true;
                }
                catch (Exception fileEx)
                {
                    Program.LogService?.LogError($"Failed to write achievement file: {fileEx.Message}", fileEx);
                    return false;
                }
            }
            catch (Exception ex)
            {
                Program.LogService?.LogError($"Failed to create dummy achievement files: {ex.Message}", ex);
                return false;
            }
        }

        #endregion
    }
}
