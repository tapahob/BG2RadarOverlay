using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BGOverlay;
using Microsoft.Win32;

namespace WPFFrontend;

internal static class ReleaseUpdater
{
    private const string Repo = "tapahob/BG2RadarOverlay";
    private const string ExeName = "BG Radar Overlay.exe";
    private const string LauncherVariable = "BG2RADAR_UPDATE_LAUNCHER";
    private const string LocalesVariable = "BG2RADAR_CUSTOM_LOCALES";
    private const int ArchiveBufferSize = 64 * 1024;
    private const FileOptions ArchiveOptions = FileOptions.Asynchronous | FileOptions.SequentialScan;
    private static readonly Version Current = typeof(ReleaseUpdater).Assembly.GetName().Version;
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromMinutes(15) };
    internal static string LauncherPath { get; private set; }

    private static string UpdatesFor(string launcher) => Path.Combine(Path.GetDirectoryName(launcher), "Updates");

    private static string InstallationKey(string launcher) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(launcher.ToUpperInvariant())));

    // Keep the approved digest outside the writable portable directory for offline verification.
    private static string ApprovalKey(string launcher) => $@"SOFTWARE\BG2RadarOverlay\Updates\{InstallationKey(launcher)}";

    private static readonly string LegacyCacheRoot =
        Path.Combine(LegacyUpdateCleanup.InstallationDirectory, "Updates");

    private static bool IsInLegacyCache(string exe) =>
        Path.GetFullPath(exe).StartsWith(LegacyCacheRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static string ArchiveName(Version version) => $"BG.Radar.Overlay.{version}.7z";

    internal static bool LaunchPreparedVersion(string[] args)
    {
        try
        {
            var running = NativeInstallation.RunningExe;

            // Releases with the previous updater launch the next version out of Program Files.
            // That first updated launch also migrates the original installation in place.
            if (IsInLegacyCache(running))
            {
                var origin = Environment.GetEnvironmentVariable(LauncherVariable);
                if (string.IsNullOrEmpty(origin) || !Path.IsPathFullyQualified(origin) || !File.Exists(origin) ||
                    IsInLegacyCache(origin) || !NativeInstallation.SamePath(running,
                        Path.Combine(LegacyCacheRoot, InstallationKey(origin), Current.ToString(), ExeName)))
                {
                    System.Windows.MessageBox.Show(
                        "This copy is in Radar's old update cache. Open Radar from the folder where you extracted it.",
                        "BG Radar Overlay");
                    return true;
                }
                LauncherPath = origin;
                var customLocales = Environment.GetEnvironmentVariable(LocalesVariable);
                RadarLocalization.UseCustomLocales(Path.GetDirectoryName(origin), customLocales);
                using (OpenGate(UpdatesFor(origin)))
                {
                    if (ReadVersion(origin) < Current)
                        InstallRelease(Path.GetDirectoryName(running), origin, customLocales);
                }
                return StartLauncher(origin, args);
            }

            LauncherPath = running;
            return ApplyPreparedUpdate(running) && StartLauncher(running, args);
        }
        catch (Exception ex)
        {
            Logger.Init();
            Logger.Error("Could not install the prepared radar update", ex);
            return false;
        }
    }

    private static bool StartLauncher(string launcher, string[] args)
    {
        var start = new ProcessStartInfo(launcher) { WorkingDirectory = Environment.CurrentDirectory };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment.Remove(LauncherVariable);
        start.Environment.Remove(LocalesVariable);
        using var child = Process.Start(start);
        return child != null;
    }

    private static bool ApplyPreparedUpdate(string launcher)
    {
        var updates = UpdatesFor(launcher);
        if (!Directory.Exists(updates)) return false;
        using var gate = OpenGate(updates);
        var installed = ReadVersion(launcher);
        if (installed > Current) return true; // Another launch already replaced this executable.
        using var approvals = Registry.LocalMachine.OpenSubKey(ApprovalKey(launcher));
        if (approvals == null) return false;
        var version = approvals.GetValueNames()
            .Select(name => Version.TryParse(name, out var value) && value.ToString() == name ? value : null)
            .Where(value => value > Current && File.Exists(Path.Combine(updates, ArchiveName(value))))
            .OrderByDescending(value => value)
            .FirstOrDefault();
        if (version == null) return false;

        var archivePath = Path.Combine(updates, ArchiveName(version));
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        foreach (var account in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(account, null), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        var work = new DirectoryInfo(Path.Combine(updates, $"apply-{Guid.NewGuid():N}"));
        work.Create(security);
        try
        {
            // Keep the verified file open without write or delete sharing while tar reads it.
            using (var archive = File.OpenRead(archivePath))
            {
                if (!MatchesDigest(SHA256.HashData(archive), approvals.GetValue(version.ToString()) as string))
                    throw new InvalidDataException("Radar archive failed its integrity check.");
                ExtractRelease(archivePath, work.FullName, version);
            }
            InstallRelease(work.FullName, launcher, RadarLocalization.FindCustomLocales(Path.GetDirectoryName(launcher)));
            TryDeleteFile(archivePath);
            return true;
        }
        finally { TryCleanUp(work.FullName); }
    }

    private static void ExtractRelease(string archive, string payload, Version version)
    {
        var extract = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "tar.exe"))
        {
            CreateNoWindow = true, WorkingDirectory = payload, ArgumentList = { "-xf", archive }
        };
        using var tar = Process.Start(extract);
        tar.WaitForExit();
        if (tar.ExitCode != 0 || ReadVersion(Path.Combine(payload, ExeName)) != version ||
            !File.Exists(Path.Combine(payload, "Locales", "en_US.txt")) ||
            !File.Exists(Path.Combine(payload, "GameFiles", "BG2Radar.asi")) ||
            !File.Exists(Path.Combine(payload, "GameFiles", "winmm.dll")) ||
            !File.Exists(Path.Combine(payload, "GameFiles", NativeInstallation.CriticalScript)))
            throw new InvalidDataException($"Incomplete or mismatched radar package for {version}.");
    }

    private static void InstallRelease(string payload, string launcher, string customLocales)
    {
        var installation = Path.GetDirectoryName(launcher);
        var custom = (customLocales ?? "").Split('|').ToHashSet(StringComparer.OrdinalIgnoreCase);
        var locales = Path.Combine(installation, "Locales");
        var backups = new Stack<(string Target, string Backup)>();
        try
        {
            RequireRegularDirectory(locales);
            foreach (var file in Directory.EnumerateFiles(Path.Combine(payload, "Locales"), "*.txt"))
            {
                if (!custom.Contains(Path.GetFileNameWithoutExtension(file)))
                    ReplaceAsset(file, Path.Combine(locales, Path.GetFileName(file)), backups);
            }
            InstallGameFiles(Path.Combine(payload, "GameFiles"), Path.Combine(installation, "GameFiles"), backups);

            // Replace the entry point last. On Windows the old image can keep running after an
            // atomic File.Replace; the next Process.Start opens the new file at the same path.
            // Without an explicit backup Windows can leave the mapped image as an unmanaged
            // ~RF*.TMP beside the launcher. The new process cleans it up after the old one exits.
            var oldImage = Path.Combine(UpdatesFor(launcher), $"previous-{Guid.NewGuid():N}.exe.bak");
            ReplaceFile(Path.Combine(payload, ExeName), launcher, oldImage);
        }
        catch
        {
            foreach (var (target, backup) in backups)
            {
                try
                {
                    if (backup == null) File.Delete(target);
                    else File.Move(backup, target, true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Logger.Init();
                    Logger.Error($"Could not restore radar file {target}", ex);
                }
            }
            throw;
        }
        foreach (var (_, backup) in backups)
            if (backup != null) TryDeleteFile(backup);
    }

    private static void ReplaceAsset(string source, string destination, Stack<(string Target, string Backup)> backups)
    {
        var backup = File.Exists(destination) ? destination + $".{Guid.NewGuid():N}.backup" : null;
        ReplaceFile(source, destination, backup);
        backups.Push((destination, backup));
    }

    private static void InstallGameFiles(string source, string destination, Stack<(string Target, string Backup)> backups)
    {
        RequireRegularDirectory(destination);
        foreach (var folder in Directory.EnumerateDirectories(source))
            InstallGameFiles(folder, Path.Combine(destination, Path.GetFileName(folder)), backups);
        foreach (var file in Directory.EnumerateFiles(source))
            ReplaceAsset(file, Path.Combine(destination, Path.GetFileName(file)), backups);
    }

    private static void ReplaceFile(string source, string destination, string backup = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination));
        var temp = destination + "." + Guid.NewGuid().ToString("N") + ".update";
        try
        {
            File.Copy(source, temp);
            if (File.Exists(destination))
            {
                if ((File.GetAttributes(destination) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"Radar update destination is a link: {destination}");
                File.Replace(temp, destination, backup);
            }
            else
                File.Move(temp, destination);
        }
        finally { TryDeleteFile(temp); }
    }

    private static void TryDeleteFile(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Init();
            Logger.Error($"Could not remove temporary radar file {file}", ex);
        }
    }

    private static void RequireRegularDirectory(string path)
    {
        if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Radar update folder is a link: {path}");
    }

    private static Version ReadVersion(string exe) => File.Exists(exe) &&
        Version.TryParse(FileVersionInfo.GetVersionInfo(exe).FileVersion, out var version) ? version : null;

    private static FileStream OpenGate(string updates)
    {
        RequireRegularDirectory(updates);
        Directory.CreateDirectory(updates);
        return new FileStream(Path.Combine(updates, "download.lock"), FileMode.OpenOrCreate,
            FileAccess.Write, FileShare.None);
    }

    internal static async Task CheckPeriodically(CancellationToken stop)
    {
        if (LauncherPath == null) return;
        LegacyUpdateCleanup.RunOnce();
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await CheckForUpdate(Client, LauncherPath, stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex) { Logger.Error("Radar update check failed", ex); }
            await Task.Delay(TimeSpan.FromHours(6), stop);
        }
    }

    internal static async Task CheckForUpdate(HttpClient client, string launcher, CancellationToken stop)
    {
        var updates = UpdatesFor(launcher);
        using var gate = OpenGate(updates);
        foreach (var oldImage in Directory.EnumerateFiles(updates, "previous-*.exe.bak"))
            TryDeleteFile(oldImage);
        foreach (var partial in Directory.EnumerateFiles(updates, "partial-*.7z"))
            File.Delete(partial);
        var approvalKey = ApprovalKey(launcher);
        using var approvals = Registry.LocalMachine.OpenSubKey(approvalKey, writable: true);
        foreach (var marker in approvals?.GetValueNames() ?? Array.Empty<string>())
        {
            if (!Version.TryParse(marker, out var old) || marker != old.ToString() || old > Current) continue;
            File.Delete(Path.Combine(updates, ArchiveName(old)));
            approvals.DeleteValue(marker);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repo}/releases/latest");
        request.Headers.UserAgent.ParseAdd("BG2RadarOverlay/" + Current);
        using var reply = await client.SendAsync(request, stop);
        reply.EnsureSuccessStatusCode();
        using var release = JsonDocument.Parse(await reply.Content.ReadAsStreamAsync(stop));
        var data = release.RootElement;
        var tag = data.GetProperty("tag_name").GetString();
        if (data.GetProperty("draft").GetBoolean() || data.GetProperty("prerelease").GetBoolean() ||
            !Version.TryParse(tag?.TrimStart('v', 'V'), out var version) || version <= Current) return;

        var archiveName = ArchiveName(version);
        var asset = data.GetProperty("assets").EnumerateArray().FirstOrDefault(a =>
            string.Equals(a.GetProperty("name").GetString()?.Replace(' ', '.'), archiveName, StringComparison.OrdinalIgnoreCase));
        if (asset.ValueKind == JsonValueKind.Undefined)
            throw new InvalidDataException($"Release {tag} has no {archiveName}.");
        var digest = asset.GetProperty("digest").GetString();
        if (digest == null || !digest.StartsWith("sha256:", StringComparison.Ordinal) || digest.Length != 71)
            throw new InvalidDataException($"Release {tag} is missing its SHA-256 digest.");
        digest = digest.Substring(7);

        var destination = Path.Combine(updates, archiveName);
        if (!File.Exists(destination) || !await MatchesDigestAsync(destination, digest, stop))
            await DownloadArchive(client, asset, tag, digest, destination, stop);

        // Startup only considers archives for which we recorded an approved digest.
        using var approved = Registry.LocalMachine.CreateSubKey(approvalKey);
        approved.SetValue(version.ToString(), digest, RegistryValueKind.String);
        Logger.Info($"Radar {version} is ready for the next launch.");
    }

    private static async Task<bool> MatchesDigestAsync(string archive, string digest, CancellationToken stop)
    {
        await using var file = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read,
            ArchiveBufferSize, ArchiveOptions);
        return MatchesDigest(await SHA256.HashDataAsync(file, stop), digest);
    }

    private static bool MatchesDigest(byte[] hash, string digest) =>
        Convert.ToHexString(hash).Equals(digest, StringComparison.OrdinalIgnoreCase);

    private static async Task DownloadArchive(HttpClient client, JsonElement asset, string tag,
        string digest, string destination, CancellationToken stop)
    {
        var partial = Path.Combine(Path.GetDirectoryName(destination), $"partial-{Guid.NewGuid():N}.7z");
        try
        {
            var name = Uri.EscapeDataString(asset.GetProperty("name").GetString());
            var url = $"https://github.com/{Repo}/releases/download/{Uri.EscapeDataString(tag)}/{name}";
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(TimeSpan.FromMinutes(15));
            using var download = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            download.EnsureSuccessStatusCode();
            var size = asset.GetProperty("size").GetInt64();
            using var source = await download.Content.ReadAsStreamAsync(deadline.Token);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                ArchiveBufferSize, ArchiveOptions))
            {
                // Hash each chunk as it arrives so we don't reread the entire archive during gameplay.
                // Startup still verifies the file on disk before extracting it.
                var buffer = new byte[ArchiveBufferSize];
                int read;
                while ((read = await source.ReadAsync(buffer, deadline.Token)) != 0)
                {
                    if (file.Position + read > size)
                        throw new InvalidDataException("Radar archive exceeds its advertised size.");
                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), deadline.Token);
                }
                if (file.Position != size || !MatchesDigest(hash.GetHashAndReset(), digest))
                    throw new InvalidDataException("Radar archive failed its integrity check.");
            }

            deadline.Token.ThrowIfCancellationRequested();
            File.Move(partial, destination, true);
        }
        finally { File.Delete(partial); }
    }

    private static void TryCleanUp(string folder)
    {
        try { Directory.Delete(folder, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Init();
            Logger.Error($"Could not remove radar update folder {folder}", ex);
        }
    }
}
