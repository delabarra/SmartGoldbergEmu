using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using SmartGoldbergEmu.Abstractions;
using SmartGoldbergEmu.Constants;
using SmartGoldbergEmu.Helpers;
using SmartGoldbergEmu.Models;
using SmartGoldbergEmu.StubKit;
using SmartGoldbergEmu.Validation;

namespace SmartGoldbergEmu.Services
{
    public class GameLaunchService
    {
        private readonly ILogService _logger;
        private readonly EmulatorConfigService _emulatorConfigService;
        private readonly LaunchSessionCleanupService _launchSessionCleanup;
        private readonly Dictionary<ulong, Process> _launchedProcesses;
        private readonly object _branchRestoreLock = new object();
        private readonly Dictionary<int, BranchRestoreInfo> _branchRestoreByProcessId = new Dictionary<int, BranchRestoreInfo>();
        private readonly object _sourceModRestoreLock = new object();
        private readonly Dictionary<int, SteamSourceModRegistryHelper.RestoreToken> _sourceModRestoreByProcessId =
            new Dictionary<int, SteamSourceModRegistryHelper.RestoreToken>();
        private readonly object _deployLock = new object();
        private readonly Dictionary<int, Win32DllDeploymentState> _win32DeploymentByProcessId = new Dictionary<int, Win32DllDeploymentState>();
        private readonly object _stubExeRestoreLock = new object();
        private readonly Dictionary<int, PersistedStubExeRestore> _stubExeRestoreByProcessId =
            new Dictionary<int, PersistedStubExeRestore>();
        private readonly object _activeProcessRegistryLock = new object();
        private readonly HashSet<int> _processIdsWithActiveProcessRegistry = new HashSet<int>();
        private readonly object _launchInProgressLock = new object();
        private readonly HashSet<ulong> _launchInProgressAppIds = new HashSet<ulong>();
        private readonly object _manifestPathLock = new object();
        private readonly Dictionary<ulong, string> _manifestPathByAppId = new Dictionary<ulong, string>();
        private readonly object _watcherActiveLock = new object();
        private readonly HashSet<ulong> _watcherActiveAppIds = new HashSet<ulong>();
        private readonly object _supersededCleanupLock = new object();
        private readonly Dictionary<int, SupersededLaunchCleanup> _supersededCleanupByProcessId =
            new Dictionary<int, SupersededLaunchCleanup>();
        private readonly object _registryRestoreTimerLock = new object();
        private readonly Dictionary<ulong, CancellationTokenSource> _registryRestoreCancellationByAppId =
            new Dictionary<ulong, CancellationTokenSource>();
        // Last successful LaunchGame option per AppId — LAN invite can replay it for the guest.
        private readonly object _lastLaunchOptionHintLock = new object();
        private readonly Dictionary<ulong, LanLaunchOptionHint> _lastLaunchOptionHintByAppId =
            new Dictionary<ulong, LanLaunchOptionHint>();

        private sealed class BranchRestoreInfo
        {
            public ulong AppId;
            public string BranchName;
            public bool IsBetaBranch;
        }

        private sealed class StandardDeploySite
        {
            public List<FileDeployment> Files = new List<FileDeployment>();
            public string MirroredSteamSettingsPath;
            public string SteamSettingsBackupPath;
        }

        private sealed class Win32DllDeploymentState
        {
            public ulong AppId;
            public List<StandardDeploySite> Sites = new List<StandardDeploySite>();
        }

        private sealed class FileDeployment
        {
            public string TargetPath;
            public string BackupPath;
            public bool HadOriginal;
        }

        private sealed class SupersededLaunchCleanup
        {
            public ulong AppId;
            public Win32DllDeploymentState DeployState;
            public BranchRestoreInfo BranchRestore;
            public bool RestoreActiveProcessRegistry;
            public PersistedSourceModRestore SourceModRestore;
            public PersistedStubExeRestore StubExeRestore;
        }

        public GameLaunchService()
            : this(ServiceLocator.LogService, ServiceLocator.EmulatorConfigService, ServiceLocator.LaunchSessionCleanupService)
        {
        }

        public GameLaunchService(ILogService logger, EmulatorConfigService emulatorConfigService)
            : this(logger, emulatorConfigService, new LaunchSessionCleanupService(logger, emulatorConfigService))
        {
        }

        public GameLaunchService(
            ILogService logger,
            EmulatorConfigService emulatorConfigService,
            LaunchSessionCleanupService launchSessionCleanup)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _emulatorConfigService = emulatorConfigService ?? throw new ArgumentNullException(nameof(emulatorConfigService));
            _launchSessionCleanup = launchSessionCleanup ?? throw new ArgumentNullException(nameof(launchSessionCleanup));
            _launchedProcesses = new Dictionary<ulong, Process>();
        }

        public ValidationResult ValidateEmulatorFilesPrerequisite(GameConfig game, bool requireLaunchModeBinaries = true)
        {
            if (game == null)
                return ValidationResult.Failure("Game configuration cannot be null.");

            bool useX64 = TryResolveLaunchUseX64(game, out bool resolvedUseX64)
                ? resolvedUseX64
                : true;
            return ValidateEmulatorBinariesForSteamAppId(game, useX64, requireLaunchModeBinaries);
        }

        public bool IsGameRunning(ulong appId, GameConfig game)
        {
            if (appId == 0)
                return false;

            lock (_launchInProgressLock)
            {
                if (_launchInProgressAppIds.Contains(appId))
                    return true;
            }

            return IsGameSessionActive(appId);
        }

