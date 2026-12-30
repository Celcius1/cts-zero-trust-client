// ==============================================================================
// CTS ZERO TRUST ENGINE - BYO-CODEC DUAL-ABI HOST LIBVLC (v3 & v4) VIDEO ENGINE
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================
// PATENT & SECURITY ARCHITECTURE:
//   * Zero codec binaries are bundled or distributed with CTS Zero Trust Client.
//   * Dynamically binds to the host operating system's installed VLC 3.x or 4.x
//     shared library at runtime (/usr/lib64/libvlc.so.12 on Gentoo, VideoLAN
//     Registry InstallDir on Windows) and falls back cleanly to native camera
//     JPEG snapshots when no host codec engine is installed.
//   * Streams strictly from CTS.ZeroTrust.Daemon's 127.0.0.1 loopback mTLS 1.3
//     ticket relay so userspace video threads never touch mTLS private keys.
// ==============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CTS.ZeroTrust.Core;

namespace CTS.ZeroTrust.UI;

// ==============================================================================
// [LANDMARK START: SECTION_HOST_VLC_DYNAMIC_ABI_BINDER]
// Dual-ABI (LibVLC 3.x & LibVLC 4.x) NativeLibrary loader & singleton manager
// ==============================================================================
public static class HostVlcEngine
{
    [DllImport("libX11.so.6", EntryPoint = "XInitThreads")]
    private static extern int PosixXInitThreads();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectory(string lpPathName);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr VlcGetVersionFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr VlcNewFn(int argc, IntPtr[] argv);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void VlcReleaseFn(IntPtr instance);

    // LibVLC 3.x: (inst, mrl) | LibVLC 4.x: (mrl)
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr VlcMediaNewLocationV3Fn(IntPtr instance, [MarshalAs(UnmanagedType.LPUTF8Str)] string mrl);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr VlcMediaNewLocationV4Fn([MarshalAs(UnmanagedType.LPUTF8Str)] string mrl);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void VlcMediaAddOptionFn(IntPtr media, [MarshalAs(UnmanagedType.LPUTF8Str)] string option);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void VlcMediaReleaseFn(IntPtr media);

    // LibVLC 3.x: (media) | LibVLC 4.x: (inst, media, cbs, cbs_opaque)
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr VlcPlayerNewFromMediaV3Fn(IntPtr media);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr VlcPlayerNewFromMediaV4Fn(IntPtr instance, IntPtr media, IntPtr cbs, IntPtr cbsOpaque);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void VlcPlayerReleaseFn(IntPtr player);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int VlcPlayerPlayFn(IntPtr player);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void VlcPlayerSetPauseFn(IntPtr player, int doPause);

    // LibVLC 3.x: void stop(mp) | LibVLC 4.x: int stop_async(mp)
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void VlcPlayerStopV3Fn(IntPtr player);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int VlcPlayerStopAsyncV4Fn(IntPtr player);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int VlcPlayerSetRateFn(IntPtr player, float rate);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr VlcVideoLockCb(IntPtr opaque, IntPtr planes);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void VlcVideoUnlockCb(IntPtr opaque, IntPtr picture, IntPtr planes);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void VlcVideoDisplayCb(IntPtr opaque, IntPtr picture);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void VlcVideoSetCallbacksFn(
        IntPtr player,
        VlcVideoLockCb? lockCb,
        VlcVideoUnlockCb? unlockCb,
        VlcVideoDisplayCb? displayCb,
        IntPtr opaque);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void VlcVideoSetFormatFn(
        IntPtr player,
        [MarshalAs(UnmanagedType.LPStr)] string chroma,
        uint width,
        uint height,
        uint pitch);

    private static readonly object InitLock = new();
    private static bool _probed;
    private static IntPtr _libHandle;
    private static IntPtr _vlcInstance;

    internal static int MajorVersion { get; private set; }
    public static string VersionBanner { get; private set; } = "Not Probed";
    public static string LoadedLibraryPath { get; private set; } = string.Empty;
    public static bool IsAvailable => EnsureInitialised();

    internal static VlcMediaNewLocationV3Fn? MediaNewLocationV3;
    internal static VlcMediaNewLocationV4Fn? MediaNewLocationV4;
    internal static VlcMediaAddOptionFn? MediaAddOption;
    internal static VlcMediaReleaseFn? MediaRelease;
    internal static VlcPlayerNewFromMediaV3Fn? PlayerNewFromMediaV3;
    internal static VlcPlayerNewFromMediaV4Fn? PlayerNewFromMediaV4;
    internal static VlcPlayerReleaseFn? PlayerRelease;
    internal static VlcPlayerPlayFn? PlayerPlay;
    internal static VlcPlayerSetPauseFn? PlayerSetPause;
    internal static VlcPlayerStopV3Fn? PlayerStopV3;
    internal static VlcPlayerStopAsyncV4Fn? PlayerStopAsyncV4;
    internal static VlcPlayerSetRateFn? PlayerSetRate;
    internal static VlcVideoSetCallbacksFn? VideoSetCallbacks;
    internal static VlcVideoSetFormatFn? VideoSetFormat;
    private static VlcReleaseFn? _vlcRelease;

