// ==============================================================================
// CTS ZERO TRUST ENGINE - CROSS-PLATFORM NATIVE SEAT, GPU & SNAPSHOT ADAPTER
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using CTS.ZeroTrust.Core;

namespace CTS.ZeroTrust.Daemon.Services;

public static class EndpointNativeShim
{
    private static readonly object LoadSync = new();
    private static readonly BlockingCollection<Action> NativeQueue = new(boundedCapacity: 64);
    private static readonly Thread NativeWorkerThread = StartDedicatedNativeWorker();
    private static bool _linuxLoadAttempted;
    private static bool _linuxShimLoaded;

    private static Thread StartDedicatedNativeWorker()
    {
        var t = new Thread(() =>
        {
            foreach (Action job in NativeQueue.GetConsumingEnumerable())
            {
                try { job(); } catch { }
            }
        })
        {
            Name = "CTS-NativeCaptureWorker",
            IsBackground = true
        };
        t.Start();
        return t;
    }

    private static T RunOnDedicatedNativeThread<T>(Func<T> work)
    {
        if (Thread.CurrentThread == NativeWorkerThread)
        {
            return work();
        }

        T result = default!;
        Exception? captured = null;
        using var done = new ManualResetEventSlim(false);
        NativeQueue.Add(() =>
        {
            try
            {
                result = work();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
            finally
            {
                done.Set();
            }
        });
        done.Wait();
        if (captured != null)
        {
            throw captured;
        }
        return result;
    }

    private delegate int ProbeJsonFn(byte[] outUtf8, int maxBytes);
    private delegate int CaptureBgraFn(int maxW, int maxH, byte[] outBgra, int outCap, out int actualW, out int actualH);
    private delegate int CaptureBgraExFn(int displayIndex, int maxW, int maxH, byte[] outBgra, int outCap, out int actualW, out int actualH);
    private delegate int LastDiagFn(byte[] outUtf8, int maxBytes);

    private static ProbeJsonFn? _linuxProbeFn;
    private static CaptureBgraFn? _linuxCaptureFn;
    private static CaptureBgraExFn? _linuxCaptureExFn;
    private static LastDiagFn? _linuxDiagFn;
    private static string _lastLoggedDiag = string.Empty;

    private static void EnsureLinuxShimLoaded()
    {
        if (!OperatingSystem.IsLinux() || _linuxLoadAttempted)
        {
            return;
        }

        lock (LoadSync)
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
            string loadedFrom = string.Empty;
            foreach (string c in candidates)
            {
                if (NativeLibrary.TryLoad(c, out handle) && handle != IntPtr.Zero)
                {
                    loadedFrom = c;
                    break;
                }
            }

            if (handle == IntPtr.Zero)
            {
                CtsDiagnostics.Warn("CTS-SHIM", "libcts_endpoint_native.so not found; falling back to managed posture probe.");
                return;
            }

            if (NativeLibrary.TryGetExport(handle, "cts_probe_sessions_and_gpu_json", out IntPtr pProbe) &&
                NativeLibrary.TryGetExport(handle, "cts_capture_display_bgra", out IntPtr pCap))
            {
                _linuxProbeFn = Marshal.GetDelegateForFunctionPointer<ProbeJsonFn>(pProbe);
                _linuxCaptureFn = Marshal.GetDelegateForFunctionPointer<CaptureBgraFn>(pCap);
                if (NativeLibrary.TryGetExport(handle, "cts_capture_display_bgra_ex", out IntPtr pCapEx))
                {
                    _linuxCaptureExFn = Marshal.GetDelegateForFunctionPointer<CaptureBgraExFn>(pCapEx);
                }
                if (NativeLibrary.TryGetExport(handle, "cts_get_last_capture_diag", out IntPtr pDiag))
                {
                    _linuxDiagFn = Marshal.GetDelegateForFunctionPointer<LastDiagFn>(pDiag);
                }
                _linuxShimLoaded = true;
                CtsDiagnostics.Info("CTS-SHIM", $"Loaded native C++20 shim from '{loadedFrom}'.");
            }
        }
    }

