using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime;
using System.Threading;
using System.Threading.Tasks;
using SmartGoldbergEmu.Abstractions;
using SmartGoldbergEmu.Constants;
using SmartGoldbergEmu.Helpers;
using SmartGoldbergEmu.Models;
using SmartGoldbergEmu.StubKit;

namespace SmartGoldbergEmu.Services
{
    public sealed class StubKitService
    {
        private static readonly object DetectCacheLock = new object();
        private static readonly Dictionary<string, DetectCacheEntry> DetectCache =
            new Dictionary<string, DetectCacheEntry>(StringComparer.OrdinalIgnoreCase);
        private const int DetectCacheMaxEntries = 64;

        private sealed class DetectCacheEntry
        {
            public long LastWriteUtcTicks;
            public DetectResult Result;
        }

        // Reads only the PE prefix StubClassifier needs (not the whole executable). Cached per path+mtime.
        public static DetectResult DetectExecutable(string executablePath)
        {
            if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
            {
                return new DetectResult
                {
                    Variant = StubVariant.None,
                    Name = "none",
                    CanRemove = false
                };
            }

            string fullPath;
            long writeTicks;
            try
            {
                fullPath = Path.GetFullPath(executablePath.Trim());
                writeTicks = File.GetLastWriteTimeUtc(fullPath).Ticks;
            }
            catch
            {
                return SteamStub.DetectFile(executablePath);
            }

            lock (DetectCacheLock)
            {
                DetectCacheEntry cached;
                if (DetectCache.TryGetValue(fullPath, out cached) &&
                    cached != null &&
                    cached.Result != null &&
                    cached.LastWriteUtcTicks == writeTicks)
                {
                    return cached.Result;
                }
            }

            DetectResult detect = SteamStub.DetectFile(fullPath);

            lock (DetectCacheLock)
            {
                if (DetectCache.Count >= DetectCacheMaxEntries)
                    DetectCache.Clear();

                DetectCache[fullPath] = new DetectCacheEntry
                {
                    LastWriteUtcTicks = writeTicks,
                    Result = detect
                };
            }

            return detect;
        }