    /// <summary>
    /// Must be invoked at process entry on Linux before Avalonia calls XOpenDisplay(),
    /// satisfying LibVLC's Xlib multi-threading requirement on X11 desktops.
    /// </summary>
    public static void InitialisePosixX11ThreadsIfRequired()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        try
        {
            int rc = PosixXInitThreads();
            CtsDiagnostics.Trace("CTS-VLC-X11", $"XInitThreads() initialised prior to XOpenDisplay (rc={rc}).");
        }
        catch (Exception ex)
        {
            CtsDiagnostics.Trace("CTS-VLC-X11", $"XInitThreads() skipped (Wayland or headless session): {ex.Message}");
        }
    }

    public static bool EnsureInitialised()
    {
        if (_probed)
        {
            return _vlcInstance != IntPtr.Zero;
        }

        lock (InitLock)
        {
            if (_probed)
            {
                return _vlcInstance != IntPtr.Zero;
            }
            _probed = true;

            try
            {
                if (!TryLoadHostLibVlc(out _libHandle, out string resolvedPath))
                {
                    VersionBanner = "Host VLC Not Installed (Snapshot Fallback Active)";
                    CtsDiagnostics.Info("CTS-VLC", VersionBanner);
                    return false;
                }

                LoadedLibraryPath = resolvedPath;

                var getVer = Bind<VlcGetVersionFn>(_libHandle, "libvlc_get_version");
                string rawVer = Marshal.PtrToStringAnsi(getVer()) ?? "Unknown";
                VersionBanner = rawVer;

                int dotIdx = rawVer.IndexOf('.');
                if (dotIdx > 0 && int.TryParse(rawVer[..dotIdx], out int parsedMajor))
                {
                    MajorVersion = parsedMajor;
                }
                else
                {
                    MajorVersion = NativeLibrary.TryGetExport(_libHandle, "libvlc_media_player_stop_async", out _) ? 4 : 3;
                }

                var vlcNew = Bind<VlcNewFn>(_libHandle, "libvlc_new");
                _vlcRelease = Bind<VlcReleaseFn>(_libHandle, "libvlc_release");
                MediaAddOption = Bind<VlcMediaAddOptionFn>(_libHandle, "libvlc_media_add_option");
                MediaRelease = Bind<VlcMediaReleaseFn>(_libHandle, "libvlc_media_release");
                PlayerRelease = Bind<VlcPlayerReleaseFn>(_libHandle, "libvlc_media_player_release");
                PlayerPlay = Bind<VlcPlayerPlayFn>(_libHandle, "libvlc_media_player_play");
                PlayerSetPause = Bind<VlcPlayerSetPauseFn>(_libHandle, "libvlc_media_player_set_pause");
                PlayerSetRate = Bind<VlcPlayerSetRateFn>(_libHandle, "libvlc_media_player_set_rate");
                VideoSetCallbacks = Bind<VlcVideoSetCallbacksFn>(_libHandle, "libvlc_video_set_callbacks");
                VideoSetFormat = Bind<VlcVideoSetFormatFn>(_libHandle, "libvlc_video_set_format");

                if (MajorVersion >= 4)
                {
                    MediaNewLocationV4 = Bind<VlcMediaNewLocationV4Fn>(_libHandle, "libvlc_media_new_location");
                    PlayerNewFromMediaV4 = Bind<VlcPlayerNewFromMediaV4Fn>(_libHandle, "libvlc_media_player_new_from_media");
                    PlayerStopAsyncV4 = Bind<VlcPlayerStopAsyncV4Fn>(_libHandle, "libvlc_media_player_stop_async");
                }
                else
                {
                    MediaNewLocationV3 = Bind<VlcMediaNewLocationV3Fn>(_libHandle, "libvlc_media_new_location");
                    PlayerNewFromMediaV3 = Bind<VlcPlayerNewFromMediaV3Fn>(_libHandle, "libvlc_media_player_new_from_media");
                    PlayerStopV3 = Bind<VlcPlayerStopV3Fn>(_libHandle, "libvlc_media_player_stop");
                }

                string[] initArgs =
                {
                    "--no-osd",
                    "--no-video-title-show",
                    "--no-stats",
                    "--no-sub-autodetect-file",
                    "--quiet"
                };

                IntPtr[] nativeArgv = new IntPtr[initArgs.Length];
                try
                {
                    for (int i = 0; i < initArgs.Length; i++)
                    {
                        nativeArgv[i] = Marshal.StringToCoTaskMemUTF8(initArgs[i]);
                    }

                    _vlcInstance = vlcNew(nativeArgv.Length, nativeArgv);
                }
                finally
                {
                    for (int i = 0; i < nativeArgv.Length; i++)
                    {
                        if (nativeArgv[i] != IntPtr.Zero)
                        {
                            Marshal.FreeCoTaskMem(nativeArgv[i]);
                        }
                    }
                }

                if (_vlcInstance == IntPtr.Zero)
                {
                    VersionBanner = $"Host LibVLC v{MajorVersion} found, but libvlc_new() returned NULL (check VLC plugins).";
                    CtsDiagnostics.Warn("CTS-VLC", VersionBanner);
                    return false;
                }

                CtsDiagnostics.Info("CTS-VLC",
                    $"Initialised BYO-Codec Host LibVLC v{MajorVersion} ({rawVer}) from '{resolvedPath}'.");
                return true;
            }
            catch (Exception ex)
            {
                VersionBanner = $"Host LibVLC load error: {ex.Message}";
                CtsDiagnostics.Warn("CTS-VLC", VersionBanner);
                _vlcInstance = IntPtr.Zero;
                return false;
            }
        }
    }

    internal static IntPtr CreateMediaFromLocation(string mrl)
    {
        if (_vlcInstance == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }
        return MajorVersion >= 4
            ? MediaNewLocationV4!(mrl)
            : MediaNewLocationV3!(_vlcInstance, mrl);
    }

    internal static IntPtr CreatePlayerFromMedia(IntPtr media)
    {
        if (_vlcInstance == IntPtr.Zero || media == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }
        return MajorVersion >= 4
            ? PlayerNewFromMediaV4!(_vlcInstance, media, IntPtr.Zero, IntPtr.Zero)
            : PlayerNewFromMediaV3!(media);
    }

    internal static void StopPlayer(IntPtr player)
    {
        if (player == IntPtr.Zero)
        {
            return;
        }
        if (MajorVersion >= 4)
        {
            PlayerStopAsyncV4!(player);
        }
        else
        {
            PlayerStopV3!(player);
        }
    }

    public static void Shutdown()
    {
        HostVlcPlayerSession.DrainPendingTeardowns(1500);
        lock (InitLock)
        {
            if (_vlcInstance != IntPtr.Zero && _vlcRelease != null)
            {
                CtsDiagnostics.Trace("CTS-VLC", "Releasing shared Host LibVLC instance...");
                _vlcRelease(_vlcInstance);
                _vlcInstance = IntPtr.Zero;
            }
        }
    }

    private static T Bind<T>(IntPtr lib, string exportName) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(lib, exportName));

    private static bool TryLoadHostLibVlc(out IntPtr handle, out string resolvedPath)
    {
        handle = IntPtr.Zero;
        resolvedPath = string.Empty;

        var candidates = new List<string>();

        string? envOverride = Environment.GetEnvironmentVariable("CTS_VLC_LIB_PATH")?.Trim();
        if (!string.IsNullOrEmpty(envOverride))
        {
            candidates.Add(envOverride);
        }

        if (OperatingSystem.IsWindows())
        {
            string vlcDir = string.Empty;
            try
            {
                using Microsoft.Win32.RegistryKey? key =
                    Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\VideoLAN\VLC");
                vlcDir = key?.GetValue("InstallDir") as string ?? string.Empty;
            }
            catch
            {
            }

            if (string.IsNullOrWhiteSpace(vlcDir))
            {
                string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                string defaultDir = Path.Combine(progFiles, "VideoLAN", "VLC");
                if (Directory.Exists(defaultDir))
                {
                    vlcDir = defaultDir;
                }
            }

            if (!string.IsNullOrWhiteSpace(vlcDir) && Directory.Exists(vlcDir))
            {
                SetDllDirectory(vlcDir);
                string curPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
                if (!curPath.Contains(vlcDir, StringComparison.OrdinalIgnoreCase))
                {
                    Environment.SetEnvironmentVariable("PATH", $"{vlcDir};{curPath}");
                }

                // Pre-load libvlccore.dll from the same folder so Windows resolves plugins cleanly
                string coreDll = Path.Combine(vlcDir, "libvlccore.dll");
                if (File.Exists(coreDll))
                {
                    NativeLibrary.TryLoad(coreDll, out _);
                }

                candidates.Add(Path.Combine(vlcDir, "libvlc.dll"));
            }

            candidates.Add("libvlc.dll");
        }
        else if (OperatingSystem.IsMacOS())
        {
            candidates.Add("/Applications/VLC.app/Contents/MacOS/lib/libvlc.dylib");
            candidates.Add("libvlc.dylib");
        }
        else
        {
            // Gentoo Linux (libvlc.so.12 / .so.5) & standard multiarch paths
            candidates.Add("/usr/lib64/libvlc.so.12");
            candidates.Add("/usr/lib64/libvlc.so.5");
            candidates.Add("/usr/lib64/libvlc.so");
            candidates.Add("/usr/lib/x86_64-linux-gnu/libvlc.so.12");
            candidates.Add("/usr/lib/x86_64-linux-gnu/libvlc.so.5");
            candidates.Add("libvlc.so.12");
            candidates.Add("libvlc.so.5");
            candidates.Add("libvlc.so");
        }

        foreach (string candidate in candidates)
        {
            CtsDiagnostics.Trace("CTS-VLC-PROBE", $"Probing host LibVLC candidate: '{candidate}'");
            if (NativeLibrary.TryLoad(candidate, out handle) && handle != IntPtr.Zero)
            {
                resolvedPath = candidate;
                return true;
            }
        }

        return false;
    }
}
// ==============================================================================
// [LANDMARK END: SECTION_HOST_VLC_DYNAMIC_ABI_BINDER]
// ==============================================================================

