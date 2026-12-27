using System;
using System.IO;
using Microsoft.Win32;
using SmartGoldbergEmu.Constants;
using SmartGoldbergEmu.Helpers;
using SmartGoldbergEmu.Models;
using SmartGoldbergEmu.Tests.TestSupport;
using Xunit;

namespace SmartGoldbergEmu.Tests.Services
{
    [Collection("GameLaunch")]
    public sealed class GameLaunchServiceDeployCleanupTests
    {
        [Fact]
        public void LaunchGame_steam_dll_mode_restores_original_steam_dll_after_exit()
        {
            using (var harness = new LaunchDeployTestHarness())
            {
                string gameFolder = TestFileHelper.CreateTempDirectory("sge-game-steamdll-");
                try
                {
                    harness.CreateGameInstall(gameFolder, out string executablePath);
                    string steamDllPath = Path.Combine(gameFolder, PathConstants.GoldbergSteamDllFileName);
                    string backupPath = steamDllPath + PathConstants.SteamApiBackupSidecarExtension;
                    harness.WriteMarkerFile(steamDllPath, LaunchDeployTestHarness.OriginalFileMarker);
                    harness.StageGoldbergSteamDll();

                    string goldbergSource = PathConstants.CombineGoldbergSteamDllPath();
                    Assert.True(File.Exists(goldbergSource));
                    Assert.Equal(LaunchDeployTestHarness.GoldbergFileMarker, harness.ReadMarkerFile(goldbergSource));

                    var game = harness.CreateGameConfig(
                        LaunchDeployTestHarness.DefaultTestAppId,
                        gameFolder,
                        executablePath,
                        GoldbergLaunchMode.SteamDllBesideExe);

                    var result = harness.LaunchService.LaunchGame(game, useEmulator: true);
                    Assert.True(result.IsValid, result.ErrorMessage);

                    bool restored = LaunchDeployTestHarness.WaitUntil(
                        () => File.Exists(steamDllPath)
                            && !File.Exists(backupPath)
                            && harness.ReadMarkerFile(steamDllPath) == LaunchDeployTestHarness.OriginalFileMarker,
                        timeoutMs: 25000);

                    Assert.True(restored, "Expected Steam.dll to be restored from .sge backup after the game process exited.");
                }
                finally
                {
                    try { Directory.Delete(gameFolder, recursive: true); } catch { }
                }
            }
        }

        [Fact]
        public void LaunchGame_standard_mode_restores_original_steam_api_after_exit()
        {
            using (var harness = new LaunchDeployTestHarness())
            {
                string gameFolder = TestFileHelper.CreateTempDirectory("sge-game-standard-");
                try
                {
                    harness.CreateGameInstall(gameFolder, out string executablePath);
                    string steamApiPath = Path.Combine(gameFolder, PathConstants.GoldbergStandardSteamApiDll64);
                    string backupPath = steamApiPath + PathConstants.SteamApiBackupSidecarExtension;
                    harness.WriteMarkerFile(steamApiPath, LaunchDeployTestHarness.OriginalFileMarker);
                    harness.StageGoldbergStandardSteamApi(useX64: true);

                    var game = harness.CreateGameConfig(
                        LaunchDeployTestHarness.DefaultTestAppId,
                        gameFolder,
                        executablePath,
                        GoldbergLaunchMode.StandardSteamApi);

                    var result = harness.LaunchService.LaunchGame(game, useEmulator: true);
                    Assert.True(result.IsValid, result.ErrorMessage);

                    bool restored = LaunchDeployTestHarness.WaitUntil(
                        () => File.Exists(steamApiPath)
                            && !File.Exists(backupPath)
                            && harness.ReadMarkerFile(steamApiPath) == LaunchDeployTestHarness.OriginalFileMarker
                            && !File.Exists(Path.Combine(gameFolder, PathConstants.GoldbergSteamClientDll64)),
                        timeoutMs: 25000);

                    Assert.True(restored, "Expected experimental deploy files to be restored or removed after the game process exited.");
                }
                finally
                {
                    try { Directory.Delete(gameFolder, recursive: true); } catch { }
                }
            }
        }

