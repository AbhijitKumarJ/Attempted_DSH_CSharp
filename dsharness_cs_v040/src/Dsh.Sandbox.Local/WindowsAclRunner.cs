using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Dsh.Llm.Core;
using Dsh.Sandbox.Policy;

namespace Dsh.Sandbox.Local;

public static class WindowsAclSidHelper
{
    /// <summary>Deterministic capability SID derived from canonical path (S-1-4-a-b-c-d).</summary>
    public static string DerivePathSid(string canonicalPath, string domainTag)
    {
        var normalized = Path.GetFullPath(canonicalPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .ToUpperInvariant();

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{domainTag}:{normalized}"));
        return $"S-1-4-{BitConverter.ToUInt32(hash, 0)}-{BitConverter.ToUInt32(hash, 4)}-" +
               $"{BitConverter.ToUInt32(hash, 8)}-{BitConverter.ToUInt32(hash, 12)}";
    }

    public static bool IsPathInside(string candidate, string parent)
    {
        var c = Path.GetFullPath(candidate).TrimEnd('\\', '/');
        var p = Path.GetFullPath(parent).TrimEnd('\\', '/');
        return c.Equals(p, StringComparison.OrdinalIgnoreCase)
            || c.StartsWith(p + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    [SupportedOSPlatform("windows")]
    public static void EnsureDirectoryGrant(string directoryPath, string capabilitySidString)
    {
        try
        {
            var dirInfo = new DirectoryInfo(directoryPath);
            var security = dirInfo.GetAccessControl(AccessControlSections.Access);
            var capSid = new SecurityIdentifier(capabilitySidString);
            var worldSid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);

            var alreadyGranted = false;
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, false, typeof(SecurityIdentifier)))
            {
                if (rule.IdentityReference.Equals(capSid)
                    && rule.AccessControlType == AccessControlType.Allow
                    && (rule.FileSystemRights & FileSystemRights.Modify) == FileSystemRights.Modify)
                {
                    alreadyGranted = true;
                    break;
                }
            }

            if (!alreadyGranted)
            {
                security.AddAccessRule(new FileSystemAccessRule(
                    capSid,
                    FileSystemRights.Modify | FileSystemRights.Synchronize,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));

                security.AddAccessRule(new FileSystemAccessRule(
                    worldSid,
                    FileSystemRights.DeleteSubdirectoriesAndFiles,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Deny));

                dirInfo.SetAccessControl(security);
            }

            WindowsAclNative.SetLowIntegrityLabel(directoryPath);
        }
        catch (Exception ex) when (ex is not HarnessException)
        {
            throw new HarnessException(
                $"Failed to apply Windows ACL sandbox grant on '{directoryPath}': {ex.Message}",
                SandboxPreparationErrorCodes.PreparationFailed,
                ex);
        }
    }

    [SupportedOSPlatform("windows")]
    public static void RevokeDirectoryGrant(string directoryPath, string capabilitySidString)
    {
        if (!Directory.Exists(directoryPath)) return;
        var dirInfo = new DirectoryInfo(directoryPath);
        var security = dirInfo.GetAccessControl(AccessControlSections.Access);
        var capSid = new SecurityIdentifier(capabilitySidString);
        security.PurgeAccessRules(capSid);
        dirInfo.SetAccessControl(security);
    }
}

/// <summary>
/// Self-exec entry point: <c>dsh --windows-acl-run --workspace ... --temp ... --mode ... -- &lt;argv&gt;</c>.
/// </summary>
public static partial class WindowsAclTrampoline
{
    public const string Flag = "--windows-acl-run";

    public static int Run(string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("windows-acl-run: Windows ACL sandbox runner is only supported on Windows.");
            return SandboxProfiles.WindowsAclFailureExitCode;
        }

