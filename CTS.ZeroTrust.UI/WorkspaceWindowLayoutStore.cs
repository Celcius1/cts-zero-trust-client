// ==============================================================================
// CTS ZERO TRUST ENGINE - MULTI-MONITOR WORKSPACE TAB GEOMETRY STORE
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================
// ZERO-TRUST NOTE:
// Persists strictly non-sensitive window pixel geometry keyed by (app_id, tab_key).
// Zero business records, session tokens, or user identities are written to disk.
// ==============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using CTS.ZeroTrust.Core;

namespace CTS.ZeroTrust.UI;

// ==============================================================================
// [LANDMARK START: SECTION_MULTIMONITOR_LAYOUT_STORE]
// Multi-monitor virtual desktop coordinate persistence & secondary-screen probe
// ==============================================================================
public sealed class SavedTabWindowPlacement
{
    [JsonPropertyName("app_id")]
    public string AppId { get; set; } = string.Empty;

    [JsonPropertyName("tab_key")]
    public string TabKey { get; set; } = string.Empty;

    [JsonPropertyName("is_popped_out")]
    public bool IsPoppedOut { get; set; }

    [JsonPropertyName("x")]
    public int X { get; set; }

    [JsonPropertyName("y")]
    public int Y { get; set; }

    [JsonPropertyName("width")]
    public double Width { get; set; } = 1040;

    [JsonPropertyName("height")]
    public double Height { get; set; } = 740;

    [JsonPropertyName("is_maximised")]
    public bool IsMaximised { get; set; }
}