        [Fact]
        public void LaunchGame_standard_mode_keeps_existing_sge_original_over_stale_goldberg_target()
        {
            const byte staleGoldbergMarker = 0xD4;
            using (var harness = new LaunchDeployTestHarness())
            {
                string gameFolder = TestFileHelper.CreateTempDirectory("sge-game-stale-sge-");
                try
                {
                    harness.CreateGameInstall(gameFolder, out string executablePath);
                    string steamApiPath = Path.Combine(gameFolder, PathConstants.GoldbergStandardSteamApiDll64);
                    string backupPath = steamApiPath + PathConstants.SteamApiBackupSidecarExtension;
                    harness.WriteMarkerFile(backupPath, LaunchDeployTestHarness.OriginalFileMarker);
                    harness.WriteMarkerFile(steamApiPath, staleGoldbergMarker);
                    harness.StageGoldbergStandardSteamApi(useX64: true);

                    var game = harness.CreateGameConfig(
                        LaunchDeployTestHarness.DefaultTestAppId,
                        gameFolder,
                        executablePath,
                        GoldbergLaunchMode.StandardSteamApi);

                    var result = harness.LaunchService.LaunchGame(game, useEmulator: true);
                    Assert.True(result.IsValid, result.ErrorMessage);
                    Assert.Equal(LaunchDeployTestHarness.OriginalFileMarker, harness.ReadMarkerFile(backupPath));

                    bool restored = LaunchDeployTestHarness.WaitUntil(
                        () => File.Exists(steamApiPath)
                            && !File.Exists(backupPath)
                            && harness.ReadMarkerFile(steamApiPath) == LaunchDeployTestHarness.OriginalFileMarker,
                        timeoutMs: 25000);

                    Assert.True(restored, "Expected the pre-existing .sge original to be restored, not the stale Goldberg copy.");
                }
                finally
                {
                    try { Directory.Delete(gameFolder, recursive: true); } catch { }
                }
            }
        }

        [Fact]
        public void LaunchGame_steamclient_mode_moves_game_steamclient_aside_and_restores_it()
        {
            using (var harness = new LaunchDeployTestHarness())
            {
                string gameFolder = TestFileHelper.CreateTempDirectory("sge-game-steamclient-stray-");
                try
                {
                    harness.CreateGameInstall(gameFolder, out string executablePath);
                    string steamClientPath = Path.Combine(gameFolder, PathConstants.GoldbergSteamClientDll64);
                    string backupPath = steamClientPath + PathConstants.SteamApiBackupSidecarExtension;
                    harness.WriteMarkerFile(steamClientPath, LaunchDeployTestHarness.OriginalFileMarker);
                    harness.WriteMarkerFile(
                        Path.Combine(gameFolder, PathConstants.GoldbergStandardSteamApiDll64),
                        LaunchDeployTestHarness.OriginalFileMarker);
                    harness.StageSteamClientGoldbergFiles();

                    var game = harness.CreateGameConfig(
                        LaunchDeployTestHarness.DefaultTestAppId,
                        gameFolder,
                        executablePath,
                        GoldbergLaunchMode.SteamClient);

                    var result = harness.LaunchService.LaunchGame(game, useEmulator: true);
                    Assert.True(result.IsValid, result.ErrorMessage);
                    Assert.False(File.Exists(steamClientPath), "Expected bundled steamclient beside exe to be moved aside for ActiveProcess.");
                    Assert.True(File.Exists(backupPath));

                    bool restored = LaunchDeployTestHarness.WaitUntil(
                        () => File.Exists(steamClientPath)
                            && !File.Exists(backupPath)
                            && harness.ReadMarkerFile(steamClientPath) == LaunchDeployTestHarness.OriginalFileMarker,
                        timeoutMs: 25000);

                    Assert.True(restored, "Expected the game's steamclient to be restored after the game process exited.");
                }
                finally
                {
                    try { Directory.Delete(gameFolder, recursive: true); } catch { }
                }
            }
        }

