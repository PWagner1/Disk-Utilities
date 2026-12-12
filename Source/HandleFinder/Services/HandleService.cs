using System.Security.Principal;
using System.Text;

namespace HandleFinder.Services;

/// <summary>
/// Finds processes locking a file or directory.
/// Prefers the Windows Restart Manager API for individual files (fast), and falls back to
/// system handle table enumeration for folders/drives or when Restart Manager finds nothing.
/// </summary>
public sealed class HandleService
{
    private const int SystemExtendedHandleInformation = 64;
    private const uint STATUS_INFO_LENGTH_MISMATCH = 0xC0000004;
    private const uint DUPLICATE_SAME_ACCESS = 0x00000002;
    private const uint DUPLICATE_CLOSE_SOURCE = 0x00000001;
    private const uint FILE_NAME_NORMALIZED = 0x1;
    private const uint PROCESS_DUP_HANDLE = 0x0040;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
    private const uint TOKEN_QUERY = 0x0008;
    private const uint SE_PRIVILEGE_ENABLED = 0x00000002;
    private const int ErrorMoreData = 234;
    private const int PathLookupTimeoutMs = 50;

    private static readonly object PrivilegeLock = new();
    private static bool _triedEnableDebugPrivilege;
    private static readonly ushort[] FallbackFileObjectTypeIndices = [28, 34, 37, 40, 36, 35, 31, 30, 29, 27];

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(
        int systemInformationClass,
        nint systemInformation,
        int systemInformationLength,
        out int returnLength);