    public static string QuerySessionsAndGpuJson() => RunOnDedicatedNativeThread(QuerySessionsAndGpuCore);

    private static string QuerySessionsAndGpuCore()
    {
        if (OperatingSystem.IsLinux())
        {
            EnsureLinuxShimLoaded();
            if (_linuxShimLoaded && _linuxProbeFn != null)
            {
                byte[] buf = new byte[32 * 1024];
                int len = _linuxProbeFn(buf, buf.Length);
                if (len > 0)
                {
                    return Encoding.UTF8.GetString(buf, 0, len);
                }
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            return QueryWindowsWtsSessionsJson();
        }

        return JsonSerializer.Serialize(new
        {
            platform = RuntimeInformation.OSDescription,
            recommended_tier = "tier2_dirty_rect_zstd",
            gpus = Array.Empty<string>(),
            sessions = Array.Empty<object>()
        });
    }

    public static byte[] CaptureDisplayPng(int maxWidth = 1600, int maxHeight = 900, int displayIndex = 0) =>
        RunOnDedicatedNativeThread(() => CaptureDisplayPngCore(maxWidth, maxHeight, displayIndex));

    private static byte[] CaptureDisplayPngCore(int maxWidth, int maxHeight, int displayIndex)
    {
        int clampedW = Math.Clamp(maxWidth, 160, 1920);
        int clampedH = Math.Clamp(maxHeight, 120, 1080);
        int safeDisplay = Math.Clamp(displayIndex, 0, 16);

        if (OperatingSystem.IsLinux())
        {
            EnsureLinuxShimLoaded();
            if (_linuxShimLoaded && (_linuxCaptureExFn != null || _linuxCaptureFn != null))
            {
                byte[] bgra = new byte[clampedW * clampedH * 4];
                int w, h;
                int rc = _linuxCaptureExFn != null
                    ? _linuxCaptureExFn(safeDisplay, clampedW, clampedH, bgra, bgra.Length, out w, out h)
                    : _linuxCaptureFn!(clampedW, clampedH, bgra, bgra.Length, out w, out h);

                if (_linuxDiagFn != null)
                {
                    byte[] dbuf = new byte[256];
                    int dlen = _linuxDiagFn(dbuf, dbuf.Length);
                    if (dlen > 0)
                    {
                        string diag = Encoding.UTF8.GetString(dbuf, 0, dlen);
                        if (!string.Equals(diag, _lastLoggedDiag, StringComparison.Ordinal))
                        {
                            _lastLoggedDiag = diag;
                            CtsDiagnostics.Info("CTS-SHIM", $"Active Linux display capture path: {diag}");
                        }
                    }
                }

                if (rc > 0 && w >= 16 && h >= 16)
                {
                    return EncodeBgraToPng(bgra, w, h);
                }
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            if (!Environment.UserInteractive)
            {
                if (TryInvokeWindowsSessionWorker($"capture {safeDisplay} {clampedW} {clampedH}", 5_000, out byte[] png) &&
                    png.Length > 64 && png[0] == 0x89 && png[1] == 0x50 && png[2] == 0x4E && png[3] == 0x47)
                {
                    return png;
                }
            }
            else if (TryCaptureWindowsDesktopBgra(clampedW, clampedH, safeDisplay, out byte[]? winBgra, out int w, out int h) &&
                     winBgra != null)
            {
                return EncodeBgraToPng(winBgra, w, h);
            }
        }

        return RenderDiagnosticPosturePng(640, 360);
    }

    // ==========================================================================
    // WINDOWS 10 / 11 WTS SESSION ENUMERATION & GDI HALFTONE CAPTURE
    // ==========================================================================
    private enum WtsConnectState
    {
        Active = 0,
        Connected = 1,
        ConnectQuery = 2,
        Shadow = 3,
        Disconnected = 4,
        Idle = 5,
        Listen = 6,
        Reset = 7,
        Down = 8,
        Init = 9
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WtsSessionInfoW
    {
        public int SessionId;
        public IntPtr WinStationNamePtr;
        public WtsConnectState State;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSEnumerateSessionsW(
        IntPtr hServer, int reserved, int version, out IntPtr ppSessionInfo, out int pCount);

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(
        IntPtr hServer, int sessionId, int wtsInfoClass, out IntPtr ppBuffer, out int pBytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr pMemory);

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoExW
    {
        public int cbSize;
        public WinRect rcMonitor;
        public WinRect rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref WinRect lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MonitorInfoExW lpmi);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    private static List<(int Id, string Name, int X, int Y, int Width, int Height, bool Primary)> EnumerateWindowsMonitors()
    {
        var list = new List<(int, string, int, int, int, int, bool)>();
        try
        {
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref WinRect _, IntPtr _) =>
            {
                var mi = new MonitorInfoExW { cbSize = Marshal.SizeOf<MonitorInfoExW>() };
                if (GetMonitorInfoW(hMon, ref mi))
                {
                    int w = Math.Abs(mi.rcMonitor.Right - mi.rcMonitor.Left);
                    int h = Math.Abs(mi.rcMonitor.Bottom - mi.rcMonitor.Top);
                    if (w > 0 && h > 0)
                    {
                        string cleanName = (mi.szDevice ?? string.Empty).Replace(@"\\.\", string.Empty).Trim();
                        if (string.IsNullOrEmpty(cleanName)) cleanName = $"DISPLAY{list.Count + 1}";
                        list.Add((list.Count + 1, cleanName, mi.rcMonitor.Left, mi.rcMonitor.Top, w, h, (mi.dwFlags & 1U) != 0));
                    }
                }
                return true;
            }, IntPtr.Zero);
        }
        catch
        {
        }
        return list;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc, ref BitmapInfoHeader pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr hdc, int mode);

    [DllImport("gdi32.dll")]
    private static extern bool StretchBlt(
        IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest,
        IntPtr hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, uint rop);

    private static string QueryWindowsWtsSessionsJson()
    {
        var sessions = new List<object>();
        if (WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out IntPtr pInfo, out int count) && pInfo != IntPtr.Zero)
        {
            try
            {
                int structSize = Marshal.SizeOf<WtsSessionInfoW>();
                for (int i = 0; i < count; i++)
                {
                    WtsSessionInfoW si = Marshal.PtrToStructure<WtsSessionInfoW>(IntPtr.Add(pInfo, i * structSize));
                    string station = Marshal.PtrToStringUni(si.WinStationNamePtr) ?? string.Empty;
                    string user = QueryWtsString(si.SessionId, 5); // WTSUserName = 5

                    if (si.SessionId == 0 && string.IsNullOrWhiteSpace(user))
                    {
                        continue; // Skip non-interactive Session 0 services bucket
                    }

                    sessions.Add(new
                    {
                        session_id = si.SessionId.ToString(),
                        user = string.IsNullOrWhiteSpace(user) ? "Console/Greeter" : user,
                        uid = si.SessionId,
                        seat = string.IsNullOrWhiteSpace(station) ? $"session{si.SessionId}" : station,
                        type = station.StartsWith("RDP", StringComparison.OrdinalIgnoreCase) ? "rdp" : "console",
                        @class = "user",
                        display = $"session:{si.SessionId}",
                        active = si.State == WtsConnectState.Active
                    });
                }
            }
            finally
            {
                WTSFreeMemory(pInfo);
            }
        }

        object monitorsPayload;
        if (!Environment.UserInteractive &&
            TryInvokeWindowsSessionWorker("monitors", 3_000, out byte[] monJsonBytes) &&
            monJsonBytes.Length > 2)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(monJsonBytes);
                monitorsPayload = doc.RootElement.Clone();
            }
            catch
            {
                monitorsPayload = Array.Empty<object>();
            }
        }
        else
        {
            var monitors = EnumerateWindowsMonitors();
            var monitorDtos = new List<object>(monitors.Count);
            foreach (var m in monitors)
            {
                monitorDtos.Add(new
                {
                    id = m.Id, name = m.Name, x = m.X, y = m.Y,
                    width = m.Width, height = m.Height, primary = m.Primary
                });
            }
            monitorsPayload = monitorDtos;
        }

        return JsonSerializer.Serialize(new
        {
            platform = "windows",
            recommended_tier = "tier2_dirty_rect_zstd",
            gpus = new[] { "WDDM-Adapter" },
            monitors = monitorsPayload,
            sessions
        });
    }