        [Fact]
        public void LaunchGame_steam_dll_mode_moves_game_steamclient_aside_and_restores_it()
        {
            using (var harness = new LaunchDeployTestHarness())
            {
                string gameFolder = TestFileHelper.CreateTempDirectory("sge-game-stray-client-");
                try
                {
                    harness.CreateGameInstall(gameFolder, out string executablePath);
                    string steamClientPath = Path.Combine(gameFolder, PathConstants.GoldbergSteamClientDll64);
                    string backupPath = steamClientPath + PathConstants.SteamApiBackupSidecarExtension;
                    harness.WriteMarkerFile(steamClientPath, LaunchDeployTestHarness.OriginalFileMarker);
                    harness.StageGoldbergSteamDll();

                    var game = harness.CreateGameConfig(
                        LaunchDeployTestHarness.DefaultTestAppId,
                        gameFolder,
                        executablePath,
                        GoldbergLaunchMode.SteamDllBesideExe);

                    var result = harness.LaunchService.LaunchGame(game, useEmulator: true);
                    Assert.True(result.IsValid, result.ErrorMessage);
                    Assert.False(File.Exists(steamClientPath), "Expected the game's steamclient to be moved aside during the session.");
                    Assert.True(File.Exists(backupPath));

                    bool restored = LaunchDeployTestHarness.WaitUntil(
                        () => File.Exists(steamClientPath)
                            && !File.Exists(backupPath)
                            && harness.ReadMarkerFile(steamClientPath) == LaunchDeployTestHarness.OriginalFileMarker,
                        timeoutMs: 25000);

                    Assert.True(restored, "Expected the game's steamclient to be restored after the game process exited.");
                }
                finally
                {
                    try { Directory.Delete(gameFolder, recursive: true); } catch { }
                }
            }
        }

        [Fact]
        public void LaunchGame_standard_mode_restores_game_owned_steam_settings_folder()
        {
            using (var harness = new LaunchDeployTestHarness())
            {
                string gameFolder = TestFileHelper.CreateTempDirectory("sge-game-own-settings-");
                try
                {
                    harness.CreateGameInstall(gameFolder, out string executablePath);
                    string settingsPath = Path.Combine(gameFolder, PathConstants.SteamSettingsFolderName);
                    string settingsBackupPath = settingsPath + PathConstants.SteamApiBackupSidecarExtension;
                    string customFile = Path.Combine(settingsPath, "custom.txt");
                    harness.WriteMarkerFile(customFile, LaunchDeployTestHarness.OriginalFileMarker);
                    harness.WriteMarkerFile(
                        Path.Combine(gameFolder, PathConstants.GoldbergStandardSteamApiDll64),
                        LaunchDeployTestHarness.OriginalFileMarker);
                    harness.StageGoldbergStandardSteamApi(useX64: true);

                    var game = harness.CreateGameConfig(
                        LaunchDeployTestHarness.DefaultTestAppId,
                        gameFolder,
                        executablePath,
                        GoldbergLaunchMode.StandardSteamApi);

                    var result = harness.LaunchService.LaunchGame(game, useEmulator: true);
                    Assert.True(result.IsValid, result.ErrorMessage);
                    Assert.True(File.Exists(Path.Combine(settingsBackupPath, "custom.txt")));

                    bool restored = LaunchDeployTestHarness.WaitUntil(
                        () => File.Exists(customFile)
                            && !DirectoryJunctionHelper.IsDirectoryReparsePoint(settingsPath)
                            && !Directory.Exists(settingsBackupPath),
                        timeoutMs: 25000);

                    Assert.True(restored, "Expected the game's own steam_settings folder to be restored after the game process exited.");
                    Assert.Equal(LaunchDeployTestHarness.OriginalFileMarker, harness.ReadMarkerFile(customFile));
                }
                finally
                {
                    try { Directory.Delete(gameFolder, recursive: true); } catch { }
                }
            }
        }

        [Fact]
        public void LaunchGame_standard_mode_succeeds_when_process_exits_immediately()
        {
            using (var harness = new LaunchDeployTestHarness())
            {
                string gameFolder = TestFileHelper.CreateTempDirectory("sge-game-fast-exit-");
                try
                {
                    harness.CreateGameInstall(gameFolder, out string executablePath);
                    harness.StageGoldbergStandardSteamApi(useX64: true);

                    var game = harness.CreateGameConfig(
                        LaunchDeployTestHarness.DefaultTestAppId,
                        gameFolder,
                        executablePath,
                        GoldbergLaunchMode.StandardSteamApi,
                        parameters: "/c exit");

                    var result = harness.LaunchService.LaunchGame(game, useEmulator: true);
                    Assert.True(result.IsValid, result.ErrorMessage);

                    string steamApiPath = Path.Combine(gameFolder, PathConstants.GoldbergStandardSteamApiDll64);
                    string steamClientPath = Path.Combine(gameFolder, PathConstants.GoldbergSteamClientDll64);
                    bool cleaned = LaunchDeployTestHarness.WaitUntil(
                        () => !File.Exists(steamApiPath) && !File.Exists(steamClientPath),
                        timeoutMs: 15000);

                    Assert.True(cleaned, "Expected immediate-exit launch to clean experimental deploy files.");
                }
                finally
                {
                    try { Directory.Delete(gameFolder, recursive: true); } catch { }
                }
            }
        }

