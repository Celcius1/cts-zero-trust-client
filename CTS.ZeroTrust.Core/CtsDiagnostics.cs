// ==============================================================================
// CTS ZERO TRUST ENGINE (ZTE) - CONDITIONAL DEBUG & ROUTINE TRACING
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================

using System;

namespace CTS.ZeroTrust.Core;

/// <summary>
/// Centralised step-by-step routine tracer governed by the DEBUG environment
/// variable (read once at process startup; never polled inside loops).
/// </summary>
public static class CtsDiagnostics
{
    // Read DEBUG once at class initialisation to avoid repeated getenv syscalls
    public static readonly bool IsDebugEnabled = ParseBootDebugFlag();

    // Optional sink allowing Avalonia's F12 DebugOverlay to subscribe to trace lines
    public static event Action<string>? OnLogEmitted;

    private static readonly object SyncLock = new();

    private static bool ParseBootDebugFlag()
    {
        string? raw = Environment.GetEnvironmentVariable("DEBUG")?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
#if DEBUG
            return true;
#else
            return false;
#endif
        }

        return raw.Equals("true", StringComparison.OrdinalIgnoreCase) ||
               raw.Equals("1", StringComparison.Ordinal) ||
               raw.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    public static void Trace(string component, string message)
    {
        if (!IsDebugEnabled)
        {
            return;
        }
        Emit("DEBUG", component, message, isError: false);
    }

    public static void Info(string component, string message) =>
        Emit("INFO", component, message, isError: false);

    public static void Warn(string component, string message) =>
        Emit("WARN", component, message, isError: true);

    public static void Error(string component, string message) =>
        Emit("ERROR", component, message, isError: true);

    private static void Emit(string level, string component, string message, bool isError)
    {
        string formatted = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] [{component}] {message}";
        lock (SyncLock)
        {
            if (isError)
            {
                Console.Error.WriteLine(formatted);
            }
            else
            {
                Console.Out.WriteLine(formatted);
            }
        }

        OnLogEmitted?.Invoke(formatted);
    }
}