// ==============================================================================
// [LANDMARK START: SECTION_HOST_VLC_DOUBLE_BUFFERED_PLAYER_SESSION]
// Lock-free UI frame blitter writing LibVLC BGRA frames into WriteableBitmap
// with async-drained native vmem teardown & compositor-safe bitmap disposal
// ==============================================================================
public sealed class HostVlcPlayerSession : IDisposable
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, HostVlcPlayerSession> InFlightTeardowns = new();
    private static long _nextTeardownId;
    private static readonly object ScratchLock = new();
    private static IntPtr _fallbackScratchBuffer;
    private const int FallbackScratchBytes = 1920 * 1088 * 4;

    private readonly int _width;
    private readonly int _height;
    private readonly int _strideBytes;
    private readonly int _totalBytes;
    private readonly object _frameSync = new();

    private IntPtr _nativeDecodeBuffer;
    private readonly byte[] _stagedFrameBytes;

    // Pinned delegate references kept rooted in InFlightTeardowns until native PlayerRelease finishes
    private readonly HostVlcEngine.VlcVideoLockCb _lockDelegate;
    private readonly HostVlcEngine.VlcVideoUnlockCb _unlockDelegate;
    private readonly HostVlcEngine.VlcVideoDisplayCb _displayDelegate;

    private IntPtr _player;
    private int _uiRenderQueued;
    private int _disposed;
    private bool _firstFrameSeen;

    public WriteableBitmap TargetBitmap { get; }
    public event Action? OnFrameUpdated;
    public event Action? OnFirstFrameRendered;

    private static IntPtr GetFallbackScratchBuffer()
    {
        IntPtr existing = Volatile.Read(ref _fallbackScratchBuffer);
        if (existing != IntPtr.Zero)
        {
            return existing;
        }

        lock (ScratchLock)
        {
            if (_fallbackScratchBuffer == IntPtr.Zero)
            {
                _fallbackScratchBuffer = Marshal.AllocHGlobal(FallbackScratchBytes);
            }
            return _fallbackScratchBuffer;
        }
    }

    public static void DrainPendingTeardowns(int maxWaitMs = 1500)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!InFlightTeardowns.IsEmpty && sw.ElapsedMilliseconds < maxWaitMs)
        {
            Thread.Sleep(25);
        }
    }

    // ==========================================================================
    // [LANDMARK START: SECTION_HOST_VLC_BGRA_SIMD_ALIGNED_SESSION]
    // Enforces 16-pixel SIMD stride alignment, CPU vmem decode & explicit BGRA
    // ==========================================================================
    public HostVlcPlayerSession(int renderWidth = 960, int renderHeight = 540)
    {
        int alignedW = ((Math.Clamp(renderWidth, 160, 1920) + 15) / 16) * 16;
        int alignedH = (Math.Clamp(renderHeight, 90, 1080) / 2) * 2;

        _width = alignedW;
        _height = alignedH;
        _strideBytes = _width * 4;
        _totalBytes = _strideBytes * _height;

        _nativeDecodeBuffer = Marshal.AllocHGlobal(_totalBytes);
        _stagedFrameBytes = new byte[_totalBytes];

        TargetBitmap = new WriteableBitmap(
            new PixelSize(_width, _height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Opaque);

        _lockDelegate = OnVlcLockBuffer;
        _unlockDelegate = OnVlcUnlockBuffer;
        _displayDelegate = OnVlcDisplayFrame;
    }

    public bool StartLoopbackStream(
        string loopbackUrl,
        int networkCachingMs = 1200,
        bool muteAudio = true,
        float initialRate = 1.0f)
    {
        if (Volatile.Read(ref _disposed) != 0 || !HostVlcEngine.IsAvailable)
        {
            return false;
        }

        Stop();
        _firstFrameSeen = false;

        IntPtr media = HostVlcEngine.CreateMediaFromLocation(loopbackUrl);
        if (media == IntPtr.Zero)
        {
            CtsDiagnostics.Warn("CTS-VLC-SESSION", "libvlc_media_new_location returned NULL.");
            return false;
        }

        try
        {
            HostVlcEngine.MediaAddOption!(media, $":network-caching={Math.Clamp(Math.Max(networkCachingMs, 900), 300, 5000)}");
            HostVlcEngine.MediaAddOption!(media, ":clock-jitter=0");
            HostVlcEngine.MediaAddOption!(media, ":clock-synchro=0");

            // Decode directly in CPU RAM for vmem callbacks (avoids Mesa VA-API NV12 readback shifts)
            HostVlcEngine.MediaAddOption!(
                media,
                HostVlcEngine.MajorVersion >= 4 ? ":dec-dev=none" : ":avcodec-hw=none");

            if (muteAudio)
            {
                HostVlcEngine.MediaAddOption!(media, ":no-audio");
            }

            _player = HostVlcEngine.CreatePlayerFromMedia(media);
        }
        finally
        {
            HostVlcEngine.MediaRelease!(media);
        }

        if (_player == IntPtr.Zero)
        {
            CtsDiagnostics.Warn("CTS-VLC-SESSION", "libvlc_media_player_new_from_media returned NULL.");
            return false;
        }

        HostVlcEngine.VideoSetCallbacks!(_player, _lockDelegate, _unlockDelegate, _displayDelegate, IntPtr.Zero);
        HostVlcEngine.VideoSetFormat!(_player, "BGRA", (uint)_width, (uint)_height, (uint)_strideBytes);

        int playRc = HostVlcEngine.PlayerPlay!(_player);
        if (playRc != 0)
        {
            CtsDiagnostics.Warn("CTS-VLC-SESSION", $"libvlc_media_player_play failed (rc={playRc}).");
            Stop();
            return false;
        }

        if (Math.Abs(initialRate - 1.0f) > 0.01f)
        {
            HostVlcEngine.PlayerSetRate!(_player, initialRate);
        }

        return true;
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_HOST_VLC_BGRA_SIMD_ALIGNED_SESSION]
    // ==========================================================================

    public void SetPaused(bool paused)
    {
        IntPtr mp = Volatile.Read(ref _player);
        if (mp != IntPtr.Zero && Volatile.Read(ref _disposed) == 0)
        {
            HostVlcEngine.PlayerSetPause!(mp, paused ? 1 : 0);
        }
    }

    public void SetRate(float rate)
    {
        IntPtr mp = Volatile.Read(ref _player);
        if (mp != IntPtr.Zero && Volatile.Read(ref _disposed) == 0)
        {
            HostVlcEngine.PlayerSetRate!(mp, Math.Clamp(rate, 0.25f, 8.0f));
        }
    }

    public void Stop()
    {
        IntPtr mp = Interlocked.Exchange(ref _player, IntPtr.Zero);
        if (mp != IntPtr.Zero)
        {
            HostVlcEngine.StopPlayer(mp);
            HostVlcEngine.PlayerRelease!(mp);
        }
    }

    private IntPtr OnVlcLockBuffer(IntPtr opaque, IntPtr planes)
    {
        // LibVLC's vmem.c writes decoded pixels into planes[0] without a NULL check;
        // always supply a valid writable buffer even during async stop wind-down.
        IntPtr buf = Volatile.Read(ref _nativeDecodeBuffer);
        Marshal.WriteIntPtr(planes, 0, buf != IntPtr.Zero ? buf : GetFallbackScratchBuffer());
        return IntPtr.Zero;
    }

    private void OnVlcUnlockBuffer(IntPtr opaque, IntPtr picture, IntPtr planes)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        IntPtr buf = Volatile.Read(ref _nativeDecodeBuffer);
        if (buf == IntPtr.Zero)
        {
            return;
        }

        lock (_frameSync)
        {
            if (Volatile.Read(ref _disposed) == 0 && _nativeDecodeBuffer != IntPtr.Zero)
            {
                Marshal.Copy(_nativeDecodeBuffer, _stagedFrameBytes, 0, _totalBytes);
            }
        }
    }

    private void OnVlcDisplayFrame(IntPtr opaque, IntPtr picture)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _uiRenderQueued, 1, 0) == 0)
        {
            Dispatcher.UIThread.Post(BlitStagedFrameToAvalonia);
        }
    }

    private void BlitStagedFrameToAvalonia()
    {
        Interlocked.Exchange(ref _uiRenderQueued, 0);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            using (ILockedFramebuffer fb = TargetBitmap.Lock())
            {
                lock (_frameSync)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        return;
                    }

                    if (fb.RowBytes == _strideBytes)
                    {
                        Marshal.Copy(_stagedFrameBytes, 0, fb.Address, _totalBytes);
                    }
                    else
                    {
                        int copyRowBytes = Math.Min(_strideBytes, fb.RowBytes);
                        for (int y = 0; y < _height; y++)
                        {
                            Marshal.Copy(
                                _stagedFrameBytes,
                                y * _strideBytes,
                                IntPtr.Add(fb.Address, y * fb.RowBytes),
                                copyRowBytes);
                        }
                    }
                }
            }
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (!_firstFrameSeen)
        {
            _firstFrameSeen = true;
            OnFirstFrameRendered?.Invoke();
        }

        OnFrameUpdated?.Invoke();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        OnFrameUpdated = null;
        OnFirstFrameRendered = null;

        long teardownId = Interlocked.Increment(ref _nextTeardownId);
        InFlightTeardowns[teardownId] = this;
        IntPtr mp = Interlocked.Exchange(ref _player, IntPtr.Zero);
        WriteableBitmap bitmapToDispose = TargetBitmap;

        _ = Task.Run(async () =>
        {
            try
            {
                if (mp != IntPtr.Zero)
                {
                    CtsDiagnostics.Trace("CTS-VLC-SESSION", $"Stopping native LibVLC player handle (teardown={teardownId})...");
                    HostVlcEngine.StopPlayer(mp);
                    HostVlcEngine.PlayerRelease!(mp);
                    // Grace window for LibVLC 4 stop_async vmem worker drain prior to FreeHGlobal
                    await Task.Delay(600).ConfigureAwait(false);
                }
                else
                {
                    await Task.Delay(350).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                CtsDiagnostics.Warn("CTS-VLC-SESSION", $"Native player teardown warning: {ex.Message}");
            }
            finally
            {
                IntPtr buf = Interlocked.Exchange(ref _nativeDecodeBuffer, IntPtr.Zero);
                if (buf != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(buf);
                }

                InFlightTeardowns.TryRemove(teardownId, out _);

                // Dispose WriteableBitmap on UI thread only after Avalonia's compositor has committed the detached frame
                Dispatcher.UIThread.Post(() =>
                {
                    try
                    {
                        bitmapToDispose.Dispose();
                    }
                    catch
                    {
                    }
                });
            }
        });
    }
}
// ==============================================================================
// [LANDMARK END: SECTION_HOST_VLC_DOUBLE_BUFFERED_PLAYER_SESSION]
// ==============================================================================

// ==============================================================================
// [LANDMARK START: SECTION_CTS_STREAM_TILE_CONTROL]
// Reusable Avalonia stream tile supporting live/archive loopback mTLS streaming,
// zero-drop multi-monitor tear-off transfer, OSSC/OSVMS feeds & snapshot fallback
// ==============================================================================
public sealed class CtsStreamTileControl : Border
{
    private readonly DaemonGatewayClient _api;
    private readonly Image _videoImage;
    private readonly TextBlock _statusBadgeText;
    private readonly Border _loadingOverlay;
    private readonly Button _monitorCycleBtn;
    private readonly int _renderWidth;
    private readonly int _renderHeight;
    private readonly int _cachingMs;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private HostVlcPlayerSession? _vlcSession;
    private string _activeTicketId = string.Empty;
    private string _activeStreamEndpoint = string.Empty;
    private string _streamEndpoint = string.Empty;
    private string _snapshotEndpoint = string.Empty;
    private readonly bool _preferSnapshotOnly;
    private volatile bool _isAttachedToTree;
    private int _treeStateGen;
    private int _snapshotInFlight;
    private float _currentRate = 1.0f;

    public string SourceId { get; }
    public string SourceTitle { get; }
    public event Action<CtsStreamTileControl>? OnTileDoubleClicked;
    public event Action? OnStreamFirstFrame;

    public CtsStreamTileControl(
        DaemonGatewayClient api,
        string sourceId,
        string title,
        string subtitle,
        string streamEndpoint,
        string snapshotEndpoint,
        bool isRecording = false,
        int renderWidth = 854,
        int renderHeight = 480,
        int cachingMs = 450,
        bool preferSnapshotOnly = false,
        string? controlActionPrefix = null)
    {
        _api = api;
        SourceId = sourceId;
        SourceTitle = title;
        _streamEndpoint = streamEndpoint;
        _snapshotEndpoint = snapshotEndpoint;
        _renderWidth = renderWidth;
        _renderHeight = renderHeight;
        _cachingMs = cachingMs;
        _preferSnapshotOnly = preferSnapshotOnly;

        Background = Brushes.Black;
        BorderBrush = Brush.Parse("#334155");
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(6);
        ClipToBounds = true;

        _videoImage = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };

        _statusBadgeText = new TextBlock
        {
            Text = "CONNECTING...",
            FontSize = 10,
            FontWeight = FontWeight.Bold,
            FontFamily = new FontFamily("Consolas, Monospace"),
            Foreground = Brush.Parse("#d4af37")
        };

        _loadingOverlay = new Border
        {
            Background = Brush.Parse("#B0090e1a"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 8),
            Child = _statusBadgeText
        };

        var topLeftHud = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        topLeftHud.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = FontWeight.Bold,
            Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center
        });

        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            topLeftHud.Children.Add(new TextBlock
            {
                Text = subtitle,
                FontSize = 10,
                FontFamily = new FontFamily("Consolas, Monospace"),
                Foreground = Brush.Parse("#94a3b8"),
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        if (isRecording)
        {
            topLeftHud.Children.Add(new Border
            {
                Background = Brush.Parse("#dc2626"),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(5, 1),
                Child = new TextBlock
                {
                    Text = "● REC",
                    FontSize = 9,
                    FontWeight = FontWeight.Black,
                    Foreground = Brushes.White
                }
            });
        }

        var hudBanner = new Border
        {
            Background = Brush.Parse("#B8090e1a"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 4),
            Margin = new Thickness(8),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Child = topLeftHud
        };

        _monitorCycleBtn = new Button
        {
            IsVisible = false,
            FontSize = 10,
            FontWeight = FontWeight.Bold,
            FontFamily = new FontFamily("Consolas, Monospace"),
            Padding = new Thickness(8, 4),
            Margin = new Thickness(8),
            CornerRadius = new CornerRadius(4),
            Background = Brush.Parse("#D00f172a"),
            BorderBrush = Brush.Parse("#d4af37"),
            BorderThickness = new Thickness(1),
            Foreground = Brush.Parse("#d4af37"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top
        };

        var surfaceGrid = new Grid();
        surfaceGrid.Children.Add(_videoImage);
        surfaceGrid.Children.Add(_loadingOverlay);
        surfaceGrid.Children.Add(hudBanner);
        surfaceGrid.Children.Add(_monitorCycleBtn);

        if (!string.IsNullOrWhiteSpace(controlActionPrefix))
        {
            var ctrlBar = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Margin = new Thickness(8),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom
            };

            string cleanPrefix = controlActionPrefix.TrimEnd('/');
            foreach (var (cmd, lbl) in new[]
            {
                ("left", "◀"),
                ("up", "▲"),
                ("down", "▼"),
                ("right", "▶"),
                ("zoom_in", "＋"),
                ("zoom_out", "－")
            })
            {
                var btn = new Button
                {
                    Content = lbl,
                    FontSize = 11,
                    Padding = new Thickness(7, 3),
                    Background = Brush.Parse("#CC1e293b"),
                    Foreground = Brushes.White
                };
                string capturedCmd = cmd;
                btn.Click += async (_, _) =>
                {
                    try
                    {
                        CtsDiagnostics.Trace("CTS-STREAM-TILE", $"Dispatching stream control '{capturedCmd}' on {SourceId}");
                        await _api.PostJsonAsync($"{cleanPrefix}/{capturedCmd}", new { });
                        if (_preferSnapshotOnly || !HostVlcEngine.IsAvailable)
                        {
                            await RefreshSnapshotFallbackAsync();
                        }
                    }
                    catch (Exception ex)
                    {
                        CtsDiagnostics.Warn("CTS-STREAM-TILE", $"Control command warning ({SourceId}): {ex.Message}");
                    }
                };
                ctrlBar.Children.Add(btn);
            }
            surfaceGrid.Children.Add(ctrlBar);
        }

        Child = surfaceGrid;

        PointerPressed += (_, e) =>
        {
            if (e.ClickCount == 2 && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                e.Handled = true;
                OnTileDoubleClicked?.Invoke(this);
            }
        };

        AttachedToVisualTree += async (_, _) =>
        {
            _isAttachedToTree = true;
            Interlocked.Increment(ref _treeStateGen);

            try
            {
                // Seamless multi-monitor pop-out / re-dock fast path: keep live WriteableBitmap running uninterrupted
                if (_vlcSession != null &&
                    !string.IsNullOrWhiteSpace(_streamEndpoint) &&
                    string.Equals(_activeStreamEndpoint, _streamEndpoint, StringComparison.Ordinal))
                {
                    CtsDiagnostics.Trace("CTS-STREAM-TILE",
                        $"Re-attached active stream tile '{SourceTitle}' ({SourceId}) to new window without interruption.");
                    if (!ReferenceEquals(_videoImage.Source, _vlcSession.TargetBitmap))
                    {
                        _videoImage.Source = _vlcSession.TargetBitmap;
                    }
                    _videoImage.InvalidateVisual();
                    return;
                }

                if (!string.IsNullOrWhiteSpace(_streamEndpoint) || !string.IsNullOrWhiteSpace(_snapshotEndpoint))
                {
                    await ConnectOrRefreshAsync();
                }
            }
            catch (Exception ex)
            {
                CtsDiagnostics.Error("CTS-STREAM-TILE", $"AttachedToVisualTree error ({SourceId}): {ex.Message}");
            }
        };

        DetachedFromVisualTree += async (_, _) =>
        {
            _isAttachedToTree = false;
            int detachGen = Interlocked.Increment(ref _treeStateGen);

            try
            {
                // Allow 250ms for SduiFloatingTabWindow pop-out or MainWindow re-dock re-attachment
                await Task.Delay(250);
                if (_isAttachedToTree || Volatile.Read(ref _treeStateGen) != detachGen)
                {
                    return;
                }

                CtsDiagnostics.Trace("CTS-STREAM-TILE",
                    $"Tile '{SourceTitle}' ({SourceId}) remained detached; releasing mTLS stream session.");
                await StopAndReleaseTicketAsync();
            }
            catch (Exception ex)
            {
                CtsDiagnostics.Error("CTS-STREAM-TILE", $"DetachedFromVisualTree error ({SourceId}): {ex.Message}");
            }
        };
    }

    public async Task NavigateStreamAsync(string newRelativeStreamEndpoint, float playbackRate = 1.0f)
    {
        _streamEndpoint = newRelativeStreamEndpoint;
        _currentRate = playbackRate;
        CtsDiagnostics.Trace("CTS-STREAM-TILE", $"NavigateStreamAsync source={SourceId} endpoint={newRelativeStreamEndpoint} rate={playbackRate}");
        if (_isAttachedToTree)
        {
            await ConnectOrRefreshAsync();
        }
    }

    public void SetPaused(bool paused) => _vlcSession?.SetPaused(paused);

    public void SetPlaybackRate(float rate)
    {
        _currentRate = rate;
        _vlcSession?.SetRate(rate);
    }

    public async Task ConnectOrRefreshAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            if (_preferSnapshotOnly && _videoImage.Source != null)
            {
                if (_isAttachedToTree)
                {
                    await RefreshSnapshotFallbackAsync();
                }
                return;
            }

            await StopAndReleaseTicketCoreLockedAsync();

            if (!_isAttachedToTree)
            {
                return;
            }

            string targetStream = _streamEndpoint;
            if (!_preferSnapshotOnly && !string.IsNullOrWhiteSpace(targetStream) && HostVlcEngine.IsAvailable)
            {
                _loadingOverlay.IsVisible = true;
                _statusBadgeText.Text = "OPENING mTLS STREAM...";
                _statusBadgeText.Foreground = Brush.Parse("#d4af37");

                CtsDiagnostics.Trace("CTS-STREAM-TILE", $"Minting loopback mTLS stream ticket for source={SourceId} ({targetStream})");
                DaemonGatewayClient.MediaStreamLease lease = await _api.MintMediaStreamAsync(targetStream);
                if (!lease.Success)
                {
                    _statusBadgeText.Text = lease.ErrorMessage ?? "STREAM TICKET REJECTED";
                    _statusBadgeText.Foreground = Brush.Parse("#ef4444");
                    return;
                }

                // If the tile was permanently detached while awaiting daemon IPC, revoke immediately
                if (!_isAttachedToTree)
                {
                    await _api.RevokeMediaStreamTicketAsync(lease.TicketId);
                    return;
                }

                var session = new HostVlcPlayerSession(_renderWidth, _renderHeight);
                _activeTicketId = lease.TicketId;
                _activeStreamEndpoint = targetStream;
                _vlcSession = session;
                _videoImage.Source = session.TargetBitmap;

                session.OnFirstFrameRendered += () =>
                {
                    _loadingOverlay.IsVisible = false;
                    OnStreamFirstFrame?.Invoke();
                };
                session.OnFrameUpdated += () => _videoImage.InvalidateVisual();

                bool started = session.StartLoopbackStream(
                    lease.LoopbackUrl,
                    networkCachingMs: _cachingMs,
                    muteAudio: true,
                    initialRate: _currentRate);

                if (!started)
                {
                    _statusBadgeText.Text = "VLC STREAM INIT FAILED";
                    _statusBadgeText.Foreground = Brush.Parse("#ef4444");
                }
                return;
            }

            await RefreshSnapshotFallbackAsync();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public void ConfigureMonitorCycleButton(
        IReadOnlyList<(int DisplayId, string Label, string SnapshotEndpoint)> options,
        int initialIndex = 0)
    {
        if (options == null || options.Count <= 1)
        {
            _monitorCycleBtn.IsVisible = false;
            return;
        }

        int currentIdx = Math.Clamp(initialIndex, 0, options.Count - 1);
        _monitorCycleBtn.Content = $"🖥 {options[currentIdx].Label}";
        _monitorCycleBtn.IsVisible = true;

        _monitorCycleBtn.Click += async (_, e) =>
        {
            e.Handled = true;
            currentIdx = (currentIdx + 1) % options.Count;
            var picked = options[currentIdx];
            _monitorCycleBtn.Content = $"🖥 {picked.Label}";
            _snapshotEndpoint = picked.SnapshotEndpoint;
            await RefreshSnapshotFallbackAsync();
        };
    }

    public async Task RefreshSnapshotFallbackAsync()
    {
        string baseTarget = !string.IsNullOrWhiteSpace(_snapshotEndpoint) ? _snapshotEndpoint : _streamEndpoint;
        if (string.IsNullOrWhiteSpace(baseTarget))
        {
            _loadingOverlay.IsVisible = true;
            _statusBadgeText.Text = "AWAITING FEED SELECTION";
            _statusBadgeText.Foreground = Brush.Parse("#94a3b8");
            return;
        }

        if (Interlocked.CompareExchange(ref _snapshotInFlight, 1, 0) != 0)
        {
            return;
        }

        try
        {
            bool hasExistingFrame = _videoImage.Source != null;
            if (!hasExistingFrame)
            {
                _loadingOverlay.IsVisible = true;
                _statusBadgeText.Text = "FETCHING SNAPSHOT...";
                _statusBadgeText.Foreground = Brush.Parse("#d4af37");
            }

            int cbIdx = baseTarget.IndexOf("?cb=", StringComparison.OrdinalIgnoreCase);
            if (cbIdx < 0) cbIdx = baseTarget.IndexOf("&cb=", StringComparison.OrdinalIgnoreCase);
            string cleanBase = cbIdx >= 0 ? baseTarget[..cbIdx] : baseTarget;
            char sep = cleanBase.Contains('?') ? '&' : '?';
            string target = $"{cleanBase}{sep}cb={Environment.TickCount64}";

            GatewayApiResult res = await _api.GetAsync(target, silentPoll: true);
            if (!res.IsSuccess || res.RawBytes.Length == 0)
            {
                if (_videoImage.Source == null)
                {
                    _loadingOverlay.IsVisible = true;
                    _statusBadgeText.Text = $"OFFLINE (HTTP {res.StatusCode})";
                    _statusBadgeText.Foreground = Brush.Parse("#ef4444");
                }
                return;
            }

            byte[] imgBytes = res.ContentType.Contains("image/", StringComparison.OrdinalIgnoreCase)
                ? res.RawBytes
                : Convert.FromBase64String(DaemonGatewayClient.ExtractJsonField(res.BodyText, "image_b64") ?? string.Empty);

            if (imgBytes.Length > 0)
            {
                using var ms = new MemoryStream(imgBytes);
                var bmp = new Bitmap(ms);
                Bitmap? prevBmp = !ReferenceEquals(_videoImage.Source, _vlcSession?.TargetBitmap)
                    ? (_videoImage.Source as Bitmap)
                    : null;
                _videoImage.Source = bmp;
                _loadingOverlay.IsVisible = false;
                prevBmp?.Dispose();
            }
        }
        catch (Exception ex)
        {
            if (_videoImage.Source == null)
            {
                _loadingOverlay.IsVisible = true;
                _statusBadgeText.Text = "SNAPSHOT DECODE ERROR";
                _statusBadgeText.Foreground = Brush.Parse("#ef4444");
            }
            CtsDiagnostics.Warn("CTS-STREAM-SNAP", $"Snapshot fallback decode error: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _snapshotInFlight, 0);
        }
    }

    public bool TrySaveCurrentFramePng(Stream destination)
    {
        Bitmap? bmp = _vlcSession?.TargetBitmap ?? (_videoImage.Source as Bitmap);
        if (bmp == null)
        {
            return false;
        }
        bmp.Save(destination);
        return true;
    }

    public async Task StopAndReleaseTicketAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            await StopAndReleaseTicketCoreLockedAsync();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task StopAndReleaseTicketCoreLockedAsync()
    {
        HostVlcPlayerSession? oldSession = _vlcSession;
        _vlcSession = null;
        _activeStreamEndpoint = string.Empty;

        // CRITICAL: Detach Image.Source BEFORE disposing HostVlcPlayerSession so Avalonia's
        // background Render Thread never reads a disposed WriteableBitmap surface.
        if (oldSession != null)
        {
            _videoImage.Source = null;
            _videoImage.InvalidateVisual();
            oldSession.Dispose();
        }

        if (!string.IsNullOrEmpty(_activeTicketId))
        {
            string ticketToRevoke = _activeTicketId;
            _activeTicketId = string.Empty;
            await _api.RevokeMediaStreamTicketAsync(ticketToRevoke);
        }
    }
}
// ==============================================================================
// [LANDMARK END: SECTION_CTS_STREAM_TILE_CONTROL]
// ==============================================================================