        [Fact]
        public void LaunchGame_steam_dll_mode_skips_sourcemod_and_does_not_deploy_steam_api()
        {
            using (var harness = new LaunchDeployTestHarness())
            {
                string gameFolder = TestFileHelper.CreateTempDirectory("sge-game-steamdll-sourcemod-");
                try
                {
                    harness.CreateGameInstall(gameFolder, out string executablePath);
                    harness.StageGoldbergSteamDll();

                    string previousSourceMod = ReadSourceModInstallPath();
                    string exeDirectoryFull = Path.GetFullPath(gameFolder);

                    var game = harness.CreateGameConfig(
                        LaunchDeployTestHarness.DefaultTestAppId,
                        gameFolder,
                        executablePath,
                        GoldbergLaunchMode.SteamDllBesideExe,
                        parameters: "/c ping 127.0.0.1 -n 4 > nul");

                    var result = harness.LaunchService.LaunchGame(game, useEmulator: true);
                    Assert.True(result.IsValid, result.ErrorMessage);

                    string currentSourceMod = ReadSourceModInstallPath();
                    Assert.NotEqual(
                        exeDirectoryFull,
                        currentSourceMod ?? string.Empty,
                        StringComparer.OrdinalIgnoreCase);
                    if (previousSourceMod != null)
                        Assert.Equal(previousSourceMod, currentSourceMod);

                    Assert.False(
                        File.Exists(Path.Combine(gameFolder, PathConstants.GoldbergStandardSteamApiDll64))
                        || File.Exists(Path.Combine(gameFolder, PathConstants.GoldbergStandardSteamApiDll32)),
                        "Steam.dll mode must not deploy experimental steam_api.");

                    bool exited = LaunchDeployTestHarness.WaitUntil(
                        () => !harness.LaunchService.IsGameRunning(game.AppId, game),
                        timeoutMs: 25000);
                    Assert.True(exited, "Expected game process to exit.");
                }
                finally
                {
                    try { Directory.Delete(gameFolder, recursive: true); } catch { }
                }
            }
        }

        [Fact]
        public void LaunchGame_steamclient_mode_deploys_both_steamclient_arches()
        {
            using (var harness = new LaunchDeployTestHarness())
            {
                string gameFolder = TestFileHelper.CreateTempDirectory("sge-game-steamclient-both-");
                try
                {
                    harness.CreateGameInstall(gameFolder, out string executablePath);
                    harness.StageSteamClientGoldbergFiles();

                    var game = harness.CreateGameConfig(
                        LaunchDeployTestHarness.DefaultTestAppId,
                        gameFolder,
                        executablePath,
                        GoldbergLaunchMode.SteamClient,
                        parameters: "/c ping 127.0.0.1 -n 4 > nul");

                    var result = harness.LaunchService.LaunchGame(game, useEmulator: true);
                    Assert.True(result.IsValid, result.ErrorMessage);

                    string gameLibrary = PathConstants.GetGameFolder(LaunchDeployTestHarness.DefaultTestAppId);
                    Assert.True(File.Exists(Path.Combine(gameLibrary, PathConstants.GoldbergSteamClientDll32)));
                    Assert.True(File.Exists(Path.Combine(gameLibrary, PathConstants.GoldbergSteamClientDll64)));
                    Assert.True(File.Exists(Path.Combine(gameLibrary, PathConstants.GoldbergGameOverlayRendererDll32)));
                    Assert.True(File.Exists(Path.Combine(gameLibrary, PathConstants.GoldbergGameOverlayRendererDll64)));

                    bool cleaned = LaunchDeployTestHarness.WaitUntil(
                        () => !File.Exists(Path.Combine(gameLibrary, PathConstants.GoldbergSteamClientDll64))
                            && !File.Exists(Path.Combine(gameLibrary, PathConstants.GoldbergSteamClientDll32)),
                        timeoutMs: 25000);

                    Assert.True(cleaned, "Expected SteamClient session cleanup to remove steamclient from the game library folder.");
                }
                finally
                {
                    try { Directory.Delete(gameFolder, recursive: true); } catch { }
                }
            }
        }

        [Fact]
        public void LaunchGame_coldclient_mode_writes_loader_ini_and_deploys_steamclient()
        {
            using (var harness = new LaunchDeployTestHarness())
            {
                string gameFolder = TestFileHelper.CreateTempDirectory("sge-game-coldclient-");
                try
                {
                    harness.CreateGameInstall(gameFolder, out string executablePath);
                    harness.StageSteamClientGoldbergFiles();
                    harness.StageColdClientLoaderStubs();

                    var game = harness.CreateGameConfig(
                        LaunchDeployTestHarness.DefaultTestAppId,
                        gameFolder,
                        executablePath,
                        GoldbergLaunchMode.ColdClient,
                        parameters: "/c ping 127.0.0.1 -n 4 > nul");

                    var result = harness.LaunchService.LaunchGame(game, useEmulator: true);
                    Assert.True(result.IsValid, result.ErrorMessage);

                    string gameLibrary = PathConstants.GetGameFolder(LaunchDeployTestHarness.DefaultTestAppId);
                    Assert.True(File.Exists(Path.Combine(gameLibrary, PathConstants.GoldbergSteamClientDll32)));
                    Assert.True(File.Exists(Path.Combine(gameLibrary, PathConstants.GoldbergSteamClientDll64)));

                    string loader64 = PathConstants.CombineGoldbergColdClientLoaderPath(true);
                    string iniPath = Path.ChangeExtension(loader64, ".ini");
                    Assert.True(File.Exists(iniPath), "Expected stem.ini beside the x64 ColdClient loader.");
                    string iniText = File.ReadAllText(iniPath);
                    Assert.Contains("AppId=" + LaunchDeployTestHarness.DefaultTestAppId, iniText);
                    Assert.Contains("Exe=" + executablePath, iniText);
                    Assert.Contains("SteamClientDll=" + Path.Combine(gameLibrary, PathConstants.GoldbergSteamClientDll32), iniText);
                    Assert.Contains("SteamClient64Dll=" + Path.Combine(gameLibrary, PathConstants.GoldbergSteamClientDll64), iniText);
                    Assert.Contains("ForceInjectSteamClient=1", iniText);
                    // Harness exe is a plain MZ (no SteamStub) — do not inject steamclient_extra_* mem-patch DLLs.
                    Assert.Contains("DllsToInjectFolder=", iniText);
                    Assert.DoesNotContain(
                        "DllsToInjectFolder=" + Path.GetFullPath(PathConstants.GoldbergColdClientExtraDllsDirectory),
                        iniText);
                    foreach (string line in iniText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (line.StartsWith("DllsToInjectFolder=", StringComparison.Ordinal))
                        {
                            Assert.Equal("DllsToInjectFolder=", line);
                            break;
                        }
                    }

                    bool cleaned = LaunchDeployTestHarness.WaitUntil(
                        () => !File.Exists(Path.Combine(gameLibrary, PathConstants.GoldbergSteamClientDll64))
                            && !File.Exists(Path.Combine(gameLibrary, PathConstants.GoldbergSteamClientDll32)),
                        timeoutMs: 25000);

                    Assert.True(cleaned, "Expected ColdClient session cleanup to remove steamclient from the game library folder.");
                }
                finally
                {
                    try { Directory.Delete(gameFolder, recursive: true); } catch { }
                }
            }
        }

