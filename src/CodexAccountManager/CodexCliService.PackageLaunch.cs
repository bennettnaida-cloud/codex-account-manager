using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CodexAccountManager;

public sealed partial class CodexCliService
{
    private const string DesktopPackageFamily = "OpenAI.Codex_2p2nqsd0c76g0";
    private const string DesktopAppId = DesktopPackageFamily + "!App";
    private const string DesktopAlias = "chatgpt-desktop.exe";

    // Only the package-specific Windows app execution link is eligible. Do not
    // search PATH or execute an unpackaged copy from the installation directory.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateFileW", ExactSpelling = true)]
    private static extern SafeFileHandle OpenExecutionLink(string file, uint access, FileShare share,
        IntPtr security, FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", ExactSpelling = true)]
    private static extern bool ReadExecutionLink(SafeFileHandle file, uint control, IntPtr input,
        uint inputLength, [Out] byte[] output, int capacity, out int returned, IntPtr overlapped);

    private static bool MatchesDesktopExecutionLink(ReadOnlySpan<byte> bytes, string client)
    {
        // IO_REPARSE_TAG_APPEXECLINK, version 3. Unknown layouts use normal package activation.
        if (bytes.Length < 14 || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != 0x8000001b ||
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]) != bytes.Length - 8 ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes[8..]) != 3 || (bytes.Length & 1) != 0) return false;
        var parts = Encoding.Unicode.GetString(bytes[12..]).Split('\0');
        return parts.Length >= 4 && parts[0] == DesktopPackageFamily && parts[1] == DesktopAppId &&
            parts[2].Equals(client, StringComparison.OrdinalIgnoreCase) && parts[3] == "0";
    }

    internal static string? ResolveVerifiedDesktopAlias(string client)
    {
        if (!OperatingSystem.IsWindows() || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CODEX_WINDOWS_CLIENT_PATH")))
            return null;
        try
        {
            if (!string.Equals(ResolveCodexWindowsClientAppUserModelId(), DesktopAppId, StringComparison.Ordinal) ||
                !client.EndsWith(@"\app\ChatGPT.exe", StringComparison.OrdinalIgnoreCase)) return null;
            var apps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WindowsApps");
            var directory = Path.Combine(apps, DesktopPackageFamily);
            var alias = Path.Combine(directory, DesktopAlias);
            if (!File.Exists(alias) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(alias) & FileAttributes.ReparsePoint) == 0) return null;
            using var handle = OpenExecutionLink(alias, 0, FileShare.ReadWrite | FileShare.Delete,
                IntPtr.Zero, FileMode.Open, 0x00200000, IntPtr.Zero); // FILE_FLAG_OPEN_REPARSE_POINT
            var buffer = new byte[16384];
            if (handle.IsInvalid || !ReadExecutionLink(handle, 0x000900a8, IntPtr.Zero, 0, buffer,
                    buffer.Length, out var count, IntPtr.Zero)) return null;
            return MatchesDesktopExecutionLink(buffer.AsSpan(0, count), client) ? alias : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static ProcessStartInfo DesktopAliasStartInfo(string alias, string arguments)
    {
        var start = new ProcessStartInfo(alias, arguments)
        {
            UseShellExecute = false,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        // The GUI or its parent may have been started from a testing shell.
        foreach (var key in new[] { "ELECTRON_RUN_AS_NODE", "NODE_OPTIONS", "ELECTRON_NO_ASAR",
            "CODEX_HOME", "CODEX_ACCOUNT_MANAGER_HOME", SharedCodexHomeOverrideVariable,
            "OPENAI_API_KEY", "CODEX_API_KEY" })
            start.Environment.Remove(key);
        return start;
    }

    private static WindowsClientActivationIdentity ActivateNewDesktop(string? alias, string arguments,
        Func<ProcessStartInfo, Process?> create, Func<WindowsClientActivationIdentity> standardActivation)
    {
        ThrowIfLaunchSuperseded();
        if (alias != null)
        {
            if (CurrentLaunch.Value != null)
                LaunchPhase("official-package-alias-start", "正在通过 Windows 应用入口启动 Codex…");
            Process? child;
            try { child = create(DesktopAliasStartInfo(alias, arguments)); }
            catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3 or 5 or 193 or 740 or 1920 or 1921)
            {
                // Only a definite failure to create a process permits a fallback.
                if (CurrentLaunch.Value != null)
                    WriteWindowsClientLaunchDiagnostic("official-package-alias-unavailable",
                        $"win32={ex.NativeErrorCode}; process_created=false");
                ThrowIfLaunchSuperseded();
                return standardActivation();
            }
            // No second launch on a timeout, missing handle, early exit or metadata delay.
            using (child)
            {
                if (child == null) throw new InvalidOperationException("Windows 未返回 Codex 进程，未重复启动。");
                var id = (uint)child.Id;
                WriteWindowsClientLaunchDiagnostic("official-package-activation-accepted",
                    $"pid={id}; method=package-alias");
                return CaptureWindowsClientActivationIdentity(id, cleanupUnverifiableIdentity: false);
            }
        }
        return standardActivation();
    }

    private static void ValidateDesktopAliasLaunch()
    {
        const string client = @"C:\Program Files\WindowsApps\OpenAI.Codex_test\app\ChatGPT.exe";
        var payload = Encoding.Unicode.GetBytes(DesktopPackageFamily + "\0" + DesktopAppId + "\0" + client + "\0" + "0\0");
        var bytes = new byte[payload.Length + 12];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, 0x8000001b);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4), (ushort)(bytes.Length - 8));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), 3);
        payload.CopyTo(bytes, 12);
        if (!MatchesDesktopExecutionLink(bytes, client) || MatchesDesktopExecutionLink(bytes, client + ".other") ||
            MatchesDesktopExecutionLink(bytes.AsSpan(0, 10), client))
            throw new InvalidOperationException("Package execution link validation failed.");
        bytes[0] = 0;
        if (MatchesDesktopExecutionLink(bytes, client))
            throw new InvalidOperationException("Non-package execution link accepted.");
        var attempts = 0;
        WindowsClientActivationIdentity Standard() { attempts++; return new(2, 100); }
        var arguments = BuildOfficialStartupArguments(19335, @"C:\Project Example", new Uri("http://127.0.0.1:8080"));
        var start = DesktopAliasStartInfo(DesktopAlias, arguments);
        if (start.UseShellExecute || start.Arguments != arguments || start.FileName != DesktopAlias)
            throw new InvalidOperationException("Packaged launch lost the requested flags or project.");
        ActivateNewDesktop(null, arguments, _ => throw new InvalidOperationException(), Standard);
        ActivateNewDesktop(DesktopAlias, arguments, _ => throw new Win32Exception(2), Standard);
        try { ActivateNewDesktop(DesktopAlias, arguments, _ => throw new Win32Exception(1460), Standard); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1460) { }
        try { ActivateNewDesktop(DesktopAlias, arguments, _ => null, Standard); }
        catch (InvalidOperationException) { }
        if (attempts != 2) throw new InvalidOperationException("Ambiguous launch caused a second activation.");
    }
}