    [DllImport("ntdll.dll")]
    private static extern int NtDuplicateObject(
        nint sourceProcessHandle,
        nint sourceHandle,
        nint targetProcessHandle,
        out nint targetHandle,
        uint desiredAccess,
        uint attributes,
        uint options);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint processAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetFinalPathNameByHandleW(
        nint handle,
        [Out] StringBuilder path,
        int pathLen,
        uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(string? lpSystemName, string lpName, out Luid lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(
        nint tokenHandle,
        bool disableAllPrivileges,
        ref TokenPrivileges newState,
        uint bufferLength,
        nint previousState,
        nint returnLength);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, string strSessionKey);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(
        uint pSessionHandle,
        uint nFiles,
        string[]? rgsFilenames,
        uint nApplications,
        nint rgApplications,
        uint nServices,
        string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmGetList(
        uint pSessionHandle,
        out uint pnProcInfoNeeded,
        ref uint pnProcInfo,
        [In, Out] RmProcessInfo[]? rgAffectedApps,
        ref uint lpdwRebootReasons);

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public uint PrivilegeCount;
        public Luid Luid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemHandleTableEntryInfo
    {
        public nint Object;
        public nuint UniqueProcessId;
        public nuint HandleValue;
        public uint GrantedAccess;
        public ushort CreatorBackTraceIndex;
        public ushort ObjectTypeIndex;
        public uint HandleAttributes;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint DwLowDateTime;
        public uint DwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RmUniqueProcess
    {
        public uint DwProcessId;
        public FileTime ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RmProcessInfo
    {
        public RmUniqueProcess Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string StrAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string StrServiceShortName;
        public uint AppType;
        public uint AppStatus;
        public uint TsSessionId;
        [MarshalAs(UnmanagedType.Bool)]
        public bool BRestartable;
    }

    /// <summary>
    /// Finds all processes that have handles open to the given file or directory path.
    /// </summary>
    public Task<IReadOnlyList<HandleInfo>> FindHandlesForPathAsync(
        string targetPath,
        bool comprehensiveSearch = false,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(
            () => FindHandlesForPath(targetPath, comprehensiveSearch, cancellationToken),
            cancellationToken);
    }

    private IReadOnlyList<HandleInfo> FindHandlesForPath(
        string targetPath,
        bool comprehensiveSearch,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return [];
        }

        TryEnableDebugPrivilege();
        string normalizedTarget = NormalizePath(targetPath.Trim());

        // Fast path: Restart Manager knows which apps hold a specific file open.
        if (!comprehensiveSearch && File.Exists(targetPath))
        {
            var fromRm = TryFindViaRestartManager(normalizedTarget, targetPath.Trim());
            if (fromRm.Count > 0)
            {
                return fromRm;
            }
        }

        return FindViaHandleTable(normalizedTarget, comprehensiveSearch, cancellationToken);
    }

    private static IReadOnlyList<HandleInfo> TryFindViaRestartManager(string normalizedTarget, string originalPath)
    {
        string sessionKey = Guid.NewGuid().ToString();
        int rc = RmStartSession(out uint session, 0, sessionKey);
        if (rc != 0)
        {
            return [];
        }

        try
        {
            string full = Path.GetFullPath(originalPath);
            rc = RmRegisterResources(session, 1, [full], 0, nint.Zero, 0, null);
            if (rc != 0)
            {
                return [];
            }

            uint needed = 0;
            uint count = 0;
            uint rebootReasons = 0;
            rc = RmGetList(session, out needed, ref count, null, ref rebootReasons);
            if (rc != ErrorMoreData && rc != 0)
            {
                return [];
            }

            if (needed == 0)
            {
                return [];
            }

            var infos = new RmProcessInfo[needed];
            count = needed;
            rc = RmGetList(session, out needed, ref count, infos, ref rebootReasons);
            if (rc != 0)
            {
                return [];
            }

            var results = new List<HandleInfo>();
            var seen = new HashSet<int>();
            for (int i = 0; i < count; i++)
            {
                int pid = (int)infos[i].Process.DwProcessId;
                if (pid <= 0 || !seen.Add(pid))
                {
                    continue;
                }

                string name = string.IsNullOrWhiteSpace(infos[i].StrAppName)
                    ? GetProcessName(pid)
                    : infos[i].StrAppName.Trim();

                results.Add(new HandleInfo
                {
                    ProcessId = pid,
                    ProcessName = name,
                    HandleValue = 0,
                    ObjectTypeIndex = 0,
                    Path = Path.GetFullPath(originalPath),
                    GrantedAccess = 0
                });
            }

            // Ensure the normalized path matches what the UI searched for.
            return results
                .Where(r => PathMatches(normalizedTarget, NormalizePath(r.Path)))
                .OrderBy(r => r.ProcessName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.ProcessId)
                .ToList();
        }
        catch (Exception ex)
        {
            AppLog.Warning("Restart Manager query failed; falling back to handle table.", ex, nameof(HandleService));
            return [];
        }
        finally
        {
            RmEndSession(session);
        }
    }

    private IReadOnlyList<HandleInfo> FindViaHandleTable(
        string normalizedTarget,
        bool comprehensiveSearch,
        CancellationToken cancellationToken)
    {
        string probePath = Path.Combine(Path.GetTempPath(), "handlefinder-type-" + Guid.NewGuid().ToString("N") + ".tmp");
        using var probeStream = new FileStream(
            probePath,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.ReadWrite,
            bufferSize: 1,
            FileOptions.DeleteOnClose);
        nuint probeHandle = (nuint)probeStream.SafeFileHandle.DangerousGetHandle();
        int probePid = Environment.ProcessId;

        nint buffer = QuerySystemHandleBuffer();
        if (buffer == nint.Zero)
        {
            return [];
        }

        try
        {
            long handleCount = Marshal.ReadInt64(buffer);
            int baseOffset = IntPtr.Size == 8 ? 16 : 12;
            int entrySize = Marshal.SizeOf<SystemHandleTableEntryInfo>();
            long limit = Math.Min(handleCount, 500_000);

            ushort? fileType = null;
            for (long i = 0; i < limit; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = Marshal.PtrToStructure<SystemHandleTableEntryInfo>(
                    buffer + baseOffset + (nint)(i * entrySize));
                if ((int)entry.UniqueProcessId == probePid && entry.HandleValue == probeHandle)
                {
                    fileType = entry.ObjectTypeIndex;
                    break;
                }
            }

            HashSet<ushort>? typeFilter = null;
            if (!comprehensiveSearch)
            {
                typeFilter = fileType is ushort discovered
                    ? new HashSet<ushort> { discovered }
                    : new HashSet<ushort>(FallbackFileObjectTypeIndices);
            }

            var byProcess = new Dictionary<int, List<SystemHandleTableEntryInfo>>();
            for (long i = 0; i < limit; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = Marshal.PtrToStructure<SystemHandleTableEntryInfo>(
                    buffer + baseOffset + (nint)(i * entrySize));
                int processId = (int)entry.UniqueProcessId;
                if (processId <= 0)
                {
                    continue;
                }

                if (typeFilter != null && !typeFilter.Contains(entry.ObjectTypeIndex))
                {
                    continue;
                }

                if (!byProcess.TryGetValue(processId, out var entries))
                {
                    entries = [];
                    byProcess[processId] = entries;
                }

                entries.Add(entry);
            }

            var results = new List<HandleInfo>();
            foreach (var pair in byProcess)
            {
                cancellationToken.ThrowIfCancellationRequested();
                nint processHandle = OpenProcess(
                    PROCESS_DUP_HANDLE | PROCESS_QUERY_LIMITED_INFORMATION,
                    false,
                    pair.Key);
                if (processHandle == nint.Zero)
                {
                    continue;
                }

                try
                {
                    string? processName = null;
                    foreach (var entry in pair.Value)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string? path = TryGetPathForHandleTimed(processHandle, entry.HandleValue);
                        if (string.IsNullOrEmpty(path))
                        {
                            continue;
                        }

                        if (!PathMatches(normalizedTarget, NormalizePath(path)))
                        {
                            continue;
                        }

                        processName ??= GetProcessName(pair.Key);
                        results.Add(new HandleInfo
                        {
                            ProcessId = pair.Key,
                            ProcessName = processName,
                            HandleValue = entry.HandleValue,
                            ObjectTypeIndex = entry.ObjectTypeIndex,
                            Path = path,
                            GrantedAccess = entry.GrantedAccess
                        });
                    }
                }
                finally
                {
                    CloseHandle(processHandle);
                }
            }

            var matched = results
                .OrderBy(h => h.ProcessName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(h => h.ProcessId)
                .ThenBy(h => h.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (matched.Count == 0 && !comprehensiveSearch)
            {
                return FindViaHandleTable(normalizedTarget, comprehensiveSearch: true, cancellationToken);
            }

            return matched;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static nint QuerySystemHandleBuffer()
    {
        int bufferSize = 0x40000;
        while (true)
        {
            nint buffer = Marshal.AllocHGlobal(bufferSize);
            int status = NtQuerySystemInformation(
                SystemExtendedHandleInformation,
                buffer,
                bufferSize,
                out int returnLength);
            if (status == 0)
            {
                return buffer;
            }

            Marshal.FreeHGlobal(buffer);
            if (status == unchecked((int)STATUS_INFO_LENGTH_MISMATCH))
            {
                bufferSize = Math.Max(bufferSize * 2, returnLength + 0x10000);
                if (bufferSize > 512 * 1024 * 1024)
                {
                    return nint.Zero;
                }

                continue;
            }

            return nint.Zero;
        }
    }

    private static void TryEnableDebugPrivilege()
    {
        lock (PrivilegeLock)
        {
            if (_triedEnableDebugPrivilege)
            {
                return;
            }

            _triedEnableDebugPrivilege = true;
            try
            {
                if (!new WindowsPrincipal(WindowsIdentity.GetCurrent())
                        .IsInRole(WindowsBuiltInRole.Administrator))
                {
                    return;
                }

                if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out nint token))
                {
                    return;
                }

                try
                {
                    if (!LookupPrivilegeValue(null, "SeDebugPrivilege", out Luid luid))
                    {
                        return;
                    }

                    var tp = new TokenPrivileges
                    {
                        PrivilegeCount = 1,
                        Luid = luid,
                        Attributes = SE_PRIVILEGE_ENABLED
                    };
                    AdjustTokenPrivileges(token, false, ref tp, 0, nint.Zero, nint.Zero);
                }
                finally
                {
                    CloseHandle(token);
                }
            }
            catch (Exception ex)
            {
                AppLog.Warning("Failed to enable SeDebugPrivilege.", ex, nameof(HandleService));
            }
        }
    }

    private static string? TryGetPathForHandleTimed(nint processHandle, nuint handleValue)
    {
        string? result = null;
        var thread = new Thread(() => result = TryGetPathForHandle(processHandle, handleValue))
        {
            IsBackground = true,
            Name = "HandleFinder.PathLookup"
        };
        thread.Start();
        return thread.Join(PathLookupTimeoutMs) ? result : null;
    }

    private static string? TryGetPathForHandle(nint processHandle, nuint handleValue)
    {
        nint duplicateHandle = nint.Zero;
        try
        {
            int status = NtDuplicateObject(
                processHandle,
                (nint)handleValue,
                GetCurrentProcess(),
                out duplicateHandle,
                0,
                0,
                DUPLICATE_SAME_ACCESS);

            if (status != 0 || duplicateHandle == nint.Zero)
            {
                return null;
            }

            var sb = new StringBuilder(512);
            int len = GetFinalPathNameByHandleW(duplicateHandle, sb, sb.Capacity, FILE_NAME_NORMALIZED);
            if (len <= 0)
            {
                return null;
            }

            if (len >= sb.Capacity)
            {
                sb.EnsureCapacity(len + 1);
                len = GetFinalPathNameByHandleW(duplicateHandle, sb, sb.Capacity, FILE_NAME_NORMALIZED);
            }

            if (len <= 0)
            {
                return null;
            }

            string path = sb.ToString(0, len);
            if (path.StartsWith(@"\??\", StringComparison.Ordinal))
            {
                path = path[4..];
            }
            else if (path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
            {
                path = @"\\" + path[8..];
            }
            else if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                path = path[4..];
            }

            return path;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (duplicateHandle != nint.Zero)
            {
                CloseHandle(duplicateHandle);
            }
        }
    }

    /// <summary>Normalizes a path for handle comparison (full path, trimmed separators, upper-invariant).</summary>
    public static string NormalizePath(string path)
    {
        try
        {
            path = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return path.ToUpperInvariant();
        }
        catch
        {
            return path.ToUpperInvariant();
        }
    }

    /// <summary>
    /// Returns true if <paramref name="handlePath"/> is the same as <paramref name="target"/>
    /// or is a child path when <paramref name="target"/> is treated as a directory prefix.
    /// </summary>
    public static bool PathMatches(string target, string handlePath)
    {
        if (target.Equals(handlePath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (handlePath.StartsWith(target + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (handlePath.StartsWith(target + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static string GetProcessName(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.ProcessName;
        }
        catch
        {
            return $"PID {processId}";
        }
    }

    /// <summary>
    /// Attempts to close a handle in another process without terminating it.
    /// </summary>
    public static bool TryCloseHandle(int processId, nuint handleValue)
    {
        if (handleValue == 0)
        {
            return false;
        }

        TryEnableDebugPrivilege();
        nint processHandle = nint.Zero;
        try
        {
            processHandle = OpenProcess(PROCESS_DUP_HANDLE, false, processId);
            if (processHandle == nint.Zero)
            {
                return false;
            }

            int status = NtDuplicateObject(
                processHandle,
                (nint)handleValue,
                nint.Zero,
                out _,
                0,
                0,
                DUPLICATE_CLOSE_SOURCE);

            return status == 0;
        }
        catch (Exception ex)
        {
            AppLog.Warning($"Failed to close handle 0x{handleValue:X} in PID {processId}.", ex, nameof(HandleService));
            return false;
        }
        finally
        {
            if (processHandle != nint.Zero)
            {
                CloseHandle(processHandle);
            }
        }
    }

    /// <summary>Attempts to terminate a process by ID. Use with caution.</summary>
    public static bool TryTerminateProcess(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            process.Kill();
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warning($"Failed to terminate PID {processId}.", ex, nameof(HandleService));
            return false;
        }
    }

}
