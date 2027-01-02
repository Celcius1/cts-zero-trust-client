// ==============================================================================
// CTS ZERO TRUST ENGINE - CROSS-PLATFORM POSIX PTY & WINDOWS CONPTY MULTIPLEXER
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CTS.ZeroTrust.Core;
using Microsoft.Win32.SafeHandles;

namespace CTS.ZeroTrust.Daemon.Services;

public static class EndpointTerminalService
{
    private const int MaxConcurrentSessions = 8;
    private const int MaxRingBufferBytes = 256 * 1024;
    private static readonly TimeSpan IdleSessionTimeout = TimeSpan.FromMinutes(15);

    private sealed class ActiveTerminalSession : IDisposable
    {
        public required string PtyId { get; init; }
        public required string ShellLabel { get; init; }
        public required bool IsWindowsConPty { get; init; }
        public long LastActivityTicks = Environment.TickCount64;

        // Linux openpty handles
        public int LinuxMasterFd = -1;
        public int LinuxChildPid = -1;

        // Windows ConPTY handles
        public IntPtr WinPseudoConsole = IntPtr.Zero;
        public IntPtr WinProcessHandle = IntPtr.Zero;
        public IntPtr WinThreadHandle = IntPtr.Zero;
        public FileStream? WinStdinStream;
        public FileStream? WinStdoutStream;

        public readonly object BufferLock = new();
        public readonly MemoryStream OutputRing = new(32768);
        public volatile bool Exited;
        public volatile int ExitCode;
        public volatile bool Disposed;

        public void AppendOutput(ReadOnlySpan<byte> chunk)
        {
            if (chunk.IsEmpty) return;
            lock (BufferLock)
            {
                if (OutputRing.Length + chunk.Length > MaxRingBufferBytes)
                {
                    byte[] cur = OutputRing.ToArray();
                    int keep = Math.Max(0, MaxRingBufferBytes - chunk.Length);
                    OutputRing.SetLength(0);
                    if (keep > 0 && cur.Length > 0)
                    {
                        int srcOff = Math.Max(0, cur.Length - keep);
                        OutputRing.Write(cur, srcOff, cur.Length - srcOff);
                    }
                }
                OutputRing.Write(chunk);
            }
            Interlocked.Exchange(ref LastActivityTicks, Environment.TickCount64);
        }

        public byte[] DrainOutput(int maxBytes = 32768)
        {
            lock (BufferLock)
            {
                if (OutputRing.Length == 0) return Array.Empty<byte>();
                byte[] all = OutputRing.ToArray();
                if (all.Length <= maxBytes)
                {
                    OutputRing.SetLength(0);
                    return all;
                }

                byte[] head = new byte[maxBytes];
                Buffer.BlockCopy(all, 0, head, 0, maxBytes);
                OutputRing.SetLength(0);
                OutputRing.Write(all, maxBytes, all.Length - maxBytes);
                return head;
            }
        }

        public void Dispose()
        {
            if (Disposed) return;
            Disposed = true;

            if (IsWindowsConPty)
            {
                try { WinStdinStream?.Dispose(); } catch { }
                if (WinPseudoConsole != IntPtr.Zero)
                {
                    try { ClosePseudoConsole(WinPseudoConsole); } catch { }
                    WinPseudoConsole = IntPtr.Zero;
                }
                try { WinStdoutStream?.Dispose(); } catch { }

                if (WinProcessHandle != IntPtr.Zero)
                {
                    try
                    {
                        if (WaitForSingleObject(WinProcessHandle, 150) != 0)
                        {
                            TerminateProcess(WinProcessHandle, 0);
                        }
                    }
                    catch { }
                    CloseHandle(WinProcessHandle);
                    WinProcessHandle = IntPtr.Zero;
                }
                if (WinThreadHandle != IntPtr.Zero)
                {
                    CloseHandle(WinThreadHandle);
                    WinThreadHandle = IntPtr.Zero;
                }
            }
            else if (LinuxMasterFd >= 0 || LinuxChildPid > 0)
            {
                EnsureLinuxPtyExportsLoaded();
                try { _linuxCloseFn?.Invoke(LinuxMasterFd, LinuxChildPid); } catch { }
                LinuxMasterFd = -1;
                LinuxChildPid = -1;
            }
        }
    }

    private static readonly ConcurrentDictionary<string, ActiveTerminalSession> Sessions = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Timer IdleReaper = new(_ => SweepExpiredSessions(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));

    // ==========================================================================
    // LINUX NATIVE SHIM P/INVOKE DELEGATES
    // ==========================================================================
    private static readonly object LinuxLoadLock = new();
    private static bool _linuxLoadAttempted;

    private delegate int PtyOpenFn(int cols, int rows, out int pid);
    private delegate int PtyReadFn(int masterFd, int pid, byte[] outBuf, int maxLen, out int exited, out int exitCode);
    private delegate int PtyWriteFn(int masterFd, byte[] data, int len);
    private delegate int PtyResizeFn(int masterFd, int cols, int rows);
    private delegate void PtyCloseFn(int masterFd, int pid);

    private static PtyOpenFn? _linuxOpenFn;
    private static PtyReadFn? _linuxReadFn;
    private static PtyWriteFn? _linuxWriteFn;
    private static PtyResizeFn? _linuxResizeFn;
    private static PtyCloseFn? _linuxCloseFn;

    private static void EnsureLinuxPtyExportsLoaded()
    {
        if (!OperatingSystem.IsLinux() || _linuxLoadAttempted) return;
        lock (LinuxLoadLock)
        {
            if (_linuxLoadAttempted) return;
            _linuxLoadAttempted = true;

            string exeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? "/opt/cel-tech-serv/zte/daemon";
            string[] candidates =
            {
                Path.Combine(exeDir, "libcts_endpoint_native.so"),
                "/opt/cel-tech-serv/zte/daemon/libcts_endpoint_native.so",
                Path.Combine(AppContext.BaseDirectory, "libcts_endpoint_native.so"),
                "libcts_endpoint_native.so"
            };

            IntPtr handle = IntPtr.Zero;
            foreach (string c in candidates)
            {
                if (NativeLibrary.TryLoad(c, out handle) && handle != IntPtr.Zero) break;
            }
            if (handle == IntPtr.Zero) return;

            if (NativeLibrary.TryGetExport(handle, "cts_pty_open", out IntPtr pOpen) &&
                NativeLibrary.TryGetExport(handle, "cts_pty_read", out IntPtr pRead) &&
                NativeLibrary.TryGetExport(handle, "cts_pty_write", out IntPtr pWrite) &&
                NativeLibrary.TryGetExport(handle, "cts_pty_resize", out IntPtr pResize) &&
                NativeLibrary.TryGetExport(handle, "cts_pty_close", out IntPtr pClose))
            {
                _linuxOpenFn = Marshal.GetDelegateForFunctionPointer<PtyOpenFn>(pOpen);
                _linuxReadFn = Marshal.GetDelegateForFunctionPointer<PtyReadFn>(pRead);
                _linuxWriteFn = Marshal.GetDelegateForFunctionPointer<PtyWriteFn>(pWrite);
                _linuxResizeFn = Marshal.GetDelegateForFunctionPointer<PtyResizeFn>(pResize);
                _linuxCloseFn = Marshal.GetDelegateForFunctionPointer<PtyCloseFn>(pClose);
            }
        }
    }

    // ==========================================================================
    // WINDOWS 10 / 11 CONPTY P/INVOKE DECLARATIONS
    // ==========================================================================
    [StructLayout(LayoutKind.Sequential)]
    private struct Coord
    {
        public short X;
        public short Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        public bool bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfoW
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfoExW
    {
        public StartupInfoW StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int CreatePseudoConsole(Coord size, IntPtr hInput, IntPtr hOutput, uint dwFlags, out IntPtr phPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int ResizePseudoConsole(IntPtr hPC, Coord size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void ClosePseudoConsole(IntPtr hPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out IntPtr hReadPipe, out IntPtr hWritePipe, ref SecurityAttributes lpPipeAttributes, uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(IntPtr hObject, uint dwMask, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(
        IntPtr lpAttributeList, uint dwFlags, IntPtr attribute, IntPtr lpValue,
        IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(
        string? lpApplicationName, StringBuilder lpCommandLine, IntPtr lpProcAttr, IntPtr lpThreadAttr,
        bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory,
        ref StartupInfoExW lpStartupInfo, out ProcessInformation lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    // ==========================================================================
    // PUBLIC ZTE ENDPOINT COMMAND HANDLERS
    // ==========================================================================
    public static (bool Ok, string JsonReply) OpenSession(int cols, int rows, string actor)
    {
        SweepExpiredSessions();
        if (Sessions.Count >= MaxConcurrentSessions)
        {
            return (false, "{\"error\":\"Endpoint reached maximum concurrent PTY session ceiling (8).\"}");
        }

        int safeCols = Math.Clamp(cols, 40, 300);
        int safeRows = Math.Clamp(rows, 10, 120);

        if (OperatingSystem.IsLinux())
        {
            return OpenLinuxPtySession(safeCols, safeRows, actor);
        }
        if (OperatingSystem.IsWindows())
        {
            return OpenWindowsConPtySession(safeCols, safeRows, actor);
        }

        return (false, "{\"error\":\"Native PTY subsystem not yet implemented for this OS.\"}");
    }

    public static (bool Ok, string JsonReply) ExchangeIo(string ptyId, string stdinB64)
    {
        if (!Sessions.TryGetValue(ptyId, out ActiveTerminalSession? sess))
        {
            return (false, "{\"error\":\"PTY session ID is closed or expired.\"}");
        }

        Interlocked.Exchange(ref sess.LastActivityTicks, Environment.TickCount64);

        if (!string.IsNullOrEmpty(stdinB64) && !sess.Exited)
        {
            byte[] inputBytes = Convert.FromBase64String(stdinB64);
            if (inputBytes.Length > 0)
            {
                if (sess.IsWindowsConPty)
                {
                    try
                    {
                        sess.WinStdinStream?.Write(inputBytes, 0, inputBytes.Length);
                        sess.WinStdinStream?.Flush();
                    }
                    catch
                    {
                        sess.Exited = true;
                    }
                }
                else if (_linuxWriteFn != null && sess.LinuxMasterFd >= 0)
                {
                    _linuxWriteFn(sess.LinuxMasterFd, inputBytes, inputBytes.Length);
                }
            }
        }

        byte[] outChunk = sess.DrainOutput(32768);
        bool isExited = sess.Exited && sess.OutputRing.Length == 0;

        string json = JsonSerializer.Serialize(new
        {
            status = "ok",
            stdout_b64 = outChunk.Length > 0 ? Convert.ToBase64String(outChunk) : string.Empty,
            exited = isExited,
            exit_code = sess.ExitCode
        });

        if (isExited && Sessions.TryRemove(ptyId, out ActiveTerminalSession? done))
        {
            done.Dispose();
        }

        return (true, json);
    }

    public static (bool Ok, string JsonReply) ResizeSession(string ptyId, int cols, int rows)
    {
        if (!Sessions.TryGetValue(ptyId, out ActiveTerminalSession? sess))
        {
            return (false, "{\"error\":\"PTY session not found.\"}");
        }

        int safeCols = Math.Clamp(cols, 40, 300);
        int safeRows = Math.Clamp(rows, 10, 120);

        if (sess.IsWindowsConPty && sess.WinPseudoConsole != IntPtr.Zero)
        {
            ResizePseudoConsole(sess.WinPseudoConsole, new Coord { X = (short)safeCols, Y = (short)safeRows });
        }
        else if (!sess.IsWindowsConPty && _linuxResizeFn != null && sess.LinuxMasterFd >= 0)
        {
            _linuxResizeFn(sess.LinuxMasterFd, safeCols, safeRows);
        }

        return (true, "{\"status\":\"ok\"}");
    }

    public static (bool Ok, string JsonReply) CloseSession(string ptyId)
    {
        if (Sessions.TryRemove(ptyId, out ActiveTerminalSession? sess))
        {
            sess.Dispose();
        }
        return (true, "{\"status\":\"closed\"}");
    }

    // ==========================================================================
    // PLATFORM SPAWNERS & ASYNC OUTPUT DRAIN LOOPS
    // ==========================================================================
    private static (bool Ok, string JsonReply) OpenLinuxPtySession(int cols, int rows, string actor)
    {
        EnsureLinuxPtyExportsLoaded();
        if (_linuxOpenFn == null || _linuxReadFn == null)
        {
            return (false, "{\"error\":\"libcts_endpoint_native.so PTY symbols unavailable.\"}");
        }

        int masterFd = _linuxOpenFn(cols, rows, out int childPid);
        if (masterFd < 0 || childPid <= 0)
        {
            return (false, "{\"error\":\"Linux openpty() allocation failed.\"}");
        }

        string ptyId = Guid.NewGuid().ToString("D");
        string shellName = File.Exists("/bin/bash") ? "/bin/bash" : "/bin/sh";
        var sess = new ActiveTerminalSession
        {
            PtyId = ptyId,
            ShellLabel = shellName,
            IsWindowsConPty = false,
            LinuxMasterFd = masterFd,
            LinuxChildPid = childPid
        };

        Sessions[ptyId] = sess;
        CtsDiagnostics.Info("CTS-PTY", $"Opened Linux PTY {ptyId} (pid={childPid}) for @{actor}.");

        _ = Task.Run(async () =>
        {
            byte[] buf = new byte[8192];
            while (!sess.Disposed && !sess.Exited)
            {
                int n = _linuxReadFn(sess.LinuxMasterFd, sess.LinuxChildPid, buf, buf.Length, out int exited, out int exitCode);
                if (n > 0)
                {
                    sess.AppendOutput(buf.AsSpan(0, n));
                }
                if (exited != 0)
                {
                    // Final drain after child exit
                    int tail = _linuxReadFn(sess.LinuxMasterFd, 0, buf, buf.Length, out _, out _);
                    if (tail > 0) sess.AppendOutput(buf.AsSpan(0, tail));
                    sess.ExitCode = exitCode;
                    sess.Exited = true;
                    break;
                }
                if (n == 0)
                {
                    await Task.Delay(30).ConfigureAwait(false);
                }
            }
        });

        return (true, JsonSerializer.Serialize(new
        {
            status = "ok",
            pty_id = ptyId,
            platform = "linux",
            shell = shellName,
            machine = Environment.MachineName
        }));
    }

    private static (bool Ok, string JsonReply) OpenWindowsConPtySession(int cols, int rows, string actor)
    {
        IntPtr hInRead = IntPtr.Zero, hInWrite = IntPtr.Zero;
        IntPtr hOutRead = IntPtr.Zero, hOutWrite = IntPtr.Zero;
        IntPtr hPC = IntPtr.Zero;
        IntPtr attrList = IntPtr.Zero;

        try
        {
            var sa = new SecurityAttributes
            {
                nLength = Marshal.SizeOf<SecurityAttributes>(),
                bInheritHandle = true
            };

            if (!CreatePipe(out hInRead, out hInWrite, ref sa, 0) ||
                !CreatePipe(out hOutRead, out hOutWrite, ref sa, 0))
            {
                return (false, "{\"error\":\"Win32 CreatePipe failed for ConPTY.\"}");
            }

            SetHandleInformation(hInWrite, 1 /* HANDLE_FLAG_INHERIT */, 0);
            SetHandleInformation(hOutRead, 1 /* HANDLE_FLAG_INHERIT */, 0);

            int hr = CreatePseudoConsole(new Coord { X = (short)cols, Y = (short)rows }, hInRead, hOutWrite, 0, out hPC);
            if (hr != 0 || hPC == IntPtr.Zero)
            {
                return (false, $"{{\"error\":\"CreatePseudoConsole failed (HRESULT 0x{hr:X8}).\"}}");
            }

            IntPtr lpSize = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref lpSize);
            attrList = Marshal.AllocHGlobal(lpSize);
            if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref lpSize))
            {
                return (false, "{\"error\":\"InitializeProcThreadAttributeList failed.\"}");
            }

            // PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = 0x00020016 (lpValue takes the HPCON value directly)
            if (!UpdateProcThreadAttribute(
                    attrList, 0, (IntPtr)0x00020016, hPC, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
            {
                return (false, "{\"error\":\"UpdateProcThreadAttribute(PSEUDOCONSOLE) failed.\"}");
            }

            string sysDir = Environment.SystemDirectory;
            string psExe = Path.Combine(sysDir, @"WindowsPowerShell\v1.0\powershell.exe");
            string shellCmd = File.Exists(psExe)
                ? $"\"{psExe}\" -NoLogo"
                : $"\"{Path.Combine(sysDir, "cmd.exe")}\"";
            string shellLabel = File.Exists(psExe) ? "powershell.exe" : "cmd.exe";

            var siEx = new StartupInfoExW();
            siEx.StartupInfo.cb = Marshal.SizeOf<StartupInfoExW>();
            siEx.lpAttributeList = attrList;

            var cmdLine = new StringBuilder(shellCmd);
            if (!CreateProcessW(
                    null, cmdLine, IntPtr.Zero, IntPtr.Zero, false,
                    0x00080000U /* EXTENDED_STARTUPINFO_PRESENT */,
                    IntPtr.Zero, sysDir, ref siEx, out ProcessInformation pi))
            {
                int err = Marshal.GetLastWin32Error();
                return (false, $"{{\"error\":\"CreateProcessW for ConPTY failed (Win32 {err}).\"}}");
            }

            // Release child-side pipe ends now owned by conhost.exe
            CloseHandle(hInRead); hInRead = IntPtr.Zero;
            CloseHandle(hOutWrite); hOutWrite = IntPtr.Zero;

            string ptyId = Guid.NewGuid().ToString("D");
            var sess = new ActiveTerminalSession
            {
                PtyId = ptyId,
                ShellLabel = shellLabel,
                IsWindowsConPty = true,
                WinPseudoConsole = hPC,
                WinProcessHandle = pi.hProcess,
                WinThreadHandle = pi.hThread,
                WinStdinStream = new FileStream(new SafeFileHandle(hInWrite, ownsHandle: true), FileAccess.Write, 4096, isAsync: false),
                WinStdoutStream = new FileStream(new SafeFileHandle(hOutRead, ownsHandle: true), FileAccess.Read, 8192, isAsync: false)
            };

            // Ownership transferred to ActiveTerminalSession
            hPC = IntPtr.Zero;
            hInWrite = IntPtr.Zero;
            hOutRead = IntPtr.Zero;

            Sessions[ptyId] = sess;
            CtsDiagnostics.Info("CTS-PTY", $"Opened Windows ConPTY {ptyId} ({shellLabel}, pid={pi.dwProcessId}) for @{actor}.");

            _ = Task.Run(() =>
            {
                byte[] buf = new byte[8192];
                try
                {
                    while (!sess.Disposed && sess.WinStdoutStream != null)
                    {
                        int n = sess.WinStdoutStream.Read(buf, 0, buf.Length);
                        if (n <= 0) break;
                        sess.AppendOutput(buf.AsSpan(0, n));
                    }
                }
                catch { }
                finally
                {
                    if (sess.WinProcessHandle != IntPtr.Zero &&
                        WaitForSingleObject(sess.WinProcessHandle, 200) == 0 &&
                        GetExitCodeProcess(sess.WinProcessHandle, out uint code))
                    {
                        sess.ExitCode = (int)code;
                    }
                    sess.Exited = true;
                }
            });

            return (true, JsonSerializer.Serialize(new
            {
                status = "ok",
                pty_id = ptyId,
                platform = "windows",
                shell = shellLabel,
                machine = Environment.MachineName
            }));
        }
        finally
        {
            if (attrList != IntPtr.Zero)
            {
                try { DeleteProcThreadAttributeList(attrList); } catch { }
                Marshal.FreeHGlobal(attrList);
            }
            if (hInRead != IntPtr.Zero) CloseHandle(hInRead);
            if (hOutWrite != IntPtr.Zero) CloseHandle(hOutWrite);
            if (hInWrite != IntPtr.Zero) CloseHandle(hInWrite);
            if (hOutRead != IntPtr.Zero) CloseHandle(hOutRead);
            if (hPC != IntPtr.Zero) ClosePseudoConsole(hPC);
        }
    }

    private static void SweepExpiredSessions()
    {
        long now = Environment.TickCount64;
        long maxIdleMs = (long)IdleSessionTimeout.TotalMilliseconds;
        foreach (var kv in Sessions)
        {
            if ((now - Interlocked.Read(ref kv.Value.LastActivityTicks)) > maxIdleMs)
            {
                if (Sessions.TryRemove(kv.Key, out ActiveTerminalSession? stale))
                {
                    CtsDiagnostics.Info("CTS-PTY", $"Reaped idle PTY session {kv.Key}.");
                    stale.Dispose();
                }
            }
        }
    }
}