        // Steam launch entries may name a thin launcher while SteamStub sits on a nested binary (UE *-Win64-Shipping.exe).
        public static bool TryResolveSteamStubPatchTarget(string launchExecutablePath, out string stubPatchTargetPath)
        {
            stubPatchTargetPath = null;
            if (string.IsNullOrWhiteSpace(launchExecutablePath) || !File.Exists(launchExecutablePath))
                return false;

            if (DetectLooksLikeRemovableSteamStub(launchExecutablePath))
            {
                stubPatchTargetPath = Path.GetFullPath(launchExecutablePath.Trim());
                return true;
            }

            string gameRoot;
            try
            {
                gameRoot = Path.GetDirectoryName(Path.GetFullPath(launchExecutablePath.Trim()));
            }
            catch
            {
                return false;
            }

            if (string.IsNullOrEmpty(gameRoot) || !Directory.Exists(gameRoot))
                return false;

            try
            {
                foreach (string candidate in Directory.EnumerateFiles(
                             gameRoot,
                             "*-Win64-Shipping.exe",
                             SearchOption.AllDirectories))
                {
                    if (!PathValidationHelper.IsSafeFilePath(candidate))
                        continue;
                    string full = Path.GetFullPath(candidate);
                    if (!DetectLooksLikeRemovableSteamStub(full))
                        continue;

                    stubPatchTargetPath = full;
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        internal static bool DetectLooksLikeRemovableSteamStub(string executablePath)
        {
            DetectResult detect = DetectExecutable(executablePath);
            if (detect == null || !detect.CanRemove || string.IsNullOrEmpty(detect.Name))
                return false;

            return detect.Name.IndexOf("SteamStub", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static void InvalidateDetectCache(string executablePath)
        {
            if (string.IsNullOrWhiteSpace(executablePath))
                return;

            try
            {
                string fullPath = Path.GetFullPath(executablePath.Trim());
                lock (DetectCacheLock)
                {
                    DetectCache.Remove(fullPath);
                }
            }
            catch
            {
            }
        }

        // True when a game_o.exe backup exists beside this executable.
        public static bool HasOriginalBackup(string executablePath)
        {
            if (string.IsNullOrWhiteSpace(executablePath))
                return false;

            string backupPath = PathConstants.BuildStubOriginalBackupPath(executablePath);
            return !string.IsNullOrEmpty(backupPath) && File.Exists(backupPath);
        }

        public async Task<StubKitApplyResult> RestoreAsync(
            string gameExecutablePath,
            ILogService log,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(gameExecutablePath) || !File.Exists(gameExecutablePath))
            {
                return new StubKitApplyResult
                {
                    Outcome = StubKitApplyOutcome.ExecutablePathInvalid,
                    LogDetail = "Executable path is missing or the file does not exist."
                };
            }

            string executablePath;
            try
            {
                executablePath = Path.GetFullPath(gameExecutablePath.Trim());
            }
            catch (Exception ex)
            {
                log?.LogError("StubKit restore: invalid executable path.", ex);
                return new StubKitApplyResult
                {
                    Outcome = StubKitApplyOutcome.ExecutablePathInvalid,
                    LogDetail = ex.Message
                };
            }

            if (!PathValidationHelper.IsSafeFilePath(executablePath))
            {
                return new StubKitApplyResult
                {
                    Outcome = StubKitApplyOutcome.ExecutablePathInvalid,
                    LogDetail = "Executable path failed safety validation."
                };
            }

            string backupPath = PathConstants.BuildStubOriginalBackupPath(executablePath);
            if (string.IsNullOrEmpty(backupPath) || !File.Exists(backupPath))
            {
                return new StubKitApplyResult
                {
                    Outcome = StubKitApplyOutcome.BackupMissing,
                    LogDetail = "Original backup not found: " + backupPath
                };
            }

            log?.LogMessage("StubKit: restoring original from " + backupPath);

            try
            {
                await Task.Run(() => RestoreExecutableFromBackup(executablePath, backupPath, log), cancellationToken)
                    .ConfigureAwait(false);

                log?.LogMessage("StubKit: restored " + executablePath + " from " + backupPath);
                InvalidateDetectCache(executablePath);
                ReleaseLargeObjectHeapAfterStubKit();
                return new StubKitApplyResult
                {
                    Outcome = StubKitApplyOutcome.Restored,
                    LogDetail = backupPath
                };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                log?.LogError("StubKit: restore failed.", ex);
                ReleaseLargeObjectHeapAfterStubKit();
                return new StubKitApplyResult
                {
                    Outcome = StubKitApplyOutcome.RestoreFailed,
                    LogDetail = ex.Message
                };
            }
        }

        public async Task<StubKitApplyResult> ApplyAsync(
            string gameExecutablePath,
            ILogService log,
            CancellationToken cancellationToken = default)
        {
            return await ApplyCoreAsync(gameExecutablePath, log, forLaunchSession: false, cancellationToken)
                .ConfigureAwait(false);
        }

        // Session unpack for launch: refuses to overwrite an existing *_o.exe backup.
        public StubKitApplyResult ApplyForLaunchSession(string gameExecutablePath, ILogService log)
        {
            return ApplyCoreAsync(gameExecutablePath, log, forLaunchSession: true, CancellationToken.None)
                .ConfigureAwait(false)
                .GetAwaiter()
                .GetResult();
        }

        private async Task<StubKitApplyResult> ApplyCoreAsync(
            string gameExecutablePath,
            ILogService log,
            bool forLaunchSession,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(gameExecutablePath) || !File.Exists(gameExecutablePath))
            {
                return new StubKitApplyResult
                {
                    Outcome = StubKitApplyOutcome.ExecutablePathInvalid,
                    LogDetail = "Executable path is missing or the file does not exist."
                };
            }

            string executablePath;
            try
            {
                executablePath = Path.GetFullPath(gameExecutablePath.Trim());
            }
            catch (Exception ex)
            {
                log?.LogError("StubKit: invalid executable path.", ex);
                return new StubKitApplyResult
                {
                    Outcome = StubKitApplyOutcome.ExecutablePathInvalid,
                    LogDetail = ex.Message
                };
            }

            if (!PathValidationHelper.IsSafeFilePath(executablePath))
            {
                return new StubKitApplyResult
                {
                    Outcome = StubKitApplyOutcome.ExecutablePathInvalid,
                    LogDetail = "Executable path failed safety validation."
                };
            }

            string backupPath = PathConstants.BuildStubOriginalBackupPath(executablePath);
            if (forLaunchSession && !string.IsNullOrEmpty(backupPath) && File.Exists(backupPath))
            {
                return new StubKitApplyResult
                {
                    Outcome = StubKitApplyOutcome.ExistingBackupConflict,
                    LogDetail = backupPath
                };
            }

            log?.LogMessage("StubKit: unpacking " + executablePath);

            try
            {
                // Keep the full PE buffer inside this worker; returning it to the async state machine
                // keeps multi-MB LOH arrays alive after patch/restore.
                StubKitApplyResult result = await Task.Run(
                        () => ApplyOnBackground(executablePath, backupPath, log, forLaunchSession),
                        cancellationToken)
                    .ConfigureAwait(false);

                InvalidateDetectCache(executablePath);
                ReleaseLargeObjectHeapAfterStubKit();
                return result;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                log?.LogError("StubKit: run failed.", ex);
                ReleaseLargeObjectHeapAfterStubKit();
                return new StubKitApplyResult
                {
                    Outcome = StubKitApplyOutcome.Unexpected,
                    LogDetail = ex.Message
                };
            }
        }

        private static StubKitApplyResult ApplyOnBackground(
            string executablePath,
            string backupPath,
            ILogService log,
            bool forLaunchSession)
        {
            byte[] peBytes = null;
            byte[] unpacked = null;
            try
            {
                peBytes = File.ReadAllBytes(executablePath);

                StubUnpackInfo info;
                bool success = SteamStub.TryUnpack(
                    peBytes,
                    UnpackOptions.Default,
                    mutateInPlace: true,
                    out unpacked,
                    out info);

                // In-place unpack aliases peBytes; drop the extra root before writing/failures return.
                peBytes = null;

                if (!success)
                {
                    unpacked = null;
                    StubKitApplyOutcome outcome = StubKitApplyOutcome.UnpackFailed;
                    if (info != null && info.Variant == StubVariant.None)
                        outcome = StubKitApplyOutcome.NoStubFound;
                    else if (info != null &&
                             !string.IsNullOrEmpty(info.ErrorMessage) &&
                             info.ErrorMessage.IndexOf("cannot be removed", StringComparison.OrdinalIgnoreCase) >= 0)
                        outcome = StubKitApplyOutcome.CannotRemove;

                    return new StubKitApplyResult
                    {
                        Outcome = outcome,
                        LogDetail = outcome == StubKitApplyOutcome.UnpackFailed
                            ? (info != null ? info.ErrorMessage : null)
                            : (info != null ? info.VariantName : null)
                    };
                }

                string unpackedPath = executablePath + PathConstants.StubUnpackedExecutableSuffix;
                try
                {
                    ReplaceExecutableWithUnpacked(
                        executablePath,
                        unpacked,
                        unpackedPath,
                        backupPath,
                        log,
                        allowReplaceExistingBackup: !forLaunchSession);
                }
                catch (Exception ex)
                {
                    log?.LogError("StubKit: could not replace executable.", ex);
                    return new StubKitApplyResult
                    {
                        Outcome = StubKitApplyOutcome.FileReplaceFailed,
                        LogDetail = ex.Message
                    };
                }

                log?.LogMessage("StubKit: replaced " + executablePath + " (original: " + backupPath + ")");
                string summary = info != null ? info.Summary : null;
                if (!string.IsNullOrWhiteSpace(summary))
                    log?.LogMessage("StubKit: " + summary);

                return new StubKitApplyResult
                {
                    Outcome = StubKitApplyOutcome.Success,
                    Summary = summary,
                    LogDetail = summary
                };
            }
            finally
            {
                unpacked = null;
                peBytes = null;
            }
        }

        // Full PE images land on the LOH; without a compact, Working Set often stays elevated after refs die.
        private static void ReleaseLargeObjectHeapAfterStubKit()
        {
            try
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true, true);
            }
            catch
            {
            }
        }

        private static void RestoreExecutableFromBackup(string executablePath, string backupPath, ILogService log)
        {
            string tempPath = executablePath + ".restore.tmp";
            if (File.Exists(tempPath))
                File.Delete(tempPath);

            log?.LogMessage("StubKit: moving current executable aside: " + tempPath);
            File.Move(executablePath, tempPath);
            try
            {
                log?.LogMessage("StubKit: moving backup to " + executablePath);
                File.Move(backupPath, executablePath);
            }
            catch
            {
                try
                {
                    if (!File.Exists(executablePath) && File.Exists(tempPath))
                        File.Move(tempPath, executablePath);
                }
                catch (Exception rollbackEx)
                {
                    log?.LogError("StubKit: failed to put current executable back after restore error.", rollbackEx);
                }

                throw;
            }

            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch (Exception ex)
            {
                log?.LogWarning("StubKit: restored executable but could not delete temporary file: " + tempPath + " (" + ex.Message + ")");
            }
        }

        private static void ReplaceExecutableWithUnpacked(
            string executablePath,
            byte[] unpackedBytes,
            string unpackedPath,
            string backupPath,
            ILogService log,
            bool allowReplaceExistingBackup = true)
        {
            if (File.Exists(unpackedPath))
                File.Delete(unpackedPath);

            File.WriteAllBytes(unpackedPath, unpackedBytes);

            if (File.Exists(backupPath))
            {
                if (!allowReplaceExistingBackup)
                {
                    try
                    {
                        if (File.Exists(unpackedPath))
                            File.Delete(unpackedPath);
                    }
                    catch
                    {
                    }

                    throw new InvalidOperationException(
                        "SteamStub original backup already exists: " + backupPath);
                }

                log?.LogMessage("StubKit: removing existing original backup: " + backupPath);
                File.Delete(backupPath);
            }

            log?.LogMessage("StubKit: moving original to " + backupPath);
            File.Move(executablePath, backupPath);
            try
            {
                log?.LogMessage("StubKit: moving unpacked to " + executablePath);
                File.Move(unpackedPath, executablePath);
            }
            catch
            {
                try
                {
                    if (!File.Exists(executablePath) && File.Exists(backupPath))
                        File.Move(backupPath, executablePath);
                }
                catch (Exception rollbackEx)
                {
                    log?.LogError("StubKit: failed to restore original executable after swap error.", rollbackEx);
                }

                throw;
            }
        }
    }
}