        // Close a live session so LAN Accept/Join can relaunch with +connect_lobby / connect args.
        public ValidationResult TryCloseRunningGame(ulong appId, int waitExitMs = 20000)
        {
            if (appId == 0)
                return ValidationResult.Success();

            if (!IsGameSessionActive(appId))
                return ValidationResult.Success();

            if (waitExitMs < 1000)
                waitExitMs = 1000;

            Process process = null;
            bool disposeProcess = false;
            if (!TryGetActiveLaunchedProcess(appId, out process))
            {
                int pid;
                if (_launchSessionCleanup.TryGetLiveSessionProcessId(appId, out pid))
                {
                    try
                    {
                        process = Process.GetProcessById(pid);
                        disposeProcess = true;
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogDebug("LAN relaunch: could not open session PID " + pid + ": " + ex.Message);
                    }
                }
            }

            if (process == null)
            {
                return ValidationResult.Failure(
                    "Could not find the running game process to close. Close it manually, then Accept again.");
            }

            try
            {
                try
                {
                    if (!process.HasExited)
                    {
                        bool closed = false;
                        try
                        {
                            closed = process.CloseMainWindow();
                        }
                        catch (InvalidOperationException)
                        {
                        }

                        int softWait = Math.Min(waitExitMs, 8000);
                        if (!closed || !process.WaitForExit(softWait))
                        {
                            try
                            {
                                if (!process.HasExited)
                                    process.Kill();
                            }
                            catch (InvalidOperationException)
                            {
                            }

                            int hardWait = Math.Max(1000, waitExitMs - softWait);
                            if (!process.WaitForExit(hardWait))
                            {
                                return ValidationResult.Failure(
                                    "Timed out closing the game. Close it manually, then Accept again.");
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning("LAN relaunch: failed to close game process: " + ex.Message);
                    return ValidationResult.Failure(
                        "Could not close the running game: " + ex.Message);
                }
            }
            finally
            {
                if (disposeProcess)
                {
                    try
                    {
                        process.Dispose();
                    }
                    catch
                    {
                    }
                }
            }

            int spinMs = Math.Max(2000, waitExitMs / 2);
            int waited = 0;
            while (IsGameSessionActive(appId) && waited < spinMs)
            {
                Thread.Sleep(100);
                waited += 100;
            }

            if (IsGameSessionActive(appId))
            {
                return ValidationResult.Failure(
                    "The game is still marked as running. Close it manually, then Accept again.");
            }

            _logger?.LogMessage("LAN relaunch: closed running session for AppId " + appId + ".");
            ClearLastLaunchOptionHint(appId);
            return ValidationResult.Success();
        }

        // Snapshot of the option used for the live session (for LAN invite silent Accept).
        public bool TryGetLastLaunchOptionHint(ulong appId, out LanLaunchOptionHint hint)
        {
            hint = null;
            if (appId == 0)
                return false;

            lock (_lastLaunchOptionHintLock)
            {
                LanLaunchOptionHint stored;
                if (!_lastLaunchOptionHintByAppId.TryGetValue(appId, out stored) || stored == null)
                    return false;
                hint = CloneLaunchOptionHint(stored);
                return hint != null && hint.HasMatchableFields;
            }
        }

        // Non-zero Steam App IDs require Goldberg binaries under goldberg/ when useEmulator is true.
        public ValidationResult LaunchGame(GameConfig game, bool useEmulator = true, LaunchOption launchOption = null)
        {
            ulong appId = 0;
            bool launchMarkedInProgress = false;
            Win32DllDeploymentState win32DeployState = null;
            bool activeProcessRegistryConfigured = false;
            BranchRestoreInfo branchRestoreOnExit = null;
            PersistedStubExeRestore stubExeRestore = null;
            // After emulator deploy/registry mutations or session stub unpack, always restore unless LaunchProcess handed off.
            bool needsFailureCleanup = false;
            bool launchHandedOffToSession = false;
            try
            {
                game = ReloadGameConfigFromLibrary(game);
                bool effectiveUseEmulator = useEmulator;
                var validation = ValidateGameConfig(game);
                if (!validation.IsValid)
                {
                    _logger?.LogError(
                        $"Launch validation failed: AppId={game?.AppId}, name={game?.AppName}, path={game?.Path}: {validation.ErrorMessage}");
                    return validation;
                }

                appId = game.AppId;
                lock (_launchInProgressLock)
                {
                    if (_launchInProgressAppIds.Contains(appId))
                    {
                        return ValidationResult.Failure(
                            $"{game.AppName} is already being started. Wait for the current launch to finish.");
                    }

                    ValidationResult sessionCheck = ValidateGameNotAlreadyRunning(game);
                    if (!sessionCheck.IsValid)
                    {
                        _logger?.LogWarning(sessionCheck.ErrorMessage);
                        return sessionCheck;
                    }

                    _launchInProgressAppIds.Add(appId);
                    launchMarkedInProgress = true;
                }

                string resolvedLaunch = ResolveLaunchExecutablePath(game, launchOption);
                bool useX64 = true;
                if (!TryResolveLaunchUseX64(game, resolvedLaunch, out useX64))
                {
                    string fallbackExe = GameFolderPathHelper.TryResolveStoredExecutable(game, out string resolvedForArch)
                        ? resolvedForArch
                        : game.Path;
                    if (!string.IsNullOrEmpty(fallbackExe) && !File.Exists(fallbackExe))
                        _logger?.LogWarning($"Architecture detection failed for {fallbackExe}, defaulting to 64-bit");
                    useX64 = true;
                }

                var emuPrerequisite = ValidateEmulatorBinariesForSteamAppId(game, useX64, effectiveUseEmulator);
                if (!emuPrerequisite.IsValid)
                    return emuPrerequisite;
                string launchOptionLabel = launchOption != null
                    ? launchOption.Description ?? launchOption.Executable ?? "selected"
                    : "default";
                _logger?.LogDebug(
                    $"Launch prep: {game?.AppName} (AppId {game?.AppId}), emulator={effectiveUseEmulator}, launchMode={game?.LaunchMode}, arch={(useX64 ? "x64" : "x86")}, option={launchOptionLabel}");

                // Restore any unfinished prior session (including SteamStub exe) before DRM detect/unpack.
                if (game.AppId != 0)
                {
                    _launchSessionCleanup.ReconcileStaleSessionForAppId(game.AppId);
                    lock (_manifestPathLock)
                        _manifestPathByAppId.Remove(game.AppId);
                    lock (_watcherActiveLock)
                        _watcherActiveAppIds.Remove(game.AppId);
                }

                // Silent SteamStub: ColdClient mem-patches; other modes session-unpack and restore on cleanup.
                ValidationResult stubPrep = TryPrepareSteamStubForLaunch(game, resolvedLaunch, out stubExeRestore);
                if (!stubPrep.IsValid)
                {
                    _logger?.LogError(
                        $"SteamStub launch prep failed: AppId={game.AppId}, exe={resolvedLaunch}: {stubPrep.ErrorMessage}");
                    return stubPrep;
                }

                if (stubExeRestore != null)
                    needsFailureCleanup = true;

                string sourceModInstallFolder = null;
                if (effectiveUseEmulator)
                {
                    if (game.AppId != 0)
                        CancelRegistryRestoreTimer(game.AppId);

                    if (!_launchSessionCleanup.HasAnyLiveLaunchSession())
                        RestoreSteamClientRegistryForApplicationLifecycle();

                    // Any return/exception after this must restore ActiveProcess, SourceMod, and deploy files.
                    needsFailureCleanup = true;

                    string exeDirectory = !string.IsNullOrEmpty(resolvedLaunch) ? Path.GetDirectoryName(resolvedLaunch) : null;
                    string gameRootFolder = GetBaseFolderForLaunchOptions(game, launchOption);
                    GoldbergLaunchMode launchMode = game.LaunchMode;
                    win32DeployState = new Win32DllDeploymentState { AppId = game.AppId };

                    if (!string.IsNullOrEmpty(exeDirectory))
                        MoveAsideStraySteamDllsBesideExecutable(
                            exeDirectory,
                            besideExeDeployActive: launchMode != GoldbergLaunchMode.SteamClient
                                && launchMode != GoldbergLaunchMode.ColdClient,
                            win32DeployState);

                    if (launchMode == GoldbergLaunchMode.StandardSteamApi)
                    {
                        RefreshSteamInterfacesForStandardLaunch(game, resolvedLaunch, gameRootFolder, useX64);

                        var standardResult = DeployStandardGoldbergReleaseToAllTargets(
                            game, useX64, gameRootFolder, exeDirectory, resolvedLaunch, win32DeployState);
                        if (!standardResult.IsValid)
                        {
                            _logger?.LogError(
                                $"Standard Goldberg setup failed: AppId={game.AppId}, arch={(useX64 ? "x64" : "x86")}, exe={resolvedLaunch}: {standardResult.ErrorMessage}");
                            return standardResult;
                        }

                        if (!TryResolveStandardModeRegistryDirectory(
                                exeDirectory,
                                useX64,
                                win32DeployState,
                                out string standardRegistryDllDirectory,
                                out string standardRegistrySteamClientPath))
                        {
                            return ValidationResult.Failure(
                                "Experimental mode could not find the deployed steamclient DLL beside the game executable for registry setup.");
                        }

                        standardRegistryDllDirectory = Path.GetFullPath(standardRegistryDllDirectory);
                        var registryResult = ConfigureActiveProcessGoldbergDlls(useX64, standardRegistryDllDirectory);
                        if (!registryResult.IsValid)
                        {
                            _logger?.LogError(
                                $"Steam registry setup failed: AppId={game.AppId}, mode={launchMode}, dllDir={standardRegistryDllDirectory}: {registryResult.ErrorMessage}");
                            return registryResult;
                        }

                        activeProcessRegistryConfigured = true;
                        sourceModInstallFolder = standardRegistryDllDirectory;
                        _logger?.LogDebug(
                            $"Experimental launch: deployed steam_api + steamclient beside game targets; ActiveProcess -> {standardRegistrySteamClientPath}");
                    }
                    else if (launchMode == GoldbergLaunchMode.SteamDllBesideExe)
                    {
                        // Steam.dll only — no steamclient, so do not touch SourceModInstallPath.
                        var steamDllResult = EnsureSteamDllInGoldbergFolder();
                        if (!steamDllResult.IsValid)
                        {
                            _logger?.LogError(
                                $"Steam.dll setup failed: AppId={game.AppId}, exeDir={exeDirectory}: {steamDllResult.ErrorMessage}");
                            return steamDllResult;
                        }

                        var setupResult = DeployGoldbergClientDlls(useX64, exeDirectory, deploySteamDllOnly: true, win32DeployState: win32DeployState);
                        if (!setupResult.IsValid)
                        {
                            _logger?.LogError(
                                $"Emulator DLL setup failed: AppId={game.AppId}, mode={launchMode}, target={exeDirectory}, arch={(useX64 ? "x64" : "x86")}: {setupResult.ErrorMessage}");
                            return setupResult;
                        }

                        _logger?.LogDebug("Steam.dll mode: deployed Steam.dll beside executable, skipped ActiveProcess and SourceMod registry");
                    }
                    else if (launchMode == GoldbergLaunchMode.ColdClient)
                    {
                        if (ColdClientInstallService.ColdClientFilesCheckSync())
                        {
                            return ValidationResult.Failure(
                                "ColdClient files are missing under goldberg\\ColdClientLoader. Select ColdClient mode in game settings or launch again to download them.");
                        }

                        GoldbergFilesService.TryEnsureColdClientDllFolders(game.AppId);

                        // Ini requires both SteamClientDll and SteamClient64Dll paths.
                        string dllTargetDirectory = PathConstants.GetGameFolder(game.AppId);
                        var bothArches = DeploySteamClientBothArchesToDirectory(dllTargetDirectory, launchMode);
                        if (!bothArches.IsValid)
                            return bothArches;

                        // Loader owns ActiveProcess / SourceMod for the session.
                        _logger?.LogDebug("ColdClient mode: deployed steamclient (x86+x64) to game library; skipped SGE ActiveProcess registry");
                    }
                    else
                    {
                        // ActiveProcess registers both arches when present — deploy x86 and x64 like ColdClient.
                        string installFolder = GameFolderPathHelper.GetLaunchBaseGameFolder(game);
                        SanitizeSteamClientLaunchSites(
                            exeDirectory,
                            installFolder,
                            useX64,
                            win32DeployState);

                        string dllTargetDirectory = PathConstants.GetGameFolder(game.AppId);
                        sourceModInstallFolder = dllTargetDirectory;

                        var bothArches = DeploySteamClientBothArchesToDirectory(dllTargetDirectory, launchMode);
                        if (!bothArches.IsValid)
                            return bothArches;

                        var registryResult = ConfigureActiveProcessGoldbergDlls(useX64, dllTargetDirectory);
                        if (!registryResult.IsValid)
                        {
                            _logger?.LogError(
                                $"Steam registry setup failed: AppId={game.AppId}, mode={launchMode}, dllDir={dllTargetDirectory}: {registryResult.ErrorMessage}");
                            return registryResult;
                        }

                        activeProcessRegistryConfigured = true;
                    }

                    if (!string.IsNullOrEmpty(sourceModInstallFolder))
                        ApplySourceModInstallPathForSession(sourceModInstallFolder);

                    if (game.AppId != 0)
                    {
                        var stripResult = _emulatorConfigService.StripSaveLocationFromPerGameUserIni(game.AppId);
                        if (!stripResult.IsSuccess)
                            _logger?.LogWarning($"Per-game save location cleanup failed for app {game.AppId}: {stripResult.ErrorMessage}");
                        _emulatorConfigService.RemoveUntouchedDefaultPerGameOverlayIni(game.AppId);
                    }
                }

                if (effectiveUseEmulator && launchOption != null && game.AppId != 0)
                {
                    var snap = _emulatorConfigService.LoadGameSettingsSnapshot(game.AppId);
                    string prevBranch = snap.App.BranchName ?? SteamPicsKeyNames.SteamDefaultBranchName;
                    bool prevIsBeta = snap.App.IsBetaBranch;
                    LaunchOption.ApplyBetaBranchToAppSettings(launchOption, snap.App);
                    if (snap.App.BranchName != prevBranch || snap.App.IsBetaBranch != prevIsBeta)
                    {
                        var saveRes = _emulatorConfigService.SaveConfigsAppIni(game.AppId, snap.App);
                        if (saveRes.IsSuccess)
                        {
                            branchRestoreOnExit = new BranchRestoreInfo { AppId = game.AppId, BranchName = prevBranch, IsBetaBranch = prevIsBeta };
                            _logger?.LogDebug($"Launch option branch applied (restore on exit): is_beta_branch={snap.App.IsBetaBranch}, branch_name={snap.App.BranchName}");
                        }
                        else
                            _logger?.LogWarning($"Launch option branch not applied (save failed): {saveRes.ErrorMessage}");
                    }
                }

                if (effectiveUseEmulator && game.AppId != 0)
                {
                    // games/{appId}/steam_settings/load_dlls is durable; users place DLLs there directly.

                    string gameSoundsFolder = PathConstants.CombineGameSteamSettingsSoundsDirectory(game.AppId);
                    if (OverlayNotificationSoundsStaging.TryStageIntoGameSoundsFolder(
                            PathConstants.GlobalSoundsPath,
                            gameSoundsFolder,
                            out int soundsCopied)
                        && soundsCopied > 0)
                    {
                        _logger?.LogDebug(
                            $"Staged {soundsCopied} overlay notification sound(s) into steam_settings/sounds for AppId {game.AppId}.");
                    }
                }

                // Missing Steam redistributables are prompted in the UI (Install/Skip/Cancel) before LaunchGame.
                ValidationResult result = LaunchProcess(
                    game,
                    launchOption,
                    branchRestoreOnExit,
                    win32DeployState,
                    activeProcessRegistryConfigured,
                    trackCleanupSession: effectiveUseEmulator || stubExeRestore != null,
                    stubExeRestore: stubExeRestore);

                if (result.IsValid)
                {
                    // Process started (or already cleaned after an immediate exit); do not roll back in finally.
                    launchHandedOffToSession = true;
                    if (game.AppId != 0)
                        RememberLastLaunchOptionHint(game.AppId, launchOption);
                }
                else
                {
                    _logger?.LogError(
                        $"Game launch failed: AppId={game?.AppId}, name={game?.AppName}, mode={game?.LaunchMode}, emu={effectiveUseEmulator}: {result.ErrorMessage}");
                }

                return result;
            }
            catch (Exception ex)
            {
                _logger?.LogError(
                    $"Failed to launch game: AppId={game?.AppId}, name={game?.AppName}, mode={game?.LaunchMode}",
                    ex);
                return ValidationResult.Failure($"Failed to launch game: {ex.Message}");
            }
            finally
            {
                if (needsFailureCleanup && !launchHandedOffToSession)
                {
                    try
                    {
                        RunImmediateLaunchSessionCleanup(
                            appId,
                            0,
                            win32DeployState,
                            activeProcessRegistryConfigured,
                            branchRestoreOnExit,
                            stubExeRestore);
                    }
                    catch (Exception exCleanup)
                    {
                        _logger?.LogWarning($"Launch failure cleanup failed: {exCleanup.Message}");
                    }
                }

                if (launchMarkedInProgress && appId != 0)
                {
                    lock (_launchInProgressLock)
                        _launchInProgressAppIds.Remove(appId);
                }
            }
        }

        private ValidationResult ValidateGameConfig(GameConfig game)
        {
            if (game == null)
            {
                _logger?.LogError("Launch validation failed: game configuration is null");
                return ValidationResult.Failure("Game configuration cannot be null");
            }

            if (game.AppId == 0)
            {
                _logger?.LogError(
                    $"Launch validation failed: Steam App ID is missing (name={game.AppName}, path={game.Path})");
                return ValidationResult.Failure("Steam App ID is required to launch a game");
            }

            if (string.IsNullOrWhiteSpace(game.AppName))
            {
                _logger?.LogError($"Launch validation failed: app name is empty (AppId={game.AppId}, path={game.Path})");
                return ValidationResult.Failure("App name cannot be empty");
            }

            if (string.IsNullOrWhiteSpace(game.Path))
            {
                _logger?.LogError($"Launch validation failed: executable path is empty (AppId={game.AppId}, name={game.AppName})");
                return ValidationResult.Failure("Game executable path cannot be empty");
            }

            bool exeOk = GameFolderPathHelper.TryResolveStoredExecutable(game, out string resolvedExe);
            _logger?.LogDebug($"Validate: AppId={game.AppId}, Path={game.Path}, Executable exists={exeOk}" + (exeOk ? $" ({resolvedExe})" : string.Empty));
            if (!exeOk)
            {
                _logger?.LogError(
                    $"Launch validation failed: executable not found (AppId={game.AppId}, name={game.AppName}, path={game.Path})");
                return ValidationResult.Failure(GameFolderPathHelper.GetMissingStoredExecutableMessage(game));
            }

            return ValidationResult.Success();
        }

        private ValidationResult ValidateEmulatorBinariesForSteamAppId(GameConfig game, bool useX64, bool requireLaunchModeBinaries)
        {
            if (!requireLaunchModeBinaries)
            {
                if (IsSteamClientModeAvailable())
                    return ValidationResult.Success();

                _logger?.LogError(
                    $"Emulator binaries missing: AppId={game?.AppId}, mode={game?.LaunchMode}, arch={(useX64 ? "x64" : "x86")}, need goldberg\\SteamClient");
                return ValidationResult.Failure(
                    "Goldberg emulator files are missing under goldberg\\SteamClient. Install or update the emulator.");
            }

            GoldbergLaunchMode launchMode = game?.LaunchMode ?? GoldbergLaunchMode.SteamClient;

            if (launchMode == GoldbergLaunchMode.StandardSteamApi)
            {
                if (PathConstants.HasGoldbergStandardSteamApiFiles(useX64))
                    return ValidationResult.Success();

                _logger?.LogError(
                    $"Emulator binaries missing: AppId={game?.AppId}, mode={launchMode}, arch={(useX64 ? "x64" : "x86")}, need goldberg\\SteamApi");
                return ValidationResult.Failure(
                    "Standard steam_api Goldberg DLLs are missing under goldberg\\SteamApi. "
                    + "Run Goldberg Update or repair the emulator.");
            }

            if (launchMode == GoldbergLaunchMode.SteamDllBesideExe)
            {
                if (IsSteamDllModeAvailable())
                    return ValidationResult.Success();

                _logger?.LogError(
                    $"Emulator binaries missing: AppId={game?.AppId}, mode={launchMode}, need Steam.dll under goldberg\\SteamOld");
                return ValidationResult.Failure(
                    "Steam.dll is not in goldberg\\SteamOld. Run Goldberg Update or install Steam, then try again.");
            }

            if (launchMode == GoldbergLaunchMode.ColdClient)
            {
                if (IsSteamClientModeAvailable() && ColdClientInstallService.AreInstalled())
                    return ValidationResult.Success();

                _logger?.LogError(
                    $"Emulator binaries missing: AppId={game?.AppId}, mode={launchMode}, need goldberg\\SteamClient + goldberg\\ColdClientLoader");
                return ValidationResult.Failure(
                    "ColdClient requires Goldberg steamclient files and ColdClient files under goldberg\\ColdClientLoader. "
                    + "Launch again to download missing ColdClient files, and run Goldberg Update if steamclient DLLs are missing.");
            }

            if (IsSteamClientModeAvailable())
                return ValidationResult.Success();

            _logger?.LogError(
                $"Emulator binaries missing: AppId={game?.AppId}, mode={launchMode}, arch={(useX64 ? "x64" : "x86")}, need goldberg\\SteamClient");
            return ValidationResult.Failure(
                "Goldberg Steam client files are missing under goldberg\\SteamClient. Please download or update the emulator.");
        }

        private static bool IsSteamClientModeAvailable() => PathConstants.HasSteamClientGoldbergFiles();

        private static bool IsSteamDllModeAvailable()
        {
            SteamInstallationPathHelper.TryRefreshSteamDllInGoldbergFolder();
            return SteamInstallationPathHelper.IsSteamDllPresentInGoldbergFolder();
        }

        private bool TryPrepareColdClientLaunch(
            GameConfig game,
            bool useX64,
            string gameExePath,
            string gameExeRunDir,
            string gameCommandLine,
            out string loaderExePath,
            out string loaderWorkingDirectory,
            out string loaderArguments,
            out string errorMessage)
        {
            loaderExePath = null;
            loaderWorkingDirectory = null;
            loaderArguments = gameCommandLine ?? string.Empty;
            errorMessage = null;

            loaderExePath = ColdClientLoaderIniWriter.GetLoaderPathForGameArch(useX64);
            if (string.IsNullOrEmpty(loaderExePath) || !File.Exists(loaderExePath))
            {
                errorMessage = "ColdClient loader EXE is missing under goldberg\\ColdClientLoader.";
                return false;
            }

            string gameLibrary = PathConstants.GetGameFolder(game.AppId);
            string steamClient32 = Path.Combine(gameLibrary, PathConstants.GoldbergSteamClientDll32);
            string steamClient64 = Path.Combine(gameLibrary, PathConstants.GoldbergSteamClientDll64);
            if (!File.Exists(steamClient32) || !File.Exists(steamClient64))
            {
                errorMessage = "ColdClient requires steamclient DLLs deployed under the game library folder.";
                return false;
            }

            bool forceOverlay = File.Exists(Path.Combine(gameLibrary, PathConstants.GoldbergGameOverlayRendererDll32))
                || File.Exists(Path.Combine(gameLibrary, PathConstants.GoldbergGameOverlayRendererDll64));

            // steamclient_extra_* only mem-patches SteamStub; inject solely when ColdClient + stub still on the exe.
            bool hasSteamStub = DetectsSteamStubOnLaunchChain(gameExePath);
            string dllsToInjectFolder = ColdClientLoaderIniWriter.ResolveStubDrmInjectFolder(hasSteamStub);
            if (hasSteamStub && string.IsNullOrEmpty(dllsToInjectFolder))
            {
                errorMessage =
                    "SteamStub was detected but ColdClient stub-patch DLLs are missing under goldberg\\ColdClientLoader\\extra_dlls. "
                    + "Reinstall ColdClient files, then try again.";
                return false;
            }

            if (!string.IsNullOrEmpty(dllsToInjectFolder))
                _logger?.LogDebug("ColdClient: injecting SteamStub in-memory patch DLLs from " + dllsToInjectFolder);
            else
                _logger?.LogDebug("ColdClient: DllsToInjectFolder left empty (no SteamStub)");

            try
            {
                string iniPath = ColdClientLoaderIniWriter.WriteLoaderIni(
                    loaderExePath,
                    game.AppId,
                    gameExePath,
                    gameExeRunDir,
                    gameCommandLine,
                    steamClient32,
                    steamClient64,
                    forceOverlay,
                    dllsToInjectFolder);
                _logger?.LogDebug($"ColdClient loader ini written: {iniPath}");
            }
            catch (Exception ex)
            {
                errorMessage = "Failed to write ColdClient loader ini: " + ex.Message;
                return false;
            }

            loaderWorkingDirectory = Path.GetDirectoryName(loaderExePath);
            return true;
        }

        // ColdClient leaves the exe alone (mem-patch). Other modes session-unpack and restore on cleanup.
        private ValidationResult TryPrepareSteamStubForLaunch(
            GameConfig game,
            string launchExecutablePath,
            out PersistedStubExeRestore stubExeRestore)
        {
            stubExeRestore = null;
            if (string.IsNullOrWhiteSpace(launchExecutablePath) || !File.Exists(launchExecutablePath))
                return ValidationResult.Success();

            if (game != null && game.LaunchMode == GoldbergLaunchMode.ColdClient)
                return ValidationResult.Success();

            string stubPatchTarget;
            try
            {
                if (!StubKitService.TryResolveSteamStubPatchTarget(launchExecutablePath, out stubPatchTarget)
                    || string.IsNullOrEmpty(stubPatchTarget))
                {
                    return ValidationResult.Success();
                }
            }
            catch (Exception ex)
            {
                _logger?.LogError("SteamStub target resolve failed for launch executable.", ex);
                return ValidationResult.Failure(
                    "Could not check the game executable for SteamStub: " + ex.Message);
            }

            DetectResult detect;
            try
            {
                detect = StubKitService.DetectExecutable(stubPatchTarget);
            }
            catch (Exception ex)
            {
                _logger?.LogError("SteamStub detect failed for launch executable.", ex);
                return ValidationResult.Failure(
                    "Could not check the game executable for SteamStub: " + ex.Message);
            }

            if (!DetectResultLooksLikeSteamStub(detect))
                return ValidationResult.Success();

            if (detect == null || !detect.CanRemove)
            {
                string variant = detect != null && !string.IsNullOrEmpty(detect.Name) ? detect.Name : "unknown";
                return ValidationResult.Failure(
                    "SteamStub was detected (" + variant + ") but cannot be removed by this build. "
                    + "Launch aborted.");
            }

            if (!string.Equals(
                    Path.GetFullPath(stubPatchTarget),
                    Path.GetFullPath(launchExecutablePath),
                    StringComparison.OrdinalIgnoreCase))
            {
                _logger?.LogDebug(
                    "SteamStub on delegated game binary; launcher="
                    + launchExecutablePath
                    + ", patch target="
                    + stubPatchTarget);
            }

            _logger?.LogDebug("SteamStub detected; unpacking for this launch session: " + stubPatchTarget);
            StubKitApplyResult apply = ServiceLocator.StubKitService.ApplyForLaunchSession(
                stubPatchTarget,
                _logger);
            if (apply == null || !apply.Success)
            {
                return ValidationResult.Failure(FormatStubApplyFailureMessage(apply, stubPatchTarget));
            }

            string exeFull = Path.GetFullPath(stubPatchTarget);
            stubExeRestore = new PersistedStubExeRestore
            {
                ExecutablePath = exeFull,
                BackupPath = PathConstants.BuildStubOriginalBackupPath(exeFull),
            };
            _logger?.LogDebug(
                "SteamStub session unpack complete; will restore original on cleanup: " + stubExeRestore.BackupPath);
            return ValidationResult.Success();
        }

        private static string FormatStubApplyFailureMessage(StubKitApplyResult apply, string executablePath)
        {
            string name = Path.GetFileName(executablePath);
            if (apply == null)
                return "Failed to unpack SteamStub on " + name + ".";

            switch (apply.Outcome)
            {
                case StubKitApplyOutcome.NoStubFound:
                    return "SteamStub detection changed while preparing " + name + "; launch aborted.";
                case StubKitApplyOutcome.CannotRemove:
                    return "SteamStub on " + name + " was detected but cannot be removed by this build.";
                case StubKitApplyOutcome.ExistingBackupConflict:
                    return "A previous SteamStub backup already exists beside " + name
                        + " (" + Path.GetFileName(apply.LogDetail) + "). "
                        + "Restore or remove that backup, then try again.";
                case StubKitApplyOutcome.FileReplaceFailed:
                    return "SteamStub was unpacked for " + name
                        + " but the executable could not be replaced. Close the game and try again.";
                case StubKitApplyOutcome.ExecutablePathInvalid:
                    return "Could not change SteamStub on " + name + ". Set a valid executable in Properties.";
                default:
                    string detail = string.IsNullOrWhiteSpace(apply.LogDetail) ? null : apply.LogDetail;
                    return string.IsNullOrEmpty(detail)
                        ? "Could not unpack SteamStub on " + name + "."
                        : "Could not unpack SteamStub on " + name + ": " + detail;
            }
        }

        // True when SteamStub is still present. Use CanRemove as well as Variant: large-file headers-only
        // detect reports Name="SteamStub (.bind)" with Variant=None and CanRemove=true.
        private static bool DetectsSteamStubOnLaunchChain(string launchExecutablePath)
        {
            if (string.IsNullOrWhiteSpace(launchExecutablePath) || !File.Exists(launchExecutablePath))
                return false;

            try
            {
                string stubPatchTarget;
                if (!StubKitService.TryResolveSteamStubPatchTarget(launchExecutablePath, out stubPatchTarget)
                    || string.IsNullOrEmpty(stubPatchTarget))
                {
                    return false;
                }

                return DetectResultLooksLikeSteamStub(StubKitService.DetectExecutable(stubPatchTarget));
            }
            catch
            {
                return false;
            }
        }

        private static bool DetectResultLooksLikeSteamStub(DetectResult detect)
        {
            if (detect == null)
                return false;
            if (detect.CanRemove || detect.Variant != StubVariant.None)
                return true;
            return !string.IsNullOrEmpty(detect.Name)
                && detect.Name.IndexOf("SteamStub", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private bool TryResolveLaunchUseX64(GameConfig game, out bool useX64)
        {
            return TryResolveLaunchUseX64(game, launchExecutablePath: null, out useX64);
        }

        private bool TryResolveLaunchUseX64(GameConfig game, string launchExecutablePath, out bool useX64)
        {
            useX64 = true;
            if (!string.IsNullOrWhiteSpace(launchExecutablePath) && File.Exists(launchExecutablePath))
            {
                if (SteamApiValidator.TryDetectExecutableIsX64(launchExecutablePath, out bool launchIsX64))
                {
                    useX64 = launchIsX64;
                    return true;
                }
            }

            if (game == null)
                return false;

            string exeForArch = GameFolderPathHelper.TryResolveStoredExecutable(game, out string resolved)
                ? resolved
                : game.Path;
            if (string.IsNullOrWhiteSpace(exeForArch) || !File.Exists(exeForArch))
                return false;

            if (!SteamApiValidator.TryDetectExecutableIsX64(exeForArch, out bool storedIsX64))
                return false;

            useX64 = storedIsX64;
            return true;
        }

        private void RefreshSteamInterfacesForStandardLaunch(
            GameConfig game,
            string launchExePath,
            string gameRootFolder,
            bool useX64)
        {
            if (game == null || game.AppId == 0)
                return;

            string steamSettingsPath = PathConstants.GetGameSteamSettingsPath(game.AppId);
            string startFolder = !string.IsNullOrWhiteSpace(game.StartFolder)
                ? game.StartFolder
                : gameRootFolder;

            string sourceDll = null;
            if (SteamApiValidator.TryResolveSteamApiSourceForInterfaces(startFolder, launchExePath, useX64, out sourceDll) ||
                SteamApiValidator.TryResolveSteamApiSourceForInterfaces(startFolder, launchExePath, !useX64, out sourceDll))
            {
                if (ServiceLocator.SteamInterfacesService.TryWriteSteamInterfacesFromSteamApi(
                        steamSettingsPath, sourceDll, overwrite: true))
                {
                    _logger?.LogDebug(
                        $"Refreshed {PathConstants.GoldbergSteamInterfacesFileName} from {sourceDll} for app {game.AppId}");
                    return;
                }
            }

            _logger?.LogWarning(
                $"Could not refresh {PathConstants.GoldbergSteamInterfacesFileName} for app {game.AppId} from a Valve steam_api beside the launch executable.");
        }

        private static GameConfig ReloadGameConfigFromLibrary(GameConfig game)
        {
            if (game == null || game.GameGuid == Guid.Empty)
                return game;
            var fresh = ServiceLocator.GameDataService.GetGame(game.GameGuid);
            return fresh ?? game;
        }

        private static readonly string[] SteamClientAndOverlayDllFileNames =
        {
            PathConstants.GoldbergSteamClientDll32,
            PathConstants.GoldbergSteamClientDll64,
            PathConstants.GoldbergGameOverlayRendererDll32,
            PathConstants.GoldbergGameOverlayRendererDll64,
        };

        // These DLLs may ship with the game (e.g. GoldSrc Steam.dll), so they are moved to .sge and restored at cleanup.
        private void MoveAsideStraySteamDllsBesideExecutable(
            string exeDirectory,
            bool besideExeDeployActive,
            Win32DllDeploymentState deployState)
        {
            string[] fileNames = besideExeDeployActive
                ? SteamClientAndOverlayDllFileNames
                : new[] { PathConstants.GoldbergSteamDllFileName };

            MoveAsideStrayDlls(exeDirectory, fileNames, () => GetOrCreatePrimaryDeploySite(deployState));
        }

        /// <summary>
        /// SteamClient mode: ActiveProcess points at games/{appId} Goldberg steamclient. Any steamclient or
        /// overlay beside the exe (shipped with the game or left from StandardSteamApi) wins DLL search and
        /// breaks init. Restore steam_api from .sge when Goldberg overwrote it so the original pairs with
        /// the registry client path.
        /// </summary>
        private void SanitizeSteamClientLaunchSites(
            string exeDirectory,
            string startFolder,
            bool useX64,
            Win32DllDeploymentState deployState)
        {
            var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(exeDirectory) && Directory.Exists(exeDirectory))
                dirs.Add(Path.GetFullPath(exeDirectory));
            CollectSteamApiDeployDirectories(startFolder, useX64, dirs);
            CollectSteamApiDeployDirectories(exeDirectory, useX64, dirs);

            if (dirs.Count == 0)
                return;

            int movedClients = 0;
            int restoredApis = 0;
            Func<StandardDeploySite> getSite = () => GetOrCreatePrimaryDeploySite(deployState);
            string apiFileName = useX64
                ? PathConstants.GoldbergStandardSteamApiDll64
                : PathConstants.GoldbergStandardSteamApiDll32;

            foreach (string dir in dirs)
            {
                int presentBefore = CountExistingFiles(dir, SteamClientAndOverlayDllFileNames);
                if (presentBefore > 0)
                {
                    MoveAsideStrayDlls(dir, SteamClientAndOverlayDllFileNames, getSite);
                    int presentAfter = CountExistingFiles(dir, SteamClientAndOverlayDllFileNames);
                    movedClients += Math.Max(0, presentBefore - presentAfter);
                }

                if (TryRestoreSteamApiFromLaunchBackup(dir, apiFileName))
                    restoredApis++;
            }

            if (movedClients > 0 || restoredApis > 0)
            {
                _logger?.LogDebug(
                    $"SteamClient launch sanitize: moved {movedClients} stray client/overlay file(s); "
                    + $"restored {restoredApis} steam_api from backup.");
            }
        }

        private static int CountExistingFiles(string directory, string[] fileNames)
        {
            if (string.IsNullOrWhiteSpace(directory) || fileNames == null)
                return 0;

            int count = 0;
            foreach (string name in fileNames)
            {
                if (File.Exists(Path.Combine(directory, name)))
                    count++;
            }

            return count;
        }

        private static void CollectSteamApiDeployDirectories(string root, bool useX64, HashSet<string> deployDirs)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root) || deployDirs == null)
                return;

            string preferred = useX64
                ? PathConstants.GoldbergStandardSteamApiDll64
                : PathConstants.GoldbergStandardSteamApiDll32;
            string other = useX64
                ? PathConstants.GoldbergStandardSteamApiDll32
                : PathConstants.GoldbergStandardSteamApiDll64;

            try
            {
                string rootFull = Path.GetFullPath(root);
                if (File.Exists(Path.Combine(rootFull, preferred))
                    || File.Exists(Path.Combine(rootFull, other)))
                {
                    deployDirs.Add(rootFull);
                }

                foreach (string dir in Directory.EnumerateDirectories(rootFull))
                {
                    if (File.Exists(Path.Combine(dir, preferred))
                        || File.Exists(Path.Combine(dir, other)))
                    {
                        deployDirs.Add(Path.GetFullPath(dir));
                    }
                }
            }
            catch
            {
            }
        }

        private static bool TryRestoreSteamApiFromLaunchBackup(string directory, string apiFileName)
        {
            if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(apiFileName))
                return false;

            string path = Path.Combine(directory, apiFileName);
            string backupPath = path + PathConstants.SteamApiBackupSidecarExtension;
            if (!File.Exists(backupPath) || !File.Exists(path))
                return false;

            try
            {
                long liveLen = new FileInfo(path).Length;
                long backupLen = new FileInfo(backupPath).Length;
                if (liveLen == backupLen)
                    return false;

                File.Copy(backupPath, path, overwrite: true);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void MoveAsideStrayDlls(string directory, string[] fileNames, Func<StandardDeploySite> getSite)
        {
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                return;

            foreach (string fileName in fileNames)
            {
                string path = Path.Combine(directory, fileName);
                if (!File.Exists(path))
                    continue;
                try
                {
                    MoveAsideWithBackup(path, getSite());
                    _logger?.LogDebug($"Moved stray {fileName} aside before launch (restored at cleanup): {path}");
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning($"Could not move stray {fileName} aside at {path}: {ex.Message}");
                }
            }
        }

        // An existing .sge already holds the original from an unrestored session, so the current file is a stale Goldberg copy.
        private static void MoveAsideWithBackup(string path, StandardDeploySite site)
        {
            if (site == null)
                throw new ArgumentNullException(nameof(site));

            string backupPath = path + PathConstants.SteamApiBackupSidecarExtension;
            if (File.Exists(backupPath))
                File.Delete(path);
            else
                File.Move(path, backupPath);

            site.Files.Add(new FileDeployment { TargetPath = path, BackupPath = backupPath, HadOriginal = true });
        }

        private ValidationResult EnsureSteamDllInGoldbergFolder()
        {
            if (IsSteamDllModeAvailable())
                return ValidationResult.Success();

            _logger?.LogError("Steam.dll is missing from goldberg\\SteamOld (Steam.dll launch mode)");
            return ValidationResult.Failure(
                "Steam.dll is not in goldberg\\SteamOld. Run Goldberg Update or install Steam, then try again.");
        }

        private static List<string> CollectStandardGoldbergDeployTargetPaths(
            string gameRootFolder,
            bool useX64,
            string preferredApiPath)
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(preferredApiPath))
            {
                foreach (string path in SteamApiValidator.GetSameHashDeployTargetPaths(
                             gameRootFolder, useX64, preferredApiPath))
                {
                    paths.Add(path);
                }

                return paths.ToList();
            }

            if (string.IsNullOrEmpty(gameRootFolder) || !Directory.Exists(gameRootFolder))
                return new List<string>();

            foreach (string existing in SteamApiValidator.GetDeployTargetPathsForBitness(gameRootFolder, useX64))
                paths.Add(existing);

            return paths.ToList();
        }