        [Fact]
        public void LaunchGame_leaves_durable_load_dlls_folder_after_exit()
        {
            using (var harness = new LaunchDeployTestHarness())
            {
                string gameFolder = TestFileHelper.CreateTempDirectory("sge-game-loaddlls-");
                try
                {
                    harness.CreateGameInstall(gameFolder, out string executablePath);
                    harness.StageGoldbergSteamDll();

                    string loadDllsFolder = PathConstants.CombineGameSteamSettingsLoadDllsDirectory(LaunchDeployTestHarness.DefaultTestAppId);
                    Directory.CreateDirectory(loadDllsFolder);
                    string durableDll = Path.Combine(loadDllsFolder, "plugin_x64.dll");
                    harness.WriteMarkerFile(durableDll, LaunchDeployTestHarness.StagedExtraDllMarker);

                    var game = harness.CreateGameConfig(
                        LaunchDeployTestHarness.DefaultTestAppId,
                        gameFolder,
                        executablePath,
                        GoldbergLaunchMode.SteamDllBesideExe);

                    var result = harness.LaunchService.LaunchGame(game, useEmulator: true);
                    Assert.True(result.IsValid, result.ErrorMessage);

                    bool exited = LaunchDeployTestHarness.WaitUntil(
                        () => !harness.LaunchService.IsGameRunning(game.AppId, game),
                        timeoutMs: 25000);
                    Assert.True(exited, "Expected game process to exit.");
                    Assert.True(Directory.Exists(loadDllsFolder), "Expected durable load_dlls folder to remain after exit.");
                    Assert.True(File.Exists(durableDll));
                    Assert.Equal(LaunchDeployTestHarness.StagedExtraDllMarker, harness.ReadMarkerFile(durableDll));
                }
                finally
                {
                    try { Directory.Delete(gameFolder, recursive: true); } catch { }
                    try
                    {
                        string lib = PathConstants.GetGameFolder(LaunchDeployTestHarness.DefaultTestAppId);
                        if (Directory.Exists(lib))
                            Directory.Delete(lib, recursive: true);
                    }
                    catch { }
                }
            }
        }

        private static string ReadSourceModInstallPath()
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(SteamClientRegistryKeyPaths.CurrentUserSteamClient))
                return key?.GetValue(SteamClientRegistryValueNames.SourceModInstallPath)?.ToString();
        }

        [Fact]
        public void LaunchGame_standard_mode_restores_deploy_when_process_fails_to_start()
        {
            using (var harness = new LaunchDeployTestHarness())
            {
                string gameFolder = TestFileHelper.CreateTempDirectory("sge-game-start-fail-");
                try
                {
                    string executablePath = Path.Combine(gameFolder, "testgame.exe");
                    Directory.CreateDirectory(gameFolder);
                    // Valid path for pre-launch checks, but not a runnable PE image.
                    File.WriteAllBytes(executablePath, new byte[] { 0x00, 0x01, 0x02, 0x03 });

                    string steamApiPath = Path.Combine(gameFolder, PathConstants.GoldbergStandardSteamApiDll64);
                    string backupPath = steamApiPath + PathConstants.SteamApiBackupSidecarExtension;
                    harness.WriteMarkerFile(steamApiPath, LaunchDeployTestHarness.OriginalFileMarker);
                    harness.StageGoldbergStandardSteamApi(useX64: true);

                    string loadDllsFolder = PathConstants.CombineGameSteamSettingsLoadDllsDirectory(
                        LaunchDeployTestHarness.DefaultTestAppId);
                    Directory.CreateDirectory(loadDllsFolder);
                    File.WriteAllBytes(Path.Combine(loadDllsFolder, "plugin_x64.dll"), new[] { LaunchDeployTestHarness.StagedExtraDllMarker });

                    var game = harness.CreateGameConfig(
                        LaunchDeployTestHarness.DefaultTestAppId,
                        gameFolder,
                        executablePath,
                        GoldbergLaunchMode.StandardSteamApi,
                        parameters: string.Empty);

                    var result = harness.LaunchService.LaunchGame(game, useEmulator: true);
                    Assert.False(result.IsValid, "Expected launch to fail for a non-runnable executable.");

                    Assert.True(
                        File.Exists(steamApiPath)
                        && !File.Exists(backupPath)
                        && harness.ReadMarkerFile(steamApiPath) == LaunchDeployTestHarness.OriginalFileMarker,
                        "Expected experimental deploy files to be restored after Process.Start failure.");
                    Assert.False(
                        File.Exists(Path.Combine(gameFolder, PathConstants.GoldbergSteamClientDll64)),
                        "Expected deployed steamclient to be removed after Process.Start failure.");
                    Assert.True(
                        Directory.Exists(loadDllsFolder),
                        "Expected durable load_dlls folder to remain after Process.Start failure.");
                }
                finally
                {
                    try { Directory.Delete(gameFolder, recursive: true); } catch { }
                }
            }
        }
    }
}
