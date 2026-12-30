// ==============================================================================
// CTS ZERO TRUST ENGINE - CROSS-PLATFORM KERNEL & HANDLE ANTI-TAMPER GUARD
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using CTS.ZeroTrust.Core;
using Microsoft.Win32.SafeHandles;

namespace CTS.ZeroTrust.Daemon.Services;

internal sealed class VaultKernelLock : IDisposable
{
    // Linux 64-bit ext4/xfs/btrfs inode immutable flags (<linux/fs.h>)
    private const ulong LinuxFsIocGetFlags = 0x80086601UL;
    private const ulong LinuxFsIocSetFlags = 0x40086602UL;
    private const long LinuxFsImmutableFl = 0x00000010L;

    // macOS BSD chflags (<sys/stat.h>)
    private const uint MacUfImmutable = 0x00000002U;
    private const uint MacSfImmutable = 0x00020000U;

    private readonly object _winHandleSync = new();
    private readonly Dictionary<string, FileStream> _windowsHeldLocks = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _isImmutableActive;

    public bool IsImmutableActive => _isImmutableActive;

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int LinuxIoctl(SafeFileHandle fd, ulong request, ref long flags);

    [DllImport("libc", EntryPoint = "chflags", SetLastError = true)]
    private static extern int MacChflags([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint flags);

    public void EngageLocks(params string[] paths)
    {
        bool anyLocked = false;

        foreach (string path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                continue;
            }

            if (OperatingSystem.IsWindows())
            {
                anyLocked |= AcquireWindowsExclusiveReadSentinel(path);
            }
            else if (OperatingSystem.IsLinux())
            {
                anyLocked |= SetLinuxImmutableFlag(path, enable: true);
            }
            else if (OperatingSystem.IsMacOS())
            {
                anyLocked |= SetMacImmutableFlag(path, enable: true);
            }
        }

        _isImmutableActive = anyLocked;
    }

    public void ReleaseForAuthorisedMutation(params string[] paths)
    {
        if (OperatingSystem.IsWindows())
        {
            ReleaseWindowsSentinels(paths);
            return;
        }

        foreach (string path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                continue;
            }

            if (OperatingSystem.IsLinux())
            {
                SetLinuxImmutableFlag(path, enable: false);
            }
            else if (OperatingSystem.IsMacOS())
            {
                SetMacImmutableFlag(path, enable: false);
            }
        }

        _isImmutableActive = false;
    }

    private bool AcquireWindowsExclusiveReadSentinel(string path)
    {
        lock (_winHandleSync)
        {
            if (_windowsHeldLocks.ContainsKey(path))
            {
                return true;
            }

            try
            {
                // FileShare.Read blocks external write, truncate, rename, and delete handles
                var sentinel = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                _windowsHeldLocks[path] = sentinel;
                return true;
            }
            catch (Exception ex)
            {
                CtsDiagnostics.Trace("CTS-TAMPER", $"Windows sentinel lock skipped on '{path}': {ex.Message}");
                return false;
            }
        }
    }

    private void ReleaseWindowsSentinels(IEnumerable<string> paths)
    {
        lock (_winHandleSync)
        {
            foreach (string p in paths)
            {
                if (_windowsHeldLocks.Remove(p, out FileStream? stream))
                {
                    stream.Dispose();
                }
            }
        }
    }

    private static bool SetLinuxImmutableFlag(string path, bool enable)
    {
        try
        {
            using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            long flags = 0;
            if (LinuxIoctl(handle, LinuxFsIocGetFlags, ref flags) != 0)
            {
                return false;
            }

            long desired = enable
                ? (flags | LinuxFsImmutableFl)
                : (flags & ~LinuxFsImmutableFl);

            if (desired == flags)
            {
                return true;
            }

            return LinuxIoctl(handle, LinuxFsIocSetFlags, ref desired) == 0;
        }
        catch (Exception ex)
        {
            CtsDiagnostics.Trace("CTS-TAMPER", $"Linux FS_IMMUTABLE_FL ({enable}) skipped on '{path}': {ex.Message}");
            return false;
        }
    }

    private static bool SetMacImmutableFlag(string path, bool enable)
    {
        try
        {
            uint flags = enable ? (MacSfImmutable | MacUfImmutable) : 0U;
            return MacChflags(path, flags) == 0;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        // Note: On Linux/macOS, disk inode immutable flags intentionally remain active
        // across service stops and reboots; only in-process Windows handles are closed.
        lock (_winHandleSync)
        {
            foreach (FileStream fs in _windowsHeldLocks.Values)
            {
                fs.Dispose();
            }
            _windowsHeldLocks.Clear();
        }
    }
}