    public static int RunWindowsSessionWorkerEntry(string[] args)
    {
        EnablePerMonitorDpiAwareness();
        BindThreadToActiveInputDesktop();

        string op = args[1];
        if (op == "monitors")
        {
            var monitors = EnumerateWindowsMonitors();
            var dtos = new List<object>(monitors.Count);
            foreach (var m in monitors)
            {
                dtos.Add(new { id = m.Id, name = m.Name, x = m.X, y = m.Y, width = m.Width, height = m.Height, primary = m.Primary });
            }
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(dtos);
            using Stream stdout = Console.OpenStandardOutput();
            stdout.Write(json, 0, json.Length);
            stdout.Flush();
            return 0;
        }

        if (op == "capture" &&
            args.Length >= 5 &&
            int.TryParse(args[2], out int dispIdx) &&
            int.TryParse(args[3], out int maxW) &&
            int.TryParse(args[4], out int maxH))
        {
            if (TryCaptureWindowsDesktopBgra(maxW, maxH, dispIdx, out byte[]? bgra, out int w, out int h) &&
                bgra != null && w >= 16 && h >= 16)
            {
                byte[] png = EncodeBgraToPng(bgra, w, h);
                using Stream stdout = Console.OpenStandardOutput();
                stdout.Write(png, 0, png.Length);
                stdout.Flush();
                return 0;
            }
            return 2;
        }

        return 1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { public int nLength; public IntPtr lpSecurityDescriptor; public bool bInheritHandle; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfoW
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [DllImport("Shcore.dll")]
    private static extern int SetProcessDpiAwareness(int value);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDPIAware();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr hDesktop);

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr phToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(
        IntPtr hExistingToken, uint dwDesiredAccess, IntPtr lpTokenAttributes,
        int impersonationLevel, int tokenType, out IntPtr phNewToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetTokenInformation(
        IntPtr tokenHandle, int tokenInfoClass, ref uint tokenInfo, uint tokenInfoLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUserW(
        IntPtr hToken, string? lpApplicationName, StringBuilder lpCommandLine,
        IntPtr lpProcAttr, IntPtr lpThreadAttr, bool bInheritHandles, uint dwCreationFlags,
        IntPtr lpEnvironment, string? lpCurrentDirectory, ref StartupInfoW lpStartupInfo, out ProcessInformation lpProcInfo);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out IntPtr hReadPipe, out IntPtr hWritePipe, ref SecurityAttributes lpPipeAttr, uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(IntPtr hObject, uint dwMask, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private static void EnablePerMonitorDpiAwareness()
    {
        try { SetProcessDpiAwareness(2 /* PROCESS_PER_MONITOR_DPI_AWARE */); return; } catch { }
        try { SetProcessDPIAware(); } catch { }
    }

    private static void BindThreadToActiveInputDesktop()
    {
        const uint access = 0x0001 | 0x0002 | 0x0004 | 0x0008 | 0x0040 | 0x0080 | 0x0100 | 0x40000000U;
        IntPtr hDesk = OpenInputDesktop(0, false, access);
        if (hDesk != IntPtr.Zero && !SetThreadDesktop(hDesk))
        {
            CloseDesktop(hDesk);
        }
    }

    private static int ResolveActiveWindowsSessionId()
    {
        if (WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out IntPtr pInfo, out int count) && pInfo != IntPtr.Zero)
        {
            try
            {
                int sz = Marshal.SizeOf<WtsSessionInfoW>();
                for (int i = 0; i < count; i++)
                {
                    WtsSessionInfoW si = Marshal.PtrToStructure<WtsSessionInfoW>(IntPtr.Add(pInfo, i * sz));
                    if (si.SessionId > 0 && si.State == WtsConnectState.Active) return si.SessionId;
                }
            }
            finally { WTSFreeMemory(pInfo); }
        }
        uint consoleSid = WTSGetActiveConsoleSessionId();
        return (consoleSid != 0xFFFFFFFFU && consoleSid > 0) ? (int)consoleSid : -1;
    }

    private static IntPtr AcquireSessionSystemToken(int sessionId)
    {
        // Duplicate LocalSystem token and set TokenSessionId (12) so capture works on Default, UAC, and Winlogon desktops
        if (OpenProcessToken(System.Diagnostics.Process.GetCurrentProcess().Handle, 0x000E, out IntPtr hSelf))
        {
            try
            {
                if (DuplicateTokenEx(hSelf, 0x02000000, IntPtr.Zero, 2, 1, out IntPtr hPrimary))
                {
                    uint sid = (uint)sessionId;
                    if (SetTokenInformation(hPrimary, 12 /* TokenSessionId */, ref sid, sizeof(uint)))
                    {
                        return hPrimary;
                    }
                    CloseHandle(hPrimary);
                }
            }
            finally { CloseHandle(hSelf); }
        }

        if (WTSQueryUserToken((uint)sessionId, out IntPtr hUser) && hUser != IntPtr.Zero)
        {
            try
            {
                if (DuplicateTokenEx(hUser, 0x02000000, IntPtr.Zero, 2, 1, out IntPtr hPrimary))
                {
                    return hPrimary;
                }
            }
            finally { CloseHandle(hUser); }
        }
        return IntPtr.Zero;
    }

    private static bool TryInvokeWindowsSessionWorker(string workerArgs, int timeoutMs, out byte[] stdoutBytes)
    {
        stdoutBytes = Array.Empty<byte>();
        int sessionId = ResolveActiveWindowsSessionId();
        if (sessionId <= 0) return false;

        IntPtr hToken = AcquireSessionSystemToken(sessionId);
        if (hToken == IntPtr.Zero) return false;

        IntPtr hRead = IntPtr.Zero, hWrite = IntPtr.Zero;
        try
        {
            var sa = new SecurityAttributes { nLength = Marshal.SizeOf<SecurityAttributes>(), bInheritHandle = true };
            if (!CreatePipe(out hRead, out hWrite, ref sa, 0)) return false;
            SetHandleInformation(hRead, 1 /* HANDLE_FLAG_INHERIT */, 0);

            string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "CTS.ZeroTrust.Daemon.exe");
            var cmdLine = new StringBuilder($"\"{exePath}\" --zte-session-worker {workerArgs}");

            var si = new StartupInfoW
            {
                cb = Marshal.SizeOf<StartupInfoW>(),
                lpDesktop = @"winsta0\default",
                dwFlags = 0x00000101,
                wShowWindow = 0,
                hStdOutput = hWrite
            };

            if (!CreateProcessAsUserW(
                    hToken, exePath, cmdLine, IntPtr.Zero, IntPtr.Zero, true,
                    0x08000000U /* CREATE_NO_WINDOW */, IntPtr.Zero, AppContext.BaseDirectory, ref si, out ProcessInformation pi))
            {
                return false;
            }

            CloseHandle(hWrite);
            hWrite = IntPtr.Zero;

            try
            {
                using var pipeReader = new FileStream(
                    new Microsoft.Win32.SafeHandles.SafeFileHandle(hRead, ownsHandle: true),
                    FileAccess.Read, 16384, isAsync: false);
                hRead = IntPtr.Zero;

                using var ms = new MemoryStream(65536);
                byte[] buf = new byte[16384];
                int n;
                while ((n = pipeReader.Read(buf, 0, buf.Length)) > 0)
                {
                    if (ms.Length + n > 4 * 1024 * 1024) break;
                    ms.Write(buf, 0, n);
                }

                WaitForSingleObject(pi.hProcess, (uint)timeoutMs);
                stdoutBytes = ms.ToArray();
                return stdoutBytes.Length > 0;
            }
            finally
            {
                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
            }
        }
        finally
        {
            if (hRead != IntPtr.Zero) CloseHandle(hRead);
            if (hWrite != IntPtr.Zero) CloseHandle(hWrite);
            CloseHandle(hToken);
        }
    }

    private static string QueryWtsString(int sessionId, int infoClass)
    {
        if (WTSQuerySessionInformationW(IntPtr.Zero, sessionId, infoClass, out IntPtr buf, out _) && buf != IntPtr.Zero)
        {
            try
            {
                return Marshal.PtrToStringUni(buf)?.Trim() ?? string.Empty;
            }
            finally
            {
                WTSFreeMemory(buf);
            }
        }
        return string.Empty;
    }

    private static bool TryCaptureWindowsDesktopBgra(int maxW, int maxH, int displayIndex, out byte[]? outBgra, out int outW, out int outH)
    {
        outBgra = null;
        outW = 0;
        outH = 0;

        int vx, vy, vw, vh;
        var monitors = displayIndex >= 1 ? EnumerateWindowsMonitors() : null;
        if (monitors != null && displayIndex >= 1 && displayIndex <= monitors.Count)
        {
            var sel = monitors[displayIndex - 1];
            vx = sel.X;
            vy = sel.Y;
            vw = sel.Width;
            vh = sel.Height;
        }
        else
        {
            vx = GetSystemMetrics(76); // SM_XVIRTUALSCREEN
            vy = GetSystemMetrics(77); // SM_YVIRTUALSCREEN
            vw = GetSystemMetrics(78); // SM_CXVIRTUALSCREEN
            vh = GetSystemMetrics(79); // SM_CYVIRTUALSCREEN
        }
        if (vw <= 0 || vh <= 0)
        {
            vw = GetSystemMetrics(0);
            vh = GetSystemMetrics(1);
        }
        if (vw <= 0 || vh <= 0) return false;

        double scale = Math.Min(1.0, Math.Min((double)maxW / vw, (double)maxH / vh));
        int dstW = Math.Max(32, ((int)(vw * scale)) & ~1);
        int dstH = Math.Max(32, ((int)(vh * scale)) & ~1);

        IntPtr screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return false;

        IntPtr memDc = CreateCompatibleDC(screenDc);
        try
        {
            var bmi = new BitmapInfoHeader
            {
                biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                biWidth = dstW,
                biHeight = -dstH, // Top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };

            IntPtr dib = CreateDIBSection(memDc, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero) return false;

            try
            {
                IntPtr old = SelectObject(memDc, dib);
                SetStretchBltMode(memDc, 4); // HALFTONE
                bool ok = StretchBlt(memDc, 0, 0, dstW, dstH, screenDc, vx, vy, vw, vh, 0x00CC0020U); // SRCCOPY
                SelectObject(memDc, old);
                if (!ok) return false;

                outBgra = new byte[dstW * dstH * 4];
                Marshal.Copy(bits, outBgra, 0, outBgra.Length);
                outW = dstW;
                outH = dstH;
                return true;
            }
            finally
            {
                DeleteObject(dib);
            }
        }
        finally
        {
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    // ==========================================================================
    // PURE .NET 8 RFC 2083 PNG ENCODER & LIVE POSTURE FALLBACK CARD
    // ==========================================================================
    private static readonly uint[] CrcTable = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1U) != 0 ? (0xEDB88320U ^ (c >> 1)) : (c >> 1);
            }
            table[n] = c;
        }
        return table;
    }

    private static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> data)
    {
        uint c = crc;
        foreach (byte b in data)
        {
            c = CrcTable[(c ^ b) & 0xFFU] ^ (c >> 8);
        }
        return c;
    }

