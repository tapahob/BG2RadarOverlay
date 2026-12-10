using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using BGOverlay;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace WPFFrontend;

internal static class LegacyUpdateCleanup
{
    internal static readonly string InstallationDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "BG2RadarOverlay");

    internal static void RunOnce()
    {
        const string marker = "LegacyProgramFilesCleanupV1";
        try
        {
            using var state = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\BG2RadarOverlay");
            if (state.GetValue(marker) is 1) return;
            if (!Path.IsPathFullyQualified(InstallationDirectory)) return;

            FileAttributes? attributes;
            try { attributes = File.GetAttributes(InstallationDirectory); }
            catch (FileNotFoundException) { attributes = null; }
            catch (DirectoryNotFoundException) { attributes = null; }
            if (attributes.HasValue)
            {
                var exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe)) return;
                var root = FinalPath(InstallationDirectory) + "\\";
                // Check the launch location as well as the resolved image. Either can
                // point into the old tree through a junction, a symlink or a DOS alias.
                if (Path.GetFullPath(exe).StartsWith(InstallationDirectory + "\\", StringComparison.OrdinalIgnoreCase) ||
                    (FinalPath(Path.GetDirectoryName(exe)) + "\\").StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                    FinalPath(exe).StartsWith(root, StringComparison.OrdinalIgnoreCase)) return;

                RemoveDirectory(new DirectoryInfo(InstallationDirectory));
            }

            state.SetValue(marker, 1, RegistryValueKind.DWord);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception
            or System.Security.SecurityException)
        {
            Logger.Error("Could not clean up the old Radar installation. Will retry on next launch.", ex);
        }
    }

    private static void RemoveDirectory(DirectoryInfo directory)
    {
        if ((directory.Attributes & FileAttributes.ReparsePoint) == 0)
        {
            foreach (var child in directory.EnumerateDirectories()) RemoveDirectory(child);
            foreach (var file in directory.EnumerateFiles()) file.Delete();
        }
        directory.Delete();
    }

    // FileInfo.FullName is lexical and ResolveLinkTarget only checks the final component.
    // Ask Windows for normalized paths on the underlying device, independent of drive letters.
    private static string FinalPath(string path)
    {
        const uint fileFlagBackupSemantics = 0x02000000; // Also open directory handles.
        const uint volumeNameNt = 2;
        using var handle = CreateFileW(path, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
            FileMode.Open, fileFlagBackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var buffer = new StringBuilder(512);
        while (true)
        {
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, volumeNameNt);
            if (length == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (length < buffer.Capacity) return buffer.ToString().TrimEnd('\\');
            buffer.EnsureCapacity(checked((int)length + 1));
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder buffer, uint size, uint flags);
}