        // ActiveProcess must reference the experimental steamclient copied beside the launch executable (game folder).
        private static bool TryResolveStandardModeRegistryDirectory(
            string launchExeDirectory,
            bool useX64,
            Win32DllDeploymentState deployState,
            out string registryDllDirectory,
            out string registrySteamClientPath)
        {
            registryDllDirectory = null;
            registrySteamClientPath = null;

            string steamClientFileName = useX64 ? PathConstants.GoldbergSteamClientDll64 : PathConstants.GoldbergSteamClientDll32;

            if (TryGetDeployedSteamClientDirectory(launchExeDirectory, steamClientFileName, out registryDllDirectory))
            {
                registrySteamClientPath = Path.Combine(registryDllDirectory, steamClientFileName);
                return true;
            }

            if (deployState?.Sites != null)
            {
                foreach (StandardDeploySite site in deployState.Sites)
                {
                    if (site?.Files == null)
                        continue;

                    foreach (FileDeployment file in site.Files)
                    {
                        if (file?.TargetPath == null)
                            continue;

                        if (!string.Equals(Path.GetFileName(file.TargetPath), steamClientFileName, StringComparison.OrdinalIgnoreCase))
                            continue;

                        string directory = Path.GetDirectoryName(file.TargetPath);
                        if (string.IsNullOrEmpty(directory))
                            continue;

                        string clientPath = Path.Combine(directory, steamClientFileName);
                        if (!File.Exists(clientPath))
                            continue;

                        registryDllDirectory = directory;
                        registrySteamClientPath = clientPath;
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool TryGetDeployedSteamClientDirectory(
            string directory,
            string steamClientFileName,
            out string registryDllDirectory)
        {
            registryDllDirectory = null;
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                return false;

            string clientPath = Path.Combine(directory, steamClientFileName);
            if (!File.Exists(clientPath))
                return false;

            registryDllDirectory = directory;
            return true;
        }

        private ValidationResult DeployStandardGoldbergReleaseToAllTargets(
            GameConfig game,
            bool useX64,
            string gameRootFolder,
            string launchExeDirectory,
            string launchExePath,
            Win32DllDeploymentState deployState)
        {
            string startFolder = !string.IsNullOrWhiteSpace(game?.StartFolder)
                ? game.StartFolder
                : gameRootFolder;

            string preferredApiPath = null;
            if (!SteamApiValidator.TryResolveSteamApiForExecutable(
                    startFolder, launchExePath, useX64, out preferredApiPath) &&
                !string.IsNullOrEmpty(launchExeDirectory))
            {
                string dllName = useX64
                    ? PathConstants.GoldbergStandardSteamApiDll64
                    : PathConstants.GoldbergStandardSteamApiDll32;
                string besideLaunch = Path.Combine(launchExeDirectory, dllName);
                if (File.Exists(besideLaunch))
                    preferredApiPath = besideLaunch;
            }

            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in CollectStandardGoldbergDeployTargetPaths(gameRootFolder, useX64, preferredApiPath))
                targets.Add(path);

            if (!string.IsNullOrEmpty(launchExeDirectory) && Directory.Exists(launchExeDirectory))
            {
                string steamApiFileName = useX64
                    ? PathConstants.GoldbergStandardSteamApiDll64
                    : PathConstants.GoldbergStandardSteamApiDll32;
                targets.Add(Path.Combine(launchExeDirectory, steamApiFileName));
            }

            if (targets.Count == 0)
                return ValidationResult.Failure(
                    "Experimental mode needs a game executable folder or an existing steam_api DLL under the game folder.");

            _logger?.LogDebug(
                $"Standard Goldberg deploy targets ({targets.Count})" +
                (string.IsNullOrEmpty(preferredApiPath) ? string.Empty : $"; preferred={preferredApiPath}") +
                $": {string.Join("; ", targets)}");

            foreach (string steamApiDeployPath in targets)
            {
                // Register before copying so a partial deploy is still restored by failure cleanup.
                var site = new StandardDeploySite();
                if (deployState != null)
                    deployState.Sites.Add(site);
                var siteResult = DeployStandardGoldbergReleaseToSite(game, useX64, steamApiDeployPath, site);
                if (!siteResult.IsValid)
                    return siteResult;
            }

            return ValidationResult.Success();
        }

        private ValidationResult DeployStandardGoldbergReleaseToSite(
            GameConfig game, bool useX64, string steamApiDeployPath, StandardDeploySite site)
        {
            try
            {
                string steamApiFileName = useX64 ? PathConstants.GoldbergStandardSteamApiDll64 : PathConstants.GoldbergStandardSteamApiDll32;
                if (!PathConstants.HasGoldbergStandardSteamApiFiles(useX64))
                {
                    return ValidationResult.Failure(
                        "Standard steam_api Goldberg DLLs are missing under goldberg\\SteamApi. "
                        + "Run Goldberg Update or repair the emulator.");
                }

                string steamApiSrc = PathConstants.CombineGoldbergStandardSteamApiPath(useX64);
                string steamClientSrc = PathConstants.CombineGoldbergStandardSteamApiSteamClientPath(useX64);

                string deployDirectory = Path.GetDirectoryName(steamApiDeployPath);
                if (string.IsNullOrEmpty(deployDirectory))
                    return ValidationResult.Failure("steam_api deployment directory is empty.");

                Directory.CreateDirectory(deployDirectory);
                MoveAsideStrayDlls(deployDirectory, SteamClientAndOverlayDllFileNames, () => site);

                CopyWithOptionalBackup(steamApiSrc, steamApiDeployPath, site);
                _logger?.LogDebug($"Deployed standard Goldberg {steamApiFileName} to {steamApiDeployPath}");

                string steamClientFileName = useX64 ? PathConstants.GoldbergSteamClientDll64 : PathConstants.GoldbergSteamClientDll32;
                string steamClientDest = Path.Combine(deployDirectory, steamClientFileName);
                CopyWithOptionalBackup(steamClientSrc, steamClientDest, site);
                _logger?.LogDebug($"Deployed experimental {steamClientFileName} to {steamClientDest}");
                // Experimental overlay hooks live inside steam_api; steamclient GameOverlayRenderer is not used here.
                string settingsSource = PathConstants.GetGameSteamSettingsPath(game.AppId);
                if (Directory.Exists(settingsSource))
                {
                    string settingsDest = Path.Combine(deployDirectory, PathConstants.SteamSettingsFolderName);
                    if (TryLinkSteamSettingsJunction(settingsSource, settingsDest, site, out string junctionError))
                        site.MirroredSteamSettingsPath = settingsDest;
                    else
                        _logger?.LogWarning(
                            $"Could not link {PathConstants.SteamSettingsFolderName} beside {steamApiDeployPath}: {junctionError}");
                }
                else
                    _logger?.LogWarning($"Library {PathConstants.SteamSettingsFolderName} not found at {settingsSource}; standard Goldberg may miss per-game config at {deployDirectory}.");

                return ValidationResult.Success();
            }
            catch (Exception ex)
            {
                _logger?.LogError($"Failed to deploy standard Goldberg release to {steamApiDeployPath}: {ex.Message}", ex);
                return ValidationResult.Failure($"Failed to deploy standard Goldberg release: {ex.Message}");
            }
        }

        private bool TryLinkSteamSettingsJunction(string sourceDir, string destDir, StandardDeploySite site, out string error)
        {
            DirectoryJunctionHelper.RemoveJunctionIfPresent(destDir);

            // A real folder here belongs to the game (or the user); rename it aside instead of deleting it.
            string backupDir = destDir + PathConstants.SteamApiBackupSidecarExtension;
            if (Directory.Exists(destDir))
            {
                if (Directory.Exists(backupDir) || File.Exists(backupDir))
                {
                    error = $"A real {PathConstants.SteamSettingsFolderName} folder exists and {backupDir} is already taken; leaving both in place.";
                    return false;
                }

                Directory.Move(destDir, backupDir);
                _logger?.LogDebug($"Moved existing {PathConstants.SteamSettingsFolderName} aside (restored at cleanup): {backupDir}");
            }

            if (Directory.Exists(backupDir))
                site.SteamSettingsBackupPath = backupDir;

            string sourceFull = Path.GetFullPath(sourceDir);
            string destParent = Path.GetDirectoryName(destDir);
            if (!string.IsNullOrEmpty(destParent))
                Directory.CreateDirectory(destParent);

            if (!DirectoryJunctionHelper.TryCreateDirectoryJunction(destDir, sourceFull, out error))
                return false;

            _logger?.LogDebug(
                $"Linked {PathConstants.SteamSettingsFolderName} junction: {destDir} -> {sourceFull}");
            return true;
        }

        private ValidationResult DeploySteamClientBothArchesToDirectory(string dllTargetDirectory, GoldbergLaunchMode launchMode)
        {
            var setup32 = DeployGoldbergClientDlls(false, dllTargetDirectory, deploySteamDllOnly: false, win32DeployState: null);
            if (!setup32.IsValid)
            {
                _logger?.LogError(
                    $"Emulator DLL setup failed: mode={launchMode}, target={dllTargetDirectory}, arch=x86: {setup32.ErrorMessage}");
                return setup32;
            }

            var setup64 = DeployGoldbergClientDlls(true, dllTargetDirectory, deploySteamDllOnly: false, win32DeployState: null);
            if (!setup64.IsValid)
            {
                _logger?.LogError(
                    $"Emulator DLL setup failed: mode={launchMode}, target={dllTargetDirectory}, arch=x64: {setup64.ErrorMessage}");
                return setup64;
            }

            return ValidationResult.Success();
        }

        private ValidationResult DeployGoldbergClientDlls(bool useX64, string targetDirectory, bool deploySteamDllOnly, Win32DllDeploymentState win32DeployState)
        {
            try
            {
                if (string.IsNullOrEmpty(targetDirectory))
                    return ValidationResult.Failure("Target directory for emulator DLLs is empty");

                Directory.CreateDirectory(targetDirectory);

                string steamName = useX64 ? PathConstants.GoldbergSteamClientDll64 : PathConstants.GoldbergSteamClientDll32;
                string overlayName = useX64 ? PathConstants.GoldbergGameOverlayRendererDll64 : PathConstants.GoldbergGameOverlayRendererDll32;

                if (deploySteamDllOnly)
                {
                    string oldSrc = PathConstants.CombineGoldbergSteamDllPath();
                    string oldDest = Path.Combine(targetDirectory, PathConstants.GoldbergSteamDllFileName);
                    if (!File.Exists(oldSrc))
                    {
                        _logger?.LogError($"Required DLL not found: {oldSrc}");
                        return ValidationResult.Failure($"Required DLL not found: {oldSrc}");
                    }

                    CopyWithOptionalBackup(oldSrc, oldDest, GetOrCreatePrimaryDeploySite(win32DeployState));
                    _logger?.LogDebug("Steam.dll mode: copied Steam.dll only");
                }
                else
                {
                    string steamSrc = PathConstants.CombineGoldbergSteamClientDllPath(useX64);
                    string steamDest = Path.Combine(targetDirectory, steamName);
                    if (!File.Exists(steamSrc))
                    {
                        _logger?.LogError($"Required DLL not found: {steamSrc}");
                        return ValidationResult.Failure($"Required DLL not found: {steamSrc}");
                    }
                    var deploySite = GetOrCreatePrimaryDeploySite(win32DeployState);
                    CopyWithOptionalBackup(steamSrc, steamDest, deploySite);
                    _logger?.LogDebug($"Copied {steamName}");

                    string overlaySrc = PathConstants.CombineGoldbergGameOverlayRendererPath(useX64);
                    string overlayDest = Path.Combine(targetDirectory, overlayName);
                    if (File.Exists(overlaySrc))
                    {
                        CopyWithOptionalBackup(overlaySrc, overlayDest, deploySite);
                        _logger?.LogDebug($"Copied {overlayName}");
                    }
                    else
                        _logger?.LogWarning($"Overlay DLL not found: {overlaySrc} (non-critical)");

                }

                return ValidationResult.Success();
            }
            catch (Exception ex)
            {
                _logger?.LogError($"Failed to setup game emulator: {ex.Message}", ex);
                return ValidationResult.Failure($"Failed to setup game emulator: {ex.Message}");
            }
        }

        private static StandardDeploySite GetOrCreatePrimaryDeploySite(Win32DllDeploymentState state)
        {
            if (state == null)
                return null;
            if (state.Sites.Count == 0)
                state.Sites.Add(new StandardDeploySite());
            return state.Sites[0];
        }

        private void CopyWithOptionalBackup(string sourcePath, string targetPath, StandardDeploySite site)
        {
            if (site == null)
            {
                File.Copy(sourcePath, targetPath, overwrite: true);
                return;
            }

            var deployment = new FileDeployment { TargetPath = targetPath };
            string backupPath = targetPath + PathConstants.SteamApiBackupSidecarExtension;

            // An existing .sge is the true original left by an unrestored session; never overwrite it with the current file.
            if (File.Exists(backupPath))
            {
                deployment.HadOriginal = true;
                deployment.BackupPath = backupPath;
                _logger?.LogDebug($"Keeping existing original backup: {backupPath}");
            }
            else if (File.Exists(targetPath))
            {
                deployment.HadOriginal = true;
                deployment.BackupPath = backupPath;
                File.Copy(targetPath, backupPath, overwrite: false);
            }

            LaunchSessionCleanupService.DeleteLegacySteamApiDeploymentBackup(targetPath);
            site.Files.Add(deployment);
            File.Copy(sourcePath, targetPath, overwrite: true);
        }

        private void CompleteLaunchSessionCleanup(
            ulong appId,
            int processId,
            Win32DllDeploymentState deployState,
            bool restoreActiveProcessRegistry,
            BranchRestoreInfo branchRestoreOnExit,
            PersistedStubExeRestore stubExeRestore = null)
        {
            if (appId != 0)
                CancelRegistryRestoreTimer(appId);

            string manifestPath = null;
            lock (_manifestPathLock)
            {
                if (_manifestPathByAppId.TryGetValue(appId, out manifestPath))
                    _manifestPathByAppId.Remove(appId);
            }

            lock (_watcherActiveLock)
                _watcherActiveAppIds.Remove(appId);

            if (stubExeRestore == null)
                stubExeRestore = TryTakeStubExeRestoreForProcess(processId);

            PersistedLaunchSession session = BuildPersistedLaunchSession(
                appId,
                processId,
                deployState,
                restoreActiveProcessRegistry,
                branchRestoreOnExit,
                stubExeRestore);
            _launchSessionCleanup.TryExecuteCleanupWithPendingRetries(
                manifestPath,
                session,
                ApplicationConstants.LaunchCleanupPendingRetryMaxAttemptsInline,
                ApplicationConstants.LaunchCleanupPendingRetryDelayMs);

            lock (_sourceModRestoreLock)
            {
                _sourceModRestoreByProcessId.Remove(processId);
                _sourceModRestoreByProcessId.Remove(0);
            }
        }

        private void RunImmediateLaunchSessionCleanup(
            ulong appId,
            int processId,
            Win32DllDeploymentState deployState,
            bool restoreActiveProcessRegistry,
            BranchRestoreInfo branchRestoreOnExit,
            PersistedStubExeRestore stubExeRestore = null)
        {
            if (appId != 0)
                CancelRegistryRestoreTimer(appId);

            string manifestPath = null;
            lock (_manifestPathLock)
            {
                if (appId != 0 && _manifestPathByAppId.TryGetValue(appId, out manifestPath))
                    _manifestPathByAppId.Remove(appId);
            }

            lock (_watcherActiveLock)
                _watcherActiveAppIds.Remove(appId);

            _launchSessionCleanup.TryDeleteManifest(manifestPath);
            if (stubExeRestore == null)
                stubExeRestore = TryTakeStubExeRestoreForProcess(processId);

            PersistedLaunchSession session = BuildPersistedLaunchSession(
                appId,
                processId,
                deployState,
                restoreActiveProcessRegistry,
                branchRestoreOnExit,
                stubExeRestore);
            _launchSessionCleanup.TryExecuteCleanupWithPendingRetries(
                null,
                session,
                ApplicationConstants.LaunchCleanupPendingRetryMaxAttemptsInline,
                ApplicationConstants.LaunchCleanupPendingRetryDelayMs);

            lock (_sourceModRestoreLock)
            {
                _sourceModRestoreByProcessId.Remove(processId);
                _sourceModRestoreByProcessId.Remove(0);
            }
        }

        private void ReleaseLaunchSessionTracking(int processId)
        {
            lock (_branchRestoreLock)
                _branchRestoreByProcessId.Remove(processId);

            lock (_deployLock)
                _win32DeploymentByProcessId.Remove(processId);

            lock (_stubExeRestoreLock)
                _stubExeRestoreByProcessId.Remove(processId);

            lock (_activeProcessRegistryLock)
                _processIdsWithActiveProcessRegistry.Remove(processId);

            lock (_sourceModRestoreLock)
            {
                _sourceModRestoreByProcessId.Remove(processId);
                _sourceModRestoreByProcessId.Remove(0);
            }
        }

        private void RememberStubExeRestoreForProcess(int processId, PersistedStubExeRestore stubExeRestore)
        {
            if (processId <= 0 || stubExeRestore == null)
                return;

            lock (_stubExeRestoreLock)
                _stubExeRestoreByProcessId[processId] = stubExeRestore;
        }

        private PersistedStubExeRestore TryTakeStubExeRestoreForProcess(int processId)
        {
            if (processId <= 0)
                return null;

            lock (_stubExeRestoreLock)
            {
                if (!_stubExeRestoreByProcessId.TryGetValue(processId, out PersistedStubExeRestore restore))
                    return null;
                _stubExeRestoreByProcessId.Remove(processId);
                return restore;
            }
        }

        private bool IsWatcherResponsibleForCleanup(ulong appId)
        {
            lock (_watcherActiveLock)
                return _watcherActiveAppIds.Contains(appId);
        }

        private PersistedLaunchSession BuildPersistedLaunchSession(
            ulong appId,
            int processId,
            Win32DllDeploymentState deployState,
            bool restoreActiveProcessRegistry,
            BranchRestoreInfo branchRestoreOnExit,
            PersistedStubExeRestore stubExeRestore = null,
            bool deferRegistryRestoreUntilExit = false)
        {
            var session = new PersistedLaunchSession
            {
                AppId = appId,
                GameProcessId = processId,
                SessionGeneration = Guid.NewGuid().ToString("D"),
                RestoreActiveProcessRegistry = restoreActiveProcessRegistry,
                DeferRegistryRestoreUntilExit = deferRegistryRestoreUntilExit,
                GameLibraryFolder = appId != 0 ? PathConstants.GetGameFolder(appId) : null,
                LoadDllsFolder = appId != 0 ? PathConstants.CombineGameSteamSettingsLoadDllsDirectory(appId) : null,
                DeploySites = MapDeploySites(deployState),
                SourceModRestore = TryGetPersistedSourceModRestore(processId),
                StubExeRestore = stubExeRestore,
            };

            if (branchRestoreOnExit != null)
            {
                session.BranchRestore = new PersistedBranchRestore
                {
                    AppId = branchRestoreOnExit.AppId,
                    BranchName = branchRestoreOnExit.BranchName,
                    IsBetaBranch = branchRestoreOnExit.IsBetaBranch,
                };
            }

            return session;
        }

        private PersistedSourceModRestore TryGetPersistedSourceModRestore(int processId)
        {
            SteamSourceModRegistryHelper.RestoreToken token = null;
            lock (_sourceModRestoreLock)
            {
                if (!_sourceModRestoreByProcessId.TryGetValue(processId, out token))
                {
                    if (processId != 0 || !_sourceModRestoreByProcessId.TryGetValue(0, out token))
                        return null;
                }
            }

            return new PersistedSourceModRestore
            {
                HadPreviousValue = token.HadPreviousValue,
                PreviousValue = token.PreviousValue,
            };
        }

        private static int CountDeployFiles(System.Collections.Generic.List<PersistedDeploySite> sites)
        {
            if (sites == null)
                return 0;

            int count = 0;
            foreach (PersistedDeploySite site in sites)
            {
                if (site?.Files != null)
                    count += site.Files.Count;
            }

            return count;
        }

        private static System.Collections.Generic.List<PersistedDeploySite> MapDeploySites(Win32DllDeploymentState deployState)
        {
            if (deployState?.Sites == null || deployState.Sites.Count == 0)
                return null;

            var sites = new System.Collections.Generic.List<PersistedDeploySite>();
            foreach (StandardDeploySite site in deployState.Sites)
            {
                if (site == null)
                    continue;

                var persistedSite = new PersistedDeploySite
                {
                    MirroredSteamSettingsPath = site.MirroredSteamSettingsPath,
                    SteamSettingsBackupPath = site.SteamSettingsBackupPath,
                };

                if (site.Files != null && site.Files.Count > 0)
                {
                    persistedSite.Files = new System.Collections.Generic.List<PersistedFileDeployment>();
                    foreach (FileDeployment file in site.Files)
                    {
                        persistedSite.Files.Add(new PersistedFileDeployment
                        {
                            TargetPath = file.TargetPath,
                            BackupPath = file.BackupPath,
                            HadOriginal = file.HadOriginal,
                        });
                    }
                }

                sites.Add(persistedSite);
            }

            return sites.Count > 0 ? sites : null;
        }

        private void ApplySourceModInstallPathForSession(string folderContainingSteamClient)
        {
            string applyError;
            SteamSourceModRegistryHelper.RestoreToken token;
            if (!SteamSourceModRegistryHelper.TryApplySourceModInstallPath(folderContainingSteamClient, out token, out applyError))
            {
                _logger?.LogWarning($"SourceModInstallPath registry setup failed: {applyError}");
                return;
            }

            lock (_sourceModRestoreLock)
                _sourceModRestoreByProcessId[0] = token;

            _logger?.LogDebug($"Set SourceModInstallPath to folder containing steamclient: {folderContainingSteamClient}");
        }

        private void AttachSourceModRestoreToProcess(int processId)
        {
            lock (_sourceModRestoreLock)
            {
                if (!_sourceModRestoreByProcessId.TryGetValue(0, out SteamSourceModRegistryHelper.RestoreToken token))
                    return;
                _sourceModRestoreByProcessId.Remove(0);
                _sourceModRestoreByProcessId[processId] = token;
            }
        }

        private void RestoreSourceModInstallPathForProcess(int processId)
        {
            SteamSourceModRegistryHelper.RestoreToken token = null;
            lock (_sourceModRestoreLock)
            {
                if (_sourceModRestoreByProcessId.TryGetValue(processId, out token))
                    _sourceModRestoreByProcessId.Remove(processId);
            }

            if (token == null)
                return;

            SteamSourceModRegistryHelper.RestoreSourceModInstallPath(token);
            _logger?.LogDebug("Restored SourceModInstallPath registry value after game exit.");
        }

        private void RestoreAllSourceModInstallPaths()
        {
            SteamSourceModRegistryHelper.RestoreToken[] tokens;
            lock (_sourceModRestoreLock)
            {
                tokens = new SteamSourceModRegistryHelper.RestoreToken[_sourceModRestoreByProcessId.Count];
                _sourceModRestoreByProcessId.Values.CopyTo(tokens, 0);
                _sourceModRestoreByProcessId.Clear();
            }

            foreach (SteamSourceModRegistryHelper.RestoreToken token in tokens)
                SteamSourceModRegistryHelper.RestoreSourceModInstallPath(token);
        }

        private ValidationResult ConfigureActiveProcessGoldbergDlls(bool useX64, string dllDirectory)
        {
            if (string.IsNullOrEmpty(dllDirectory))
                return ValidationResult.Failure("ActiveProcess registry directory is empty.");

            if (!SteamActiveProcessRegistryHelper.TrySetGoldbergClientDllPaths(dllDirectory, out string errorMessage))
            {
                _logger?.LogError("ActiveProcess registry setup failed: " + errorMessage);
                return ValidationResult.Failure(
                    string.IsNullOrEmpty(errorMessage)
                        ? "ActiveProcess registry setup failed."
                        : "ActiveProcess registry setup failed: " + errorMessage);
            }

            // Placeholder until the game process starts: if pid still points at a running Steam.exe,
            // steam_api can spawn the real client before we update pid after Process.Start.
            int launcherPid;
            using (Process current = Process.GetCurrentProcess())
                launcherPid = current.Id;
            SteamActiveProcessRegistryHelper.SetActiveProcessPid(launcherPid);
            _logger?.LogDebug($"ActiveProcess pid placeholder = {launcherPid} (launcher, before game start)");

            string directoryFull = Path.GetFullPath(dllDirectory);
            _logger?.LogDebug(
                "ActiveProcess registry updated (32- and 64-bit views) to Goldberg steamclient under "
                + directoryFull);
            return ValidationResult.Success();
        }

        private void SetActiveProcessPid(int processId)
        {
            SteamActiveProcessRegistryHelper.SetActiveProcessPid(processId);
            _logger?.LogDebug($"Set ActiveProcess pid = {processId}");
        }

        private void MarkActiveProcessRegistryForProcess(int processId)
        {
            lock (_activeProcessRegistryLock)
                _processIdsWithActiveProcessRegistry.Add(processId);
        }

        private void RestoreActiveProcessRegistryToSteamInstall()
        {
            SteamActiveProcessRegistryHelper.RestoreSteamClientDllPathsToSteamInstall();
            _logger?.LogDebug("Restored ActiveProcess steamclient paths to the Steam installation.");
        }

        // App shutdown: cancel all in-process registry-restore delays so they do not run after UI teardown.
        // Dispose stays in each task's finally (avoid ObjectDisposedException racing Task.Delay).
        internal void CancelPendingRegistryRestores()
        {
            List<CancellationTokenSource> pending;
            lock (_registryRestoreTimerLock)
            {
                if (_registryRestoreCancellationByAppId.Count == 0)
                    return;
                pending = new List<CancellationTokenSource>(_registryRestoreCancellationByAppId.Values);
                _registryRestoreCancellationByAppId.Clear();
            }

            foreach (CancellationTokenSource cts in pending)
            {
                try
                {
                    cts.Cancel();
                }
                catch
                {
                }
            }
        }

        private void CancelRegistryRestoreTimer(ulong appId)
        {
            if (appId == 0)
                return;

            CancellationTokenSource cts;
            lock (_registryRestoreTimerLock)
            {
                if (!_registryRestoreCancellationByAppId.TryGetValue(appId, out cts))
                    return;
                _registryRestoreCancellationByAppId.Remove(appId);
            }

            try
            {
                cts.Cancel();
            }
            catch
            {
            }

            cts.Dispose();
        }

        private void ScheduleRegistryRestoreAfterLoadWindow(
            ulong appId,
            string sessionGeneration,
            string manifestPath,
            int processId)
        {
            if (appId == 0 || string.IsNullOrEmpty(manifestPath))
                return;

            CancelRegistryRestoreTimer(appId);

            var cts = new CancellationTokenSource();
            lock (_registryRestoreTimerLock)
                _registryRestoreCancellationByAppId[appId] = cts;

            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(ApplicationConstants.LaunchRegistryRedirectDurationMs, cts.Token)
                        .ConfigureAwait(false);
                    _launchSessionCleanup.TryRestoreRegistryAfterLoadWindow(
                        manifestPath,
                        sessionGeneration,
                        processId);
                    ReleaseRegistryTrackingAfterEarlyRestore(processId);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning($"In-process registry restore after load window failed: {ex.Message}");
                }
                finally
                {
                    lock (_registryRestoreTimerLock)
                    {
                        if (_registryRestoreCancellationByAppId.TryGetValue(appId, out CancellationTokenSource current)
                            && ReferenceEquals(current, cts))
                        {
                            _registryRestoreCancellationByAppId.Remove(appId);
                        }
                    }

                    cts.Dispose();
                }
            });
        }

        private void ReleaseRegistryTrackingAfterEarlyRestore(int processId)
        {
            lock (_activeProcessRegistryLock)
                _processIdsWithActiveProcessRegistry.Remove(processId);

            lock (_sourceModRestoreLock)
            {
                _sourceModRestoreByProcessId.Remove(processId);
                _sourceModRestoreByProcessId.Remove(0);
            }
        }

        private string GetBaseFolderForLaunchOptions(GameConfig game, LaunchOption launchOption)
        {
            string baseFromStart = GameFolderPathHelper.GetLaunchBaseGameFolder(game);

            if (launchOption == null)
                return baseFromStart;

            if (!string.IsNullOrWhiteSpace(game.StartFolder) && Directory.Exists(game.StartFolder))
            {
                string installRoot = Path.GetDirectoryName(game.StartFolder);
                if (!string.IsNullOrEmpty(installRoot) && Directory.Exists(installRoot))
                {
                    bool useInstallRoot = true;
                    if (!string.IsNullOrWhiteSpace(launchOption.WorkingDir))
                    {
                        if (PathValidationHelper.TryResolveAndValidatePath(installRoot, launchOption.WorkingDir, out string resolvedWd))
                            useInstallRoot = Directory.Exists(resolvedWd);
                        else
                            useInstallRoot = false;
                    }
                    if (useInstallRoot && !string.IsNullOrEmpty(launchOption.Executable))
                    {
                        if (PathValidationHelper.TryResolveAndValidatePath(installRoot, launchOption.Executable, out string resolvedExe))
                            useInstallRoot = File.Exists(resolvedExe);
                        else
                            useInstallRoot = false;
                    }
                    if (useInstallRoot)
                        return installRoot;
                }
            }

            return baseFromStart;
        }

        private string GetEffectiveWorkingDirectory(GameConfig game, LaunchOption launchOption, string baseGameFolder)
        {
            if (launchOption != null && !string.IsNullOrWhiteSpace(launchOption.WorkingDir))
            {
                string resolved = ResolveWorkingDirectoryUnderBase(baseGameFolder, launchOption.WorkingDir, "Steam (game assets) launch option");
                return resolved ?? baseGameFolder;
            }

            if (game != null && !string.IsNullOrWhiteSpace(game.WorkingDirectory))
            {
                string resolved = ResolveWorkingDirectoryUnderBase(baseGameFolder, game.WorkingDirectory, "game WorkingDirectory");
                return resolved ?? baseGameFolder;
            }

            if (TryResolveInstalldirWorkingDirectory(game, baseGameFolder, out string installdirWd))
                return installdirWd;

            return baseGameFolder;
        }

        // When launch paths resolve from steamapps\\common, cwd must still be the game installdir (StartFolder).
        private static bool TryResolveInstalldirWorkingDirectory(GameConfig game, string baseGameFolder, out string workingDirectory)
        {
            workingDirectory = null;
            if (game == null || string.IsNullOrWhiteSpace(game.StartFolder) || !Directory.Exists(game.StartFolder))
                return false;
            if (string.IsNullOrWhiteSpace(baseGameFolder))
                return false;

            try
            {
                string installdir = Path.GetFullPath(game.StartFolder.Trim())
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string baseFull = Path.GetFullPath(baseGameFolder.Trim())
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(installdir, baseFull, StringComparison.OrdinalIgnoreCase))
                    return false;

                string installRoot = Path.GetDirectoryName(installdir);
                if (string.IsNullOrEmpty(installRoot))
                    return false;

                installRoot = Path.GetFullPath(installRoot)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!string.Equals(installRoot, baseFull, StringComparison.OrdinalIgnoreCase))
                    return false;

                workingDirectory = installdir;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private string ResolveWorkingDirectoryUnderBase(string baseGameFolder, string userPath, string contextLabel)
        {
            if (string.IsNullOrWhiteSpace(userPath))
                return null;
            if (!PathValidationHelper.TryResolveAndValidatePath(baseGameFolder, userPath.Trim(), out string resolvedWorkingDir))
            {
                _logger?.LogWarning($"Invalid or unsafe working directory ({contextLabel}): {userPath}. Using base folder instead.");
                return null;
            }
            return resolvedWorkingDir;
        }

        private string ResolveLaunchExecutable(string baseGameFolder, GameConfig game, LaunchOption launchOption, bool logWarnings, bool logResolutionSteps)
        {
            string fallback = GameFolderPathHelper.ResolveStoredPathUnderBase(baseGameFolder, game.Path);
            if (logResolutionSteps)
                _logger?.LogDebug($"Initial executable path (from game config): {fallback}");

            if (launchOption == null || string.IsNullOrEmpty(launchOption.Executable))
                return fallback;

            if (logResolutionSteps)
                _logger?.LogDebug($"Launch option executable: {launchOption.Executable}");

            foreach (string resolutionBase in EnumerateLaunchExecutableResolutionBases(baseGameFolder, game))
            {
                if (!PathValidationHelper.TryResolveAndValidatePath(resolutionBase, launchOption.Executable, out string resolved))
                    continue;

                if (logResolutionSteps)
                    _logger?.LogDebug($"Resolved executable path: {resolved} (base {resolutionBase})");

                if (!File.Exists(resolved))
                    continue;

                if (logResolutionSteps)
                    _logger?.LogDebug($"Using launch option executable: {resolved}");
                return resolved;
            }

            if (logWarnings)
                _logger?.LogWarning($"Launch option executable not found under launch bases: {launchOption.Executable}. Using game.Path instead.");
            return fallback;
        }

        private static IEnumerable<string> EnumerateLaunchExecutableResolutionBases(string baseGameFolder, GameConfig game)
        {
            var results = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void add(string path)
            {
                if (string.IsNullOrWhiteSpace(path))
                    return;
                string normalized = path.Trim();
                try
                {
                    normalized = Path.GetFullPath(normalized);
                }
                catch
                {
                }

                if (seen.Add(normalized))
                    results.Add(normalized);
            }

            add(baseGameFolder);
            if (game != null)
                add(GameFolderPathHelper.GetLaunchBaseGameFolder(game));

            return results;
        }

        private ResolvedLaunchCommand ResolveLaunchCommand(
            GameConfig game,
            LaunchOption launchOption,
            bool logResolution,
            out string baseGameFolder)
        {
            baseGameFolder = null;
            if (game == null)
                return null;

            baseGameFolder = GetBaseFolderForLaunchOptions(game, launchOption);
            string workingDirectory = GetEffectiveWorkingDirectory(game, launchOption, baseGameFolder);
            string executablePath = ResolveLaunchExecutable(
                baseGameFolder,
                game,
                launchOption,
                logWarnings: logResolution,
                logResolutionSteps: logResolution);

            if (GameFolderPathHelper.TryResolveSameNamedNativeArchSibling(executablePath, out string nativeArchExe))
            {
                if (logResolution)
                {
                    _logger?.LogDebug(
                        $"Steam-style x86 bootstrap detected; preferring native arch executable for emulator launch: {nativeArchExe}");
                }

                executablePath = nativeArchExe;
            }

            string arguments = (launchOption != null && !string.IsNullOrEmpty(launchOption.Parameters))
                ? launchOption.Parameters
                : (game.Parameters ?? string.Empty);

            return new ResolvedLaunchCommand
            {
                ExecutablePath = executablePath,
                Arguments = arguments,
                WorkingDirectory = workingDirectory
            };
        }

        private bool IsGameSessionActive(ulong appId)
        {
            if (appId == 0)
                return false;

            if (TryGetActiveLaunchedProcess(appId, out _))
                return true;

            lock (_watcherActiveLock)
            {
                if (_watcherActiveAppIds.Contains(appId))
                    return true;
            }

            return _launchSessionCleanup.HasLiveSessionForAppId(appId);
        }

        private bool TryGetActiveLaunchedProcess(ulong appId, out Process activeProcess)
        {
            activeProcess = null;
            lock (_launchedProcesses)
            {
                if (!_launchedProcesses.TryGetValue(appId, out Process process))
                    return false;

                if (process.HasExited)
                {
                    try
                    {
                        process.Exited -= Process_Exited;
                        process.Dispose();
                    }
                    catch
                    {
                    }

                    _launchedProcesses.Remove(appId);
                    return false;
                }

                activeProcess = process;
                return true;
            }
        }

        private ValidationResult ValidateGameNotAlreadyRunning(GameConfig game)
        {
            if (game == null || game.AppId == 0)
                return ValidationResult.Success();

            if (!IsGameSessionActive(game.AppId))
                return ValidationResult.Success();

            string displayName = string.IsNullOrWhiteSpace(game.AppName)
                ? $"AppId {game.AppId}"
                : game.AppName;
            return ValidationResult.Failure(
                $"{displayName} is already running. Close the game before launching again.");
        }

        private ValidationResult LaunchProcess(
            GameConfig game,
            LaunchOption launchOption = null,
            BranchRestoreInfo branchRestoreOnExit = null,
            Win32DllDeploymentState win32DeployState = null,
            bool configureActiveProcessRegistry = false,
            bool trackCleanupSession = false,
            PersistedStubExeRestore stubExeRestore = null)
        {
            try
            {
                ResolvedLaunchCommand resolved = ResolveLaunchCommand(game, launchOption, logResolution: true, out string baseGameFolder);
                string executablePath = resolved.ExecutablePath;
                string workingDirectory = resolved.WorkingDirectory;
                string launchArguments = resolved.Arguments;

                _logger?.LogDebug($"Base game folder: {baseGameFolder}");
                _logger?.LogDebug($"Working directory: {workingDirectory}");
                _logger?.LogDebug($"Final executable path: {executablePath}");
                _logger?.LogDebug($"Executable exists: {File.Exists(executablePath)}");

                string exeDirForSafeCheck = Path.GetDirectoryName(executablePath);
                if (!PathValidationHelper.IsSafeFilePath(executablePath, baseGameFolder, exeDirForSafeCheck))
                {
                    _logger?.LogError($"Unsafe executable path detected: {executablePath}");
                    return ValidationResult.Failure("Invalid executable path detected. Security validation failed.");
                }

                _logger?.LogDebug($"Launch arguments: {(string.IsNullOrEmpty(launchArguments) ? "(none)" : launchArguments)}");

                if (!PathValidationHelper.IsSafeFilePath(workingDirectory, baseGameFolder))
                {
                    _logger?.LogError($"Unsafe working directory detected: {workingDirectory}");
                    return ValidationResult.Failure("Invalid working directory detected. Security validation failed.");
                }

                string processFileName = executablePath;
                string processWorkingDirectory = workingDirectory;
                string processArguments = launchArguments;
                if (game.LaunchMode == GoldbergLaunchMode.ColdClient)
                {
                    bool coldUseX64 = true;
                    TryResolveLaunchUseX64(game, executablePath, out coldUseX64);
                    if (!TryPrepareColdClientLaunch(
                            game,
                            coldUseX64,
                            executablePath,
                            workingDirectory,
                            launchArguments,
                            out processFileName,
                            out processWorkingDirectory,
                            out processArguments,
                            out string coldClientError))
                    {
                        return ValidationResult.Failure(coldClientError);
                    }
                }

                var startInfo = new ProcessStartInfo
                {
                    FileName = processFileName,
                    WorkingDirectory = processWorkingDirectory,
                    Arguments = processArguments,
                    UseShellExecute = false,
                    CreateNoWindow = false
                };
                startInfo.EnvironmentVariables["SteamAppId"] = game.AppId.ToString();
                _logger?.LogDebug($"Starting process: {startInfo.FileName}, WD: {startInfo.WorkingDirectory}, Args: {startInfo.Arguments}");

                Process process;
                bool started = TryStartProcess(startInfo, out process, out string startError);

                if (!started || process == null)
                {
                    _logger?.LogError(
                        $"Process.Start failed: AppId={game.AppId}, name={game.AppName}, mode={game.LaunchMode}, exe={executablePath}, wd={workingDirectory}: {startError ?? "no process returned"}");
                    // LaunchGame finally restores deploy/registry when launchHandedOffToSession stays false.
                    return ValidationResult.Failure(
                        string.IsNullOrEmpty(startError)
                            ? "Failed to start game process."
                            : "Failed to start game process: " + startError);
                }

                if (!TryGetProcessId(process, out int processId))
                {
                    _logger?.LogWarning(
                        "Game process exited before launch setup could read its process ID; running immediate session cleanup.");
                    try
                    {
                        process.Dispose();
                    }
                    catch
                    {
                    }

                    RunImmediateLaunchSessionCleanup(
                        game.AppId,
                        0,
                        win32DeployState,
                        configureActiveProcessRegistry,
                        branchRestoreOnExit,
                        stubExeRestore);
                    // Success + cleaned: LaunchGame treats this as handed off and skips failure finally.
                    return ValidationResult.Success();
                }

                if (configureActiveProcessRegistry)
                {
                    SetActiveProcessPid(processId);
                    MarkActiveProcessRegistryForProcess(processId);
                }

                AttachSourceModRestoreToProcess(processId);
                RememberStubExeRestoreForProcess(processId, stubExeRestore);

                if (branchRestoreOnExit != null)
                {
                    lock (_branchRestoreLock)
                        _branchRestoreByProcessId[processId] = branchRestoreOnExit;
                }

                if (win32DeployState != null && win32DeployState.Sites != null && win32DeployState.Sites.Count > 0)
                {
                    lock (_deployLock)
                        _win32DeploymentByProcessId[processId] = win32DeployState;
                }

                ulong appId = game.AppId;
                lock (_launchedProcesses)
                {
                    if (_launchedProcesses.TryGetValue(appId, out Process oldProcess))
                        SupersedeTrackedGameProcess(appId, oldProcess);
                    _launchedProcesses[appId] = process;
                }

                if (trackCleanupSession && game.AppId != 0)
                {
                    // SteamClient: Valve steam_api stays in the game folder and can re-read ActiveProcess after load.
                    bool deferRegistryRestoreUntilExit =
                        configureActiveProcessRegistry
                        && game.LaunchMode == GoldbergLaunchMode.SteamClient;
                    PersistedLaunchSession persisted = BuildPersistedLaunchSession(
                        game.AppId,
                        processId,
                        win32DeployState,
                        configureActiveProcessRegistry,
                        branchRestoreOnExit,
                        stubExeRestore,
                        deferRegistryRestoreUntilExit);
                    persisted.GameProcessStartTimeUtcTicks = LaunchSessionCleanupService.TryGetProcessStartTimeUtcTicks(process);
                    string manifestPath = _launchSessionCleanup.WriteSession(persisted);
                    if (!string.IsNullOrEmpty(manifestPath))
                    {
                        int deployFiles = CountDeployFiles(persisted.DeploySites);
                        _logger?.LogDebug(
                            $"Launch session manifest for AppId {game.AppId} (PID {processId}): {manifestPath}; "
                            + $"generation={persisted.SessionGeneration}, beside-exe files={deployFiles}, "
                            + $"library={persisted.GameLibraryFolder}, load_dlls={persisted.LoadDllsFolder}.");

                        lock (_manifestPathLock)
                            _manifestPathByAppId[game.AppId] = manifestPath;

                        if (_launchSessionCleanup.SpawnDetachedWatcher(manifestPath))
                        {
                            lock (_watcherActiveLock)
                                _watcherActiveAppIds.Add(game.AppId);
                        }
                        else
                        {
                            _logger?.LogWarning(
                                $"Launch cleanup watcher did not start for AppId {game.AppId}; cleanup will run when the game exits in-process.");

                            if (LaunchSessionCleanupService.SessionNeedsRegistryRestore(persisted))
                            {
                                ScheduleRegistryRestoreAfterLoadWindow(
                                    game.AppId,
                                    persisted.SessionGeneration,
                                    manifestPath,
                                    processId);
                            }
                        }
                    }
                }

                process.EnableRaisingEvents = true;
                process.Exited += Process_Exited;
                if (process.HasExited)
                    Process_Exited(process, EventArgs.Empty);

                _logger?.LogMessage($"Launch OK: {game.AppName} (AppId {game.AppId}, PID {processId})");
                return ValidationResult.Success();
            }
            catch (Exception ex)
            {
                // LaunchGame finally restores deploy/registry when launchHandedOffToSession stays false.
                _logger?.LogError(
                    $"Failed to launch process: AppId={game?.AppId}, name={game?.AppName}, mode={game?.LaunchMode}",
                    ex);
                return ValidationResult.Failure($"Failed to launch process: {ex.Message}");
            }
        }

        private void SupersedeTrackedGameProcess(ulong appId, Process oldProcess)
        {
            if (oldProcess == null)
                return;

            int oldProcessId;
            try
            {
                oldProcessId = oldProcess.Id;
            }
            catch
            {
                ReleaseReplacedGameProcess(oldProcess);
                return;
            }

            SupersededLaunchCleanup superseded = TryCaptureSupersededLaunchCleanup(appId, oldProcessId);
            bool alreadyExited;
            try
            {
                alreadyExited = oldProcess.HasExited;
            }
            catch
            {
                alreadyExited = true;
            }

            ReleaseReplacedGameProcess(oldProcess);

            if (superseded == null)
                return;

            if (alreadyExited)
            {
                RunSupersededLaunchCleanupOnProcessExit(oldProcessId, superseded);
                return;
            }

            lock (_supersededCleanupLock)
                _supersededCleanupByProcessId[oldProcessId] = superseded;
        }

        private SupersededLaunchCleanup TryCaptureSupersededLaunchCleanup(ulong appId, int oldProcessId)
        {
            if (appId == 0 || oldProcessId <= 0)
                return null;

            Win32DllDeploymentState deployState = null;
            lock (_deployLock)
            {
                if (_win32DeploymentByProcessId.TryGetValue(oldProcessId, out deployState))
                    _win32DeploymentByProcessId.Remove(oldProcessId);
            }

            BranchRestoreInfo branchRestore = null;
            lock (_branchRestoreLock)
            {
                if (_branchRestoreByProcessId.TryGetValue(oldProcessId, out branchRestore))
                    _branchRestoreByProcessId.Remove(oldProcessId);
            }

            bool restoreActiveProcessRegistry;
            lock (_activeProcessRegistryLock)
                restoreActiveProcessRegistry = _processIdsWithActiveProcessRegistry.Remove(oldProcessId);

            PersistedSourceModRestore sourceModRestore = TryGetPersistedSourceModRestore(oldProcessId);
            lock (_sourceModRestoreLock)
            {
                _sourceModRestoreByProcessId.Remove(oldProcessId);
                if (oldProcessId != 0)
                    _sourceModRestoreByProcessId.Remove(0);
            }

            PersistedStubExeRestore stubExeRestore = TryTakeStubExeRestoreForProcess(oldProcessId);

            if (deployState == null
                && branchRestore == null
                && !restoreActiveProcessRegistry
                && sourceModRestore == null
                && stubExeRestore == null)
            {
                return null;
            }

            return new SupersededLaunchCleanup
            {
                AppId = appId,
                DeployState = deployState,
                BranchRestore = branchRestore,
                RestoreActiveProcessRegistry = restoreActiveProcessRegistry,
                SourceModRestore = sourceModRestore,
                StubExeRestore = stubExeRestore,
            };
        }

        private void RunSupersededLaunchCleanupOnProcessExit(int supersededProcessId, SupersededLaunchCleanup superseded)
        {
            if (superseded == null || superseded.AppId == 0)
                return;

            if (IsGameSessionActive(superseded.AppId))
            {
                _logger?.LogDebug(
                    $"Superseded game process {supersededProcessId} (AppId {superseded.AppId}) exited; "
                    + "a newer launch session is still active, skipping deploy cleanup for the replaced process.");
                return;
            }

            bool restoreActiveProcessRegistry = superseded.RestoreActiveProcessRegistry;
            lock (_activeProcessRegistryLock)
            {
                if (_processIdsWithActiveProcessRegistry.Count > 0)
                    restoreActiveProcessRegistry = false;
            }

            PersistedLaunchSession session = BuildPersistedLaunchSession(
                superseded.AppId,
                supersededProcessId,
                superseded.DeployState,
                restoreActiveProcessRegistry,
                superseded.BranchRestore,
                superseded.StubExeRestore);
            if (superseded.SourceModRestore != null)
                session.SourceModRestore = superseded.SourceModRestore;

            _logger?.LogDebug(
                $"Cleaning superseded launch session for AppId {superseded.AppId} (replaced process PID {supersededProcessId}).");

            _launchSessionCleanup.TryExecuteCleanupWithPendingRetries(
                null,
                session,
                ApplicationConstants.LaunchCleanupPendingRetryMaxAttemptsInline,
                ApplicationConstants.LaunchCleanupPendingRetryDelayMs);
        }

        private void ReleaseReplacedGameProcess(Process process)
        {
            if (process == null)
                return;

            try
            {
                process.Exited -= Process_Exited;
                if (process.HasExited)
                {
                    process.Dispose();
                    return;
                }

                process.EnableRaisingEvents = true;
                process.Exited += ReplacedProcess_Exited;
            }
            catch
            {
            }
        }

        private void ReplacedProcess_Exited(object sender, EventArgs e)
        {
            if (!(sender is Process process))
                return;

            int processId;
            try
            {
                processId = process.Id;
            }
            catch
            {
                return;
            }

            SupersededLaunchCleanup superseded = null;
            lock (_supersededCleanupLock)
            {
                if (_supersededCleanupByProcessId.TryGetValue(processId, out superseded))
                    _supersededCleanupByProcessId.Remove(processId);
            }

            try
            {
                process.Exited -= ReplacedProcess_Exited;
                process.Dispose();
            }
            catch
            {
            }

            if (superseded != null)
                RunSupersededLaunchCleanupOnProcessExit(processId, superseded);
        }

        private void Process_Exited(object sender, EventArgs e)
        {
            try
            {
                if (!(sender is Process process))
                    return;

                ulong appId = 0;
                lock (_launchedProcesses)
                {
                    foreach (var kvp in _launchedProcesses)
                    {
                        if (kvp.Value == process)
                        {
                            appId = kvp.Key;
                            _launchedProcesses.Remove(kvp.Key);
                            break;
                        }
                    }
                }

                if (appId == 0)
                    return;

                if (IsWatcherResponsibleForCleanup(appId))
                {
                    // Watcher owns beside-exe / load_dlls / stub-exe restore. Still restore Steam registry here so a
                    // dead or delayed watcher cannot leave ActiveProcess pointing at Goldberg after a failed launch.
                    bool restoreActiveProcessRegistry;
                    lock (_activeProcessRegistryLock)
                        restoreActiveProcessRegistry = _processIdsWithActiveProcessRegistry.Remove(process.Id);
                    if (restoreActiveProcessRegistry)
                        RestoreActiveProcessRegistryToSteamInstall();
                    RestoreSourceModInstallPathForProcess(process.Id);

                    ReleaseLaunchSessionTracking(process.Id);
                    lock (_watcherActiveLock)
                        _watcherActiveAppIds.Remove(appId);
                    _logger?.LogDebug(
                        $"Game exited (AppId {appId}); restored Steam registry in-process; detached watcher will restore deploy files.");
                }
                else
                {
                    BranchRestoreInfo branchRestore = null;
                    lock (_branchRestoreLock)
                    {
                        if (_branchRestoreByProcessId.TryGetValue(process.Id, out branchRestore))
                            _branchRestoreByProcessId.Remove(process.Id);
                    }

                    Win32DllDeploymentState deployState = null;
                    lock (_deployLock)
                    {
                        if (_win32DeploymentByProcessId.TryGetValue(process.Id, out deployState))
                            _win32DeploymentByProcessId.Remove(process.Id);
                    }

                    bool restoreActiveProcessRegistry;
                    lock (_activeProcessRegistryLock)
                        restoreActiveProcessRegistry = _processIdsWithActiveProcessRegistry.Remove(process.Id);

                    PersistedStubExeRestore stubExeRestore = TryTakeStubExeRestoreForProcess(process.Id);

                    CompleteLaunchSessionCleanup(
                        appId,
                        process.Id,
                        deployState,
                        restoreActiveProcessRegistry,
                        branchRestore,
                        stubExeRestore);
                }

                process.Exited -= Process_Exited;
                process.Dispose();

                if (!IsGameSessionActive(appId))
                    ClearLastLaunchOptionHint(appId);
            }
            catch (Exception ex)
            {
                _logger?.LogError($"Error during game cleanup: {ex.Message}", ex);
            }
        }

        private void RememberLastLaunchOptionHint(ulong appId, LaunchOption launchOption)
        {
            if (appId == 0)
                return;

            LanLaunchOptionHint hint = LanLaunchOptionHint.FromLaunchOption(launchOption);
            lock (_lastLaunchOptionHintLock)
                _lastLaunchOptionHintByAppId[appId] = hint;
        }

        private void ClearLastLaunchOptionHint(ulong appId)
        {
            if (appId == 0)
                return;

            lock (_lastLaunchOptionHintLock)
                _lastLaunchOptionHintByAppId.Remove(appId);
        }

        private static LanLaunchOptionHint CloneLaunchOptionHint(LanLaunchOptionHint source)
        {
            if (source == null)
                return null;

            return new LanLaunchOptionHint
            {
                PreferLibraryPath = source.PreferLibraryPath,
                Description = source.Description ?? string.Empty,
                Executable = source.Executable ?? string.Empty,
                Type = source.Type ?? string.Empty,
                OsArch = source.OsArch ?? string.Empty,
                BetaKey = source.BetaKey ?? string.Empty
            };
        }

        private string ResolveLaunchExecutablePath(GameConfig game, LaunchOption launchOption)
        {
            try
            {
                return ResolveLaunchCommand(game, launchOption, logResolution: false, out _)?.ExecutablePath;
            }
            catch
            {
                return null;
            }
        }

        private const int ErrorElevationRequired = 740;

        private static bool TryStartProcess(ProcessStartInfo startInfo, out Process process, out string error)
        {
            process = null;
            error = null;
            try
            {
                process = Process.Start(startInfo);
                return process != null;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorElevationRequired)
            {
                error = "the game requires administrator rights. Run SmartGoldbergEmu as administrator and try again.";
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static bool TryGetProcessId(Process process, out int processId)
        {
            processId = 0;
            if (process == null)
                return false;

            try
            {
                processId = process.Id;
                return processId > 0;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
            catch
            {
                return false;
            }
        }

        public void RestoreSteamClientRegistryForApplicationLifecycle()
        {
            try
            {
                if (_launchSessionCleanup.HasAnyLiveLaunchSession())
                {
                    _logger?.LogDebug(
                        "Skipping Steam registry lifecycle restore while a launch session manifest has a live game PID.");
                    return;
                }

                RestoreAllSourceModInstallPaths();
                lock (_activeProcessRegistryLock)
                    _processIdsWithActiveProcessRegistry.Clear();
                RestoreActiveProcessRegistryToSteamInstall();
            }
            catch (Exception ex)
            {
                _logger?.LogError($"Steam client registry lifecycle restore failed: {ex.Message}", ex);
            }
        }

        public bool TryResolvePrimaryExecutable(GameConfig game, out string fullExecutablePath)
        {
            return GameFolderPathHelper.TryResolvePrimaryExecutable(game, out fullExecutablePath);
        }

        public ResolvedLaunchCommand GetResolvedLaunchCommand(GameConfig game, LaunchOption launchOption)
        {
            return ResolveLaunchCommand(game, launchOption, logResolution: false, out _);
        }
    }
}