    public static byte[] EncodeBgraToPng(byte[] bgra, int width, int height)
    {
        using var pngOut = new MemoryStream(width * height / 2 + 256);
        pngOut.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.Slice(4, 4), height);
        ihdr[8] = 8;  // 8-bit
        ihdr[9] = 2;  // Truecolour RGB
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WritePngChunk(pngOut, "IHDR"u8, ihdr);

        using var idatCompressed = new MemoryStream(width * height / 2);
        using (var zlib = new ZLibStream(idatCompressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            byte[] rowRgb = new byte[1 + width * 3];
            rowRgb[0] = 0; // Filter: None
            for (int y = 0; y < height; y++)
            {
                int srcRow = y * width * 4;
                int dstOff = 1;
                for (int x = 0; x < width; x++)
                {
                    int p = srcRow + x * 4;
                    rowRgb[dstOff++] = bgra[p + 2]; // R
                    rowRgb[dstOff++] = bgra[p + 1]; // G
                    rowRgb[dstOff++] = bgra[p + 0]; // B
                }
                zlib.Write(rowRgb, 0, rowRgb.Length);
            }
        }

        WritePngChunk(pngOut, "IDAT"u8, idatCompressed.GetBuffer().AsSpan(0, (int)idatCompressed.Length));
        WritePngChunk(pngOut, "IEND"u8, ReadOnlySpan<byte>.Empty);
        return pngOut.ToArray();
    }

    private static void WritePngChunk(Stream dst, ReadOnlySpan<byte> type4, ReadOnlySpan<byte> payload)
    {
        Span<byte> lenBytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBytes, payload.Length);
        dst.Write(lenBytes);
        dst.Write(type4);
        if (!payload.IsEmpty)
        {
            dst.Write(payload);
        }

        uint crc = 0xFFFFFFFFU;
        crc = UpdateCrc32(crc, type4);
        if (!payload.IsEmpty)
        {
            crc = UpdateCrc32(crc, payload);
        }
        crc ^= 0xFFFFFFFFU;

        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        dst.Write(crcBytes);
    }

    private static byte[] RenderDiagnosticPosturePng(int width, int height)
    {
        byte[] bgra = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int idx = (y * width + x) * 4;
                bool border = x < 3 || x >= width - 3 || y < 3 || y >= height - 3;
                bool headerBand = y >= 3 && y < 44;
                bgra[idx + 0] = border ? (byte)0x37 : (headerBand ? (byte)0x2A : (byte)0x17); // B
                bgra[idx + 1] = border ? (byte)0xAF : (headerBand ? (byte)0x1B : (byte)0x0E); // G
                bgra[idx + 2] = border ? (byte)0xD4 : (headerBand ? (byte)0x0F : (byte)0x09); // R
                bgra[idx + 3] = 255;
            }
        }

        // Draw emerald status indicator bar
        FillRect(bgra, width, height, 28, 72, 14, 14, 0x10, 0xB9, 0x81);
        FillRect(bgra, width, height, 52, 76, 220, 6, 0xD4, 0xAF, 0x37);
        FillRect(bgra, width, height, 28, 106, width - 56, 2, 0x33, 0x41, 0x55);

        // Visual activity pulse bar proportional to uptime seconds so operator sees live refreshes
        int pulseWidth = 40 + (int)((Environment.TickCount64 / 1000L * 29L) % (width - 120));
        FillRect(bgra, width, height, 28, height - 42, pulseWidth, 10, 0x3F, 0x5B, 0xCA);

        return EncodeBgraToPng(bgra, width, height);
    }

    private static void FillRect(byte[] bgra, int imgW, int imgH, int rx, int ry, int rw, int rh, byte r, byte g, byte b)
    {
        int x1 = Math.Clamp(rx, 0, imgW);
        int y1 = Math.Clamp(ry, 0, imgH);
        int x2 = Math.Clamp(rx + rw, 0, imgW);
        int y2 = Math.Clamp(ry + rh, 0, imgH);
        for (int y = y1; y < y2; y++)
        {
            for (int x = x1; x < x2; x++)
            {
                int i = (y * imgW + x) * 4;
                bgra[i + 0] = b;
                bgra[i + 1] = g;
                bgra[i + 2] = r;
                bgra[i + 3] = 255;
            }
        }
    }
}