public sealed class WorkspaceLayoutEnvelope
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("vendor")]
    public string Vendor { get; set; } = "Cel-Tech-Serv Pty Ltd";

    [JsonPropertyName("windows")]
    public Dictionary<string, SavedTabWindowPlacement> Windows { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class WorkspaceWindowLayoutStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true
    };

    private readonly object _syncLock = new();
    private readonly string _layoutFilePath;
    private WorkspaceLayoutEnvelope _cache;

    public WorkspaceWindowLayoutStore()
    {
        string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = AppContext.BaseDirectory;
        }

        string dir = Path.Combine(baseDir, "Cel-Tech-Serv", "ZTE");
        _layoutFilePath = Path.Combine(dir, "workspace_window_layout.json");
        _cache = LoadFromDiskSafe();
    }

    public static string MakeCompositeKey(string appId, string tabKey) =>
        $"{appId.Trim()}::{tabKey.Trim()}";

    public void SaveFloatingPlacement(
        string appId,
        string tabKey,
        int x,
        int y,
        double width,
        double height,
        bool isMaximised)
    {
        if (string.IsNullOrWhiteSpace(appId) || string.IsNullOrWhiteSpace(tabKey))
        {
            return;
        }

        string key = MakeCompositeKey(appId, tabKey);
        lock (_syncLock)
        {
            _cache.Windows[key] = new SavedTabWindowPlacement
            {
                AppId = appId,
                TabKey = tabKey,
                IsPoppedOut = true,
                X = x,
                Y = y,
                Width = Math.Clamp(width, 460, 4096),
                Height = Math.Clamp(height, 340, 2400),
                IsMaximised = isMaximised
            };
            PersistLocked();
        }
    }

    public void MarkTabDocked(string appId, string tabKey)
    {
        if (string.IsNullOrWhiteSpace(appId) || string.IsNullOrWhiteSpace(tabKey))
        {
            return;
        }

        string key = MakeCompositeKey(appId, tabKey);
        lock (_syncLock)
        {
            if (_cache.Windows.TryGetValue(key, out SavedTabWindowPlacement? existing))
            {
                existing.IsPoppedOut = false;
                PersistLocked();
                CtsDiagnostics.Trace("CTS-UI-MULTIMON", $"Marked tab '{key}' as docked in layout store.");
            }
        }
    }

    /// <summary>
    /// Checks whether a tab was saved as popped out AND whether its saved virtual-screen
    /// coordinates currently resolve to a connected secondary monitor distinct from MainWindow.
    /// </summary>
    public bool TryResolveAutoRestorePlacement(
        Window mainWindow,
        string appId,
        string tabKey,
        out SavedTabWindowPlacement restoredPlacement)
    {
        restoredPlacement = new SavedTabWindowPlacement();
        string key = MakeCompositeKey(appId, tabKey);

        SavedTabWindowPlacement? saved;
        lock (_syncLock)
        {
            if (!_cache.Windows.TryGetValue(key, out saved) || saved == null || !saved.IsPoppedOut)
            {
                return false;
            }
        }

        IReadOnlyList<Screen> allScreens = mainWindow.Screens.All;
        if (allScreens.Count < 2)
        {
            CtsDiagnostics.Trace("CTS-UI-MULTIMON",
                $"Skipping auto-popout for '{key}': single-monitor configuration detected ({allScreens.Count} screen).");
            return false;
        }

        Screen? mainScreen = mainWindow.Screens.ScreenFromWindow(mainWindow) ?? mainWindow.Screens.Primary;

        // Probe title-bar grab point inside the OS virtual desktop map
        var anchorPoint = new PixelPoint(saved.X + 80, saved.Y + 24);
        Screen? targetScreen = allScreens.FirstOrDefault(s => s.Bounds.Contains(anchorPoint))
                               ?? mainWindow.Screens.ScreenFromPoint(anchorPoint);

        if (targetScreen == null || !targetScreen.Bounds.Contains(anchorPoint))
        {
            CtsDiagnostics.Trace("CTS-UI-MULTIMON",
                $"Skipping auto-popout for '{key}': saved coordinates ({saved.X},{saved.Y}) do not match any connected monitor.");
            return false;
        }

        if (mainScreen != null && targetScreen.Bounds == mainScreen.Bounds)
        {
            CtsDiagnostics.Trace("CTS-UI-MULTIMON",
                $"Skipping auto-popout for '{key}': saved coordinates ({saved.X},{saved.Y}) resolve to MainWindow's current monitor.");
            return false;
        }

        restoredPlacement = ClampToScreenWorkingArea(saved, targetScreen);
        CtsDiagnostics.Info("CTS-UI-MULTIMON",
            $"Auto-restoring tab '{key}' onto secondary monitor [{targetScreen.Bounds}] at ({restoredPlacement.X},{restoredPlacement.Y}).");
        return true;
    }

    /// <summary>
    /// Computes initial window placement when an operator drags a tab to a drop PixelPoint
    /// or clicks the 1-click pop-out button on a tab header.
    /// </summary>
    public SavedTabWindowPlacement ComputeTearOffPlacement(
        Window mainWindow,
        string appId,
        string tabKey,
        PixelPoint? cursorDropScreenPoint,
        int cascadeIndex)
    {
        string key = MakeCompositeKey(appId, tabKey);
        SavedTabWindowPlacement? previous;
        lock (_syncLock)
        {
            _cache.Windows.TryGetValue(key, out previous);
        }

        double defaultWidth = previous != null ? Math.Clamp(previous.Width, 520, 1600) : 1040;
        double defaultHeight = previous != null ? Math.Clamp(previous.Height, 400, 1100) : 740;

        if (cursorDropScreenPoint.HasValue)
        {
            PixelPoint drop = cursorDropScreenPoint.Value;
            Screen? dropScreen = mainWindow.Screens.ScreenFromPoint(drop)
                                 ?? mainWindow.Screens.All.FirstOrDefault(s => s.Bounds.Contains(drop))
                                 ?? mainWindow.Screens.Primary;

            double scale = dropScreen is { Scaling: > 0 } ? dropScreen.Scaling : 1.0;
            int approxPixelW = (int)Math.Round(defaultWidth * scale);

            var raw = new SavedTabWindowPlacement
            {
                AppId = appId,
                TabKey = tabKey,
                IsPoppedOut = true,
                X = drop.X - (int)(approxPixelW * 0.35),
                Y = drop.Y - 18,
                Width = defaultWidth,
                Height = defaultHeight,
                IsMaximised = false
            };

            return dropScreen != null ? ClampToScreenWorkingArea(raw, dropScreen) : raw;
        }

        // 1-click pop-out button: reuse previous secondary-monitor slot if still active,
        // otherwise place onto the first connected secondary monitor (or cascade on primary).
        IReadOnlyList<Screen> screens = mainWindow.Screens.All;
        Screen? hostScreen = mainWindow.Screens.ScreenFromWindow(mainWindow) ?? mainWindow.Screens.Primary;

        if (previous != null)
        {
            var prevAnchor = new PixelPoint(previous.X + 80, previous.Y + 24);
            Screen? prevScreen = screens.FirstOrDefault(s => s.Bounds.Contains(prevAnchor));
            if (prevScreen != null && (screens.Count == 1 || hostScreen == null || prevScreen.Bounds != hostScreen.Bounds))
            {
                previous.IsPoppedOut = true;
                return ClampToScreenWorkingArea(previous, prevScreen);
            }
        }

        Screen? secondary = screens.FirstOrDefault(s => hostScreen == null || s.Bounds != hostScreen.Bounds)
                            ?? hostScreen;

        int offset = (cascadeIndex % 6) * 32;
        PixelRect work = secondary?.WorkingArea ?? new PixelRect(80, 80, 1280, 800);

        var candidate = new SavedTabWindowPlacement
        {
            AppId = appId,
            TabKey = tabKey,
            IsPoppedOut = true,
            X = work.X + 48 + offset,
            Y = work.Y + 48 + offset,
            Width = defaultWidth,
            Height = defaultHeight,
            IsMaximised = false
        };

        return secondary != null ? ClampToScreenWorkingArea(candidate, secondary) : candidate;
    }

    private static SavedTabWindowPlacement ClampToScreenWorkingArea(SavedTabWindowPlacement src, Screen screen)
    {
        PixelRect work = screen.WorkingArea;
        double scale = screen.Scaling > 0 ? screen.Scaling : 1.0;

        double maxLogicalW = Math.Max(480, (work.Width / scale) - 24);
        double maxLogicalH = Math.Max(360, (work.Height / scale) - 24);

        double clampedW = Math.Clamp(src.Width, 480, maxLogicalW);
        double clampedH = Math.Clamp(src.Height, 360, maxLogicalH);

        int pxW = (int)Math.Round(clampedW * scale);
        int maxRightX = Math.Max(work.X, work.Right - Math.Min(pxW, 220));
        int maxBottomY = Math.Max(work.Y, work.Bottom - 80);

        int clampedX = Math.Clamp(src.X, work.X, maxRightX);
        int clampedY = Math.Clamp(src.Y, work.Y, maxBottomY);

        return new SavedTabWindowPlacement
        {
            AppId = src.AppId,
            TabKey = src.TabKey,
            IsPoppedOut = true,
            X = clampedX,
            Y = clampedY,
            Width = clampedW,
            Height = clampedH,
            IsMaximised = src.IsMaximised
        };
    }

    private WorkspaceLayoutEnvelope LoadFromDiskSafe()
    {
        try
        {
            if (!File.Exists(_layoutFilePath))
            {
                return new WorkspaceLayoutEnvelope();
            }

            string json = File.ReadAllText(_layoutFilePath);
            return JsonSerializer.Deserialize<WorkspaceLayoutEnvelope>(json)
                   ?? new WorkspaceLayoutEnvelope();
        }
        catch (Exception ex)
        {
            CtsDiagnostics.Warn("CTS-UI-MULTIMON", $"Could not read window layout store (starting clean): {ex.Message}");
            return new WorkspaceLayoutEnvelope();
        }
    }

    private void PersistLocked()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_layoutFilePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tmp = $"{_layoutFilePath}.tmp.{Environment.ProcessId}";
            string json = JsonSerializer.Serialize(_cache, JsonOpts);
            File.WriteAllText(tmp, json);
            File.Move(tmp, _layoutFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            CtsDiagnostics.Warn("CTS-UI-MULTIMON", $"Failed persisting window layout store: {ex.Message}");
        }
    }
}
// ==============================================================================
// [LANDMARK END: SECTION_MULTIMONITOR_LAYOUT_STORE]
// ==============================================================================