        try
        {
            var mode = SandboxMode.ReadOnly;
            string? workspace = null;
            string? tempDir = null;
            var writeSids = new List<string>();
            var separatorIdx = Array.IndexOf(args, "--");

            if (separatorIdx < 0 || separatorIdx >= args.Length - 1)
                throw new InvalidOperationException("Missing '-- <command>' target argv.");

            for (var i = 0; i < separatorIdx; i++)
            {
                switch (args[i])
                {
                    case "--mode" when i + 1 < separatorIdx:
                        mode = SandboxModeParser.Parse(args[++i]);
                        break;
                    case "--workspace" when i + 1 < separatorIdx:
                        workspace = args[++i];
                        break;
                    case "--temp" when i + 1 < separatorIdx:
                        tempDir = args[++i];
                        break;
                    case "--write-sid" or "--temp-sid" when i + 1 < separatorIdx:
                        writeSids.Add(args[++i]);
                        break;
                }
            }

            if (mode == SandboxMode.DangerFullAccess)
                throw new InvalidOperationException("Refusing to invoke confined runner for danger-full-access.");

            var childArgv = args[(separatorIdx + 1)..];
            return RunRestricted(childArgv, mode, writeSids, workspace ?? Environment.CurrentDirectory, tempDir);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"windows-acl-run: {ex.Message}");
            return SandboxProfiles.WindowsAclFailureExitCode;
        }
    }

    [SupportedOSPlatform("windows")]
    private static int RunRestricted(
        IReadOnlyList<string> argv,
        SandboxMode mode,
        IReadOnlyList<string> writeSids,
        string cwd,
        string? tempDirOverride) =>
        WindowsAclNative.SpawnRestrictedAndWait(argv, mode, writeSids, cwd, tempDirOverride);
}

[SupportedOSPlatform("windows")]
internal static unsafe partial class WindowsAclNative
{
    private const uint TOKEN_DUPLICATE = 0x0002;
    private const uint TOKEN_QUERY = 0x0008;
    private const uint TOKEN_ASSIGN_PRIMARY = 0x0001;
    private const uint TOKEN_ADJUST_DEFAULT = 0x0080;
    private const uint TOKEN_ADJUST_SESSIONID = 0x0100;
    private const uint DISABLE_MAX_PRIVILEGE = 0x1;
    private const uint WRITE_RESTRICTED = 0x8;
    private const uint SE_GROUP_INTEGRITY = 0x00000020;
    private const uint LABEL_SECURITY_INFORMATION = 0x00000010;
    private const int TokenLogonSid = 28;
    private const int TokenIntegrityLevel = 25;
    private const uint STARTF_USESTDHANDLES = 0x00000100;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint INFINITE = 0xFFFFFFFF;
    private const int STD_INPUT_HANDLE = -10;
    private const int STD_OUTPUT_HANDLE = -11;
    private const int STD_ERROR_HANDLE = -12;

    [StructLayout(LayoutKind.Sequential)]
    private struct SID_AND_ATTRIBUTES
    {
        public nint Sid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_MANDATORY_LABEL
    {
        public SID_AND_ATTRIBUTES Label;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOW
    {
        public uint cb;
        public nint lpReserved;
        public nint lpDesktop;
        public nint lpTitle;
        public uint dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public ushort wShowWindow, cbReserved2;
        public nint lpReserved2;
        public nint hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public nint hProcess;
        public nint hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTokenInformation(nint tokenHandle, int tokenInfoClass, nint tokenInfo, uint len, out uint returnLen);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateRestrictedToken(
        nint existingTokenHandle,
        uint flags,
        uint disableSidCount,
        nint sidsToDisable,
        uint deletePrivilegeCount,
        nint privilegesToDelete,
        uint restrictedSidCount,
        SID_AND_ATTRIBUTES* sidsToRestrict,
        out nint newTokenHandle);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetTokenInformation(nint tokenHandle, int tokenInfoClass, void* tokenInfo, uint tokenInfoLength);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ConvertStringSidToSidW(string stringSid, out nint sid);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSd, uint revision, out nint securityDescriptor, out uint sdSize);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSecurityDescriptorSacl(
        nint pSecurityDescriptor, [MarshalAs(UnmanagedType.Bool)] out bool lpbSaclPresent,
        out nint pSacl, [MarshalAs(UnmanagedType.Bool)] out bool lpbSaclDefaulted);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint SetNamedSecurityInfoW(
        string objectName, int objectType, uint securityInfo,
        nint owner, nint group, nint dacl, nint sacl);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcessAsUserW(
        nint hToken,
        string? lpApplicationName,
        char* lpCommandLine,
        nint lpProcessAttributes,
        nint lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        nint lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFOW lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint GetStdHandle(int nStdHandle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint CreateJobObjectW(nint lpJobAttributes, nint lpName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(nint hJob, int infoClass, void* info, uint infoLen);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(nint hJob, nint hProcess);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetExitCodeProcess(nint hProcess, out uint lpExitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint LocalFree(nint hMem);

    public static void SetLowIntegrityLabel(string directoryPath)
    {
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW("S:(ML;OICI;NW;;;LW)", 1, out var sd, out _))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "ConvertStringSecurityDescriptorToSecurityDescriptorW failed.");

        try
        {
            if (!GetSecurityDescriptorSacl(sd, out var present, out var sacl, out _) || !present)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "GetSecurityDescriptorSacl failed.");

            const int SE_FILE_OBJECT = 1;
            var err = SetNamedSecurityInfoW(directoryPath, SE_FILE_OBJECT, LABEL_SECURITY_INFORMATION, 0, 0, 0, sacl);
            if (err != 0)
                throw new Win32Exception((int)err, $"SetNamedSecurityInfoW (Low Integrity) failed on '{directoryPath}'.");
        }
        finally
        {
            LocalFree(sd);
        }
    }

    public static int SpawnRestrictedAndWait(
        IReadOnlyList<string> argv,
        SandboxMode mode,
        IReadOnlyList<string> writeSids,
        string cwd,
        string? tempDirOverride)
    {
        if (!OpenProcessToken(
                GetCurrentProcess(),
                TOKEN_DUPLICATE | TOKEN_QUERY | TOKEN_ASSIGN_PRIMARY | TOKEN_ADJUST_DEFAULT | TOKEN_ADJUST_SESSIONID,
                out var currentToken))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "OpenProcessToken failed.");
        }

        var localAllocs = new List<nint>();
        nint logonBuffer = 0;
        nint restrictedToken = 0;
        nint jobHandle = 0;

        try
        {
            GetTokenInformation(currentToken, TokenLogonSid, 0, 0, out var needed);
            logonBuffer = Marshal.AllocHGlobal((int)needed);
            if (!GetTokenInformation(currentToken, TokenLogonSid, logonBuffer, needed, out _))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "GetTokenInformation(TokenLogonSid) failed.");

            var logonSidPtr = *(nint*)(logonBuffer + IntPtr.Size);
            var sidPtrs = new List<nint> { logonSidPtr };

            if (!ConvertStringSidToSidW("S-1-1-0", out var worldSid))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "ConvertStringSidToSidW(Everyone) failed.");
            localAllocs.Add(worldSid);
            sidPtrs.Add(worldSid);

            if (mode == SandboxMode.WorkspaceWrite)
            {
                if (writeSids.Count == 0)
                    throw new InvalidOperationException("workspace-write restricting list requires at least one write SID.");

                foreach (var sidText in writeSids)
                {
                    if (!ConvertStringSidToSidW(sidText, out var capSid))
                        throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Invalid capability SID '{sidText}'.");
                    localAllocs.Add(capSid);
                    sidPtrs.Add(capSid);
                }
            }

            var restrictArray = stackalloc SID_AND_ATTRIBUTES[sidPtrs.Count];
            for (var i = 0; i < sidPtrs.Count; i++)
            {
                restrictArray[i].Sid = sidPtrs[i];
                restrictArray[i].Attributes = 0;
            }

            if (!CreateRestrictedToken(
                    currentToken,
                    DISABLE_MAX_PRIVILEGE | WRITE_RESTRICTED,
                    0, 0, 0, 0,
                    (uint)sidPtrs.Count,
                    restrictArray,
                    out restrictedToken))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "CreateRestrictedToken failed.");
            }

            if (!ConvertStringSidToSidW("S-1-16-4096", out var lowSid))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "ConvertStringSidToSidW(Low) failed.");
            localAllocs.Add(lowSid);

            var tml = new TOKEN_MANDATORY_LABEL
            {
                Label = new SID_AND_ATTRIBUTES { Sid = lowSid, Attributes = SE_GROUP_INTEGRITY }
            };
            if (!SetTokenInformation(restrictedToken, TokenIntegrityLevel, &tml, (uint)sizeof(TOKEN_MANDATORY_LABEL)))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "SetTokenInformation(Low Integrity) failed.");

            jobHandle = CreateJobObjectW(0, 0);
            if (jobHandle != 0)
            {
                var jeli = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                jeli.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
                SetInformationJobObject(jobHandle, JobObjectExtendedLimitInformation, &jeli, (uint)sizeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
            }

            if (!string.IsNullOrWhiteSpace(tempDirOverride))
            {
                Environment.SetEnvironmentVariable("TEMP", tempDirOverride);
                Environment.SetEnvironmentVariable("TMP", tempDirOverride);
            }

            var cmdLine = BuildWindowsCommandLine(argv) + '\0';
            var si = new STARTUPINFOW
            {
                cb = (uint)sizeof(STARTUPINFOW),
                dwFlags = STARTF_USESTDHANDLES,
                hStdInput = GetStdHandle(STD_INPUT_HANDLE),
                hStdOutput = GetStdHandle(STD_OUTPUT_HANDLE),
                hStdError = GetStdHandle(STD_ERROR_HANDLE)
            };

            PROCESS_INFORMATION pi;
            fixed (char* cmdPtr = cmdLine)
            {
                if (!CreateProcessAsUserW(
                        restrictedToken,
                        null,
                        cmdPtr,
                        0, 0,
                        bInheritHandles: true,
                        dwCreationFlags: 0,
                        lpEnvironment: 0,
                        lpCurrentDirectory: cwd,
                        ref si,
                        out pi))
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), $"CreateProcessAsUserW failed for '{argv[0]}'.");
                }
            }

            try
            {
                if (jobHandle != 0)
                    AssignProcessToJobObject(jobHandle, pi.hProcess);

                WaitForSingleObject(pi.hProcess, INFINITE);
                return GetExitCodeProcess(pi.hProcess, out var code) ? (int)code : 1;
            }
            finally
            {
                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
            }
        }
        finally
        {
            if (jobHandle != 0) CloseHandle(jobHandle);
            if (restrictedToken != 0) CloseHandle(restrictedToken);
            if (logonBuffer != 0) Marshal.FreeHGlobal(logonBuffer);
            foreach (var ptr in localAllocs) LocalFree(ptr);
            CloseHandle(currentToken);
        }
    }

    private static string BuildWindowsCommandLine(IReadOnlyList<string> argv)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < argv.Count; i++)
        {
            if (i > 0) sb.Append(' ');
            var arg = argv[i];
            if (arg.Length > 0 && !arg.Contains(' ') && !arg.Contains('\t') && !arg.Contains('"'))
            {
                sb.Append(arg);
                continue;
            }

            sb.Append('"');
            var backslashes = 0;
            foreach (var ch in arg)
            {
                if (ch == '\\') { backslashes++; }
                else if (ch == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    backslashes = 0;
                }
                else
                {
                    if (backslashes > 0) { sb.Append('\\', backslashes); backslashes = 0; }
                    sb.Append(ch);
                }
            }
            if (backslashes > 0) sb.Append('\\', backslashes * 2);
            sb.Append('"');
        }
        return sb.ToString();
    }
}
