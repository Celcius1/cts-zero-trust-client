// ==============================================================================
// CTS ZERO TRUST ENGINE - AGNOSTIC LIVE STREAM MATRIX & GAPLESS ARCHIVE WIDGETS
// Shared across OSVMS, Open Source Secure Central (OSSC) & ZTE SDUI Workspaces
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CTS.ZeroTrust.Core;

namespace CTS.ZeroTrust.UI;

// ==============================================================================
// [LANDMARK START: SECTION_CTS_STREAM_NODE_SUMMARY]
// Agnostic stream source model parsing both VMS cameras and OSSC remote nodes
// ==============================================================================
internal sealed class CtsStreamNodeSummary
{
    public string SourceId { get; init; } = string.Empty;
    public string Name { get; init; } = "Endpoint";
    public string EndpointAddress { get; init; } = string.Empty;
    public bool IsEnabled { get; init; }
    public string RecordingMode { get; init; } = "off";
}
// ==============================================================================
// [LANDMARK END: SECTION_CTS_STREAM_NODE_SUMMARY]
// ==============================================================================

// ==============================================================================
// [LANDMARK START: SECTION_SDUI_LIVE_STREAM_MATRIX_CONTROL]
// Dynamic Multi-Endpoint Live Stream Wall (1x1..4x4, Sub/Main & Double-Click Solo)
// ==============================================================================
public sealed class SduiLiveStreamMatrixControl : Border
{
    private readonly DaemonGatewayClient _api;
    private readonly string _inventoryEndpoint;
    private readonly string _liveStreamPrefix;
    private readonly string _snapshotPrefix;
    private readonly bool _preferSnapshotOnly;
    private readonly DispatcherTimer? _snapshotPollTimer;
    private sealed record EndpointMonitorSpec(int Id, string Name, int Width, int Height);

    private readonly UniformGrid _matrixGrid;
    private readonly TextBlock _emptyOrStatusText;
    private readonly ComboBox _displayModeCombo;
    private readonly ComboBox _gridSizeCombo;
    private readonly ComboBox _qualityCombo;

    private readonly SemaphoreSlim _reloadLock = new(1, 1);
    private int _pollTickInFlight;
    private string _lastMatrixSignature = string.Empty;
    private readonly List<CtsStreamTileControl> _activeTiles = new();
    private List<CtsStreamNodeSummary> _activeSources = new();
    private readonly Dictionary<string, List<EndpointMonitorSpec>> _nodeMonitors = new(StringComparer.OrdinalIgnoreCase);
    private string? _maximisedSourceId;

    public SduiLiveStreamMatrixControl(
        DaemonGatewayClient api,
        string inventoryEndpoint,
        string liveStreamPrefix,
        string snapshotPrefix,
        string headerTitle = "LIVE STREAM MATRIX",
        bool preferSnapshotOnly = false)
    {
        _api = api;
        _inventoryEndpoint = inventoryEndpoint.Trim();
        _liveStreamPrefix = liveStreamPrefix.TrimEnd('/');
        _snapshotPrefix = snapshotPrefix.TrimEnd('/');
        _preferSnapshotOnly = preferSnapshotOnly;

        if (_preferSnapshotOnly)
        {
            _snapshotPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            _snapshotPollTimer.Tick += async (_, _) =>
            {
                if (Interlocked.CompareExchange(ref _pollTickInFlight, 1, 0) != 0)
                {
                    return;
                }
                try
                {
                    foreach (CtsStreamTileControl t in _activeTiles.ToList())
                    {
                        await t.RefreshSnapshotFallbackAsync();
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _pollTickInFlight, 0);
                }
            };
        }

        Background = Brush.Parse("#1e293b");
        BorderBrush = Brush.Parse("#334155");
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(8);
        Padding = new Thickness(14);
        MinHeight = 560;

        bool vlcReady = HostVlcEngine.IsAvailable;
        var codecBadge = new Border
        {
            Background = Brush.Parse("#0f172a"),
            BorderBrush = Brush.Parse(vlcReady ? "#10b981" : "#f59e0b"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 4),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = vlcReady
                    ? $"BYO-CODEC: LibVLC v{HostVlcEngine.MajorVersion} Active"
                    : "SNAPSHOT FALLBACK (Install 64-bit VLC for Live Stream)",
                FontSize = 11,
                FontFamily = new FontFamily("Consolas, Monospace"),
                Foreground = Brush.Parse(vlcReady ? "#10b981" : "#f59e0b")
            }
        };

        _gridSizeCombo = new ComboBox
        {
            Width = 135,
            SelectedIndex = 0,
            ItemsSource = new[]
            {
                new ComboBoxItem { Content = "Grid: Auto", Tag = 0 },
                new ComboBoxItem { Content = "Grid: 1 × 1", Tag = 1 },
                new ComboBoxItem { Content = "Grid: 2 × 2", Tag = 2 },
                new ComboBoxItem { Content = "Grid: 3 × 3", Tag = 3 },
                new ComboBoxItem { Content = "Grid: 4 × 4", Tag = 4 }
            }
        };
        _gridSizeCombo.SelectionChanged += (_, _) =>
        {
            _maximisedSourceId = null;
            RebuildMatrixTiles();
        };

        _qualityCombo = new ComboBox
        {
            Width = 175,
            SelectedIndex = 0,
            ItemsSource = new[]
            {
                new ComboBoxItem { Content = "Sub-Stream (Matrix)", Tag = "sub" },
                new ComboBoxItem { Content = "Main Stream (HD)", Tag = "main" }
            }
        };
        _qualityCombo.SelectionChanged += (_, _) => RebuildMatrixTiles();

        var refreshBtn = new Button
        {
            Content = "↻ Refresh Feeds",
            Background = Brush.Parse("#3f5bca"),
            Foreground = Brushes.White,
            FontWeight = FontWeight.Bold,
            Padding = new Thickness(12, 6)
        };
        refreshBtn.Click += async (_, _) => await ReloadStreamInventoryAsync(forceReconnect: true);

        var toolbar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*, Auto"),
            Margin = new Thickness(0, 0, 0, 10)
        };

        string cleanTitle = string.IsNullOrWhiteSpace(headerTitle)
            ? "LIVE STREAM MATRIX"
            : headerTitle.Trim().ToUpperInvariant();

        var leftHeader = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = cleanTitle,
                    FontSize = 15,
                    FontWeight = FontWeight.Bold,
                    Foreground = Brush.Parse("#d4af37"),
                    VerticalAlignment = VerticalAlignment.Center
                },
                codecBadge
            }
        };

        _displayModeCombo = new ComboBox
        {
            Width = 185,
            SelectedIndex = 0,
            IsVisible = _preferSnapshotOnly,
            ItemsSource = new[]
            {
                new ComboBoxItem { Content = "Displays: Combined", Tag = "combined" },
                new ComboBoxItem { Content = "Displays: Split Monitors", Tag = "split" }
            }
        };
        _displayModeCombo.SelectionChanged += (_, _) =>
        {
            _maximisedSourceId = null;
            RebuildMatrixTiles();
        };

        var rightControls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _displayModeCombo, _qualityCombo, _gridSizeCombo, refreshBtn }
        };

        Grid.SetColumn(leftHeader, 0);
        Grid.SetColumn(rightControls, 1);
        toolbar.Children.Add(leftHeader);
        toolbar.Children.Add(rightControls);

        _matrixGrid = new UniformGrid
        {
            ColumnSpacing = 4,
            RowSpacing = 4,
            MinHeight = 480
        };

        _emptyOrStatusText = new TextBlock
        {
            Text = "Querying stream endpoint inventory over mTLS 1.3...",
            Foreground = Brush.Parse("#94a3b8"),
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var viewportBorder = new Border
        {
            Background = Brush.Parse("#050811"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(4),
            Child = new Grid
            {
                Children = { _matrixGrid, _emptyOrStatusText }
            }
        };

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto, *")
        };
        Grid.SetRow(toolbar, 0);
        Grid.SetRow(viewportBorder, 1);
        root.Children.Add(toolbar);
        root.Children.Add(viewportBorder);

        Child = root;

        Loaded += async (_, _) =>
        {
            await ReloadStreamInventoryAsync();
            _snapshotPollTimer?.Start();
        };
        DetachedFromVisualTree += (_, _) => _snapshotPollTimer?.Stop();
        AttachedToVisualTree += (_, _) =>
        {
            if (_activeTiles.Count > 0) _snapshotPollTimer?.Start();
        };
    }

    public async Task ReloadStreamInventoryAsync(bool forceReconnect = false)
    {
        await _reloadLock.WaitAsync();
        try
        {
            CtsDiagnostics.Trace("CTS-STREAM-UI", $"ReloadStreamInventoryAsync(endpoint={_inventoryEndpoint}, force={forceReconnect})");

            if (_activeTiles.Count == 0)
            {
                _emptyOrStatusText.Text = "Synchronising stream inventory...";
                _emptyOrStatusText.IsVisible = true;
            }

            GatewayApiResult res = await _api.GetAsync(_inventoryEndpoint, silentPoll: true);
            if (!res.IsSuccess)
            {
                if (_activeTiles.Count == 0)
                {
                    _emptyOrStatusText.Text = $"Unable to reach stream inventory endpoint (HTTP {res.StatusCode}).";
                }
                return;
            }

            List<CtsStreamNodeSummary> enabledNodes = ParseNodeInventory(res.BodyText).Where(n => n.IsEnabled).ToList();

            if (_preferSnapshotOnly)
            {
                foreach (CtsStreamNodeSummary node in enabledNodes)
                {
                    if (forceReconnect || !_nodeMonitors.ContainsKey(node.SourceId))
                    {
                        await ProbeNodeMonitorsAsync(node.SourceId);
                    }
                }
            }

            string nextSignature = string.Join(";", enabledNodes.Select(n =>
            {
                int mCount = _nodeMonitors.TryGetValue(n.SourceId, out var ml) ? ml.Count : 0;
                return $"{n.SourceId}|{n.Name}|{n.EndpointAddress}|{n.RecordingMode}|m{mCount}";
            }));

            // Keep existing tiles mounted when topology is unchanged; refresh snapshot frames in-place
            if (_activeTiles.Count > 0 &&
                string.Equals(_lastMatrixSignature, nextSignature, StringComparison.Ordinal))
            {
                if (forceReconnect && _preferSnapshotOnly)
                {
                    foreach (CtsStreamTileControl t in _activeTiles.ToList())
                    {
                        await t.RefreshSnapshotFallbackAsync();
                    }
                }
                return;
            }

            _lastMatrixSignature = nextSignature;
            _activeSources = enabledNodes;
            RebuildMatrixTiles();
        }
        finally
        {
            _reloadLock.Release();
        }
    }

    private async Task ProbeNodeMonitorsAsync(string sourceId)
    {
        try
        {
            GatewayApiResult sres = await _api.GetAsync(
                $"{_snapshotPrefix}/{Uri.EscapeDataString(sourceId)}/sessions",
                silentPoll: true);

            if (!sres.IsSuccess || string.IsNullOrWhiteSpace(sres.BodyText))
            {
                if (!_nodeMonitors.ContainsKey(sourceId))
                {
                    _nodeMonitors[sourceId] = new List<EndpointMonitorSpec>();
                }
                return;
            }

            var parsed = new List<EndpointMonitorSpec>();
            using JsonDocument doc = JsonDocument.Parse(sres.BodyText);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("monitors", out JsonElement monsEl) &&
                monsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement m in monsEl.EnumerateArray())
                {
                    if (m.ValueKind != JsonValueKind.Object) continue;
                    int id = m.TryGetProperty("id", out JsonElement idEl) && idEl.TryGetInt32(out int pid) ? pid : (parsed.Count + 1);
                    string name = m.TryGetProperty("name", out JsonElement nmEl) && nmEl.ValueKind == JsonValueKind.String
                        ? (nmEl.GetString() ?? $"Mon-{id}")
                        : $"Mon-{id}";
                    int w = m.TryGetProperty("width", out JsonElement wEl) && wEl.TryGetInt32(out int pw) ? pw : 0;
                    int h = m.TryGetProperty("height", out JsonElement hEl) && hEl.TryGetInt32(out int ph) ? ph : 0;
                    parsed.Add(new EndpointMonitorSpec(id, name, w, h));
                }
            }

            if (parsed.Count > 0 || !_nodeMonitors.ContainsKey(sourceId))
            {
                _nodeMonitors[sourceId] = parsed;
            }
        }
        catch
        {
            if (!_nodeMonitors.ContainsKey(sourceId))
            {
                _nodeMonitors[sourceId] = new List<EndpointMonitorSpec>();
            }
        }
    }

    private sealed record MatrixTileDescriptor(
        string TileKey,
        CtsStreamNodeSummary Node,
        int DisplayIndex,
        string DisplayTitle,
        string DisplaySubtitle,
        List<EndpointMonitorSpec>? AllMonitorsForCycle);

    private void RebuildMatrixTiles()
    {
        List<CtsStreamTileControl> discarded = _activeTiles.ToList();
        _matrixGrid.Children.Clear();
        _activeTiles.Clear();
        foreach (CtsStreamTileControl oldTile in discarded)
        {
            _ = oldTile.StopAndReleaseTicketAsync();
        }

        if (_activeSources.Count == 0)
        {
            _emptyOrStatusText.Text = "No active stream sources enabled in this tenancy.";
            _emptyOrStatusText.IsVisible = true;
            return;
        }

        _emptyOrStatusText.IsVisible = false;

        bool splitMonitors = _preferSnapshotOnly &&
            string.Equals((_displayModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), "split", StringComparison.OrdinalIgnoreCase);

        var allDescriptors = new List<MatrixTileDescriptor>();
        foreach (CtsStreamNodeSummary node in _activeSources)
        {
            _nodeMonitors.TryGetValue(node.SourceId, out List<EndpointMonitorSpec>? mons);
            if (splitMonitors && mons != null && mons.Count > 1)
            {
                foreach (EndpointMonitorSpec m in mons)
                {
                    string resTag = (m.Width > 0 && m.Height > 0) ? $" {m.Width}×{m.Height}" : string.Empty;
                    allDescriptors.Add(new MatrixTileDescriptor(
                        $"{node.SourceId}#mon{m.Id}",
                        node,
                        m.Id,
                        $"{node.Name} • {m.Name}",
                        $"{node.EndpointAddress}{resTag}",
                        null));
                }
            }
            else
            {
                string sub = (mons != null && mons.Count > 1)
                    ? $"{node.EndpointAddress} • {mons.Count} Displays"
                    : node.EndpointAddress;
                allDescriptors.Add(new MatrixTileDescriptor(
                    node.SourceId,
                    node,
                    0,
                    node.Name,
                    sub,
                    (mons != null && mons.Count > 1) ? mons : null));
            }
        }

        List<MatrixTileDescriptor> visibleTiles;
        int cols;

        if (!string.IsNullOrEmpty(_maximisedSourceId))
        {
            MatrixTileDescriptor? match = allDescriptors.FirstOrDefault(d =>
                d.TileKey.Equals(_maximisedSourceId, StringComparison.OrdinalIgnoreCase));
            visibleTiles = match != null ? new List<MatrixTileDescriptor> { match } : allDescriptors;
            cols = 1;
        }
        else
        {
            int selectedTag = (_gridSizeCombo.SelectedItem as ComboBoxItem)?.Tag is int t ? t : 0;
            cols = selectedTag > 0
                ? selectedTag
                : (allDescriptors.Count <= 1 ? 1 : (allDescriptors.Count <= 4 ? 2 : (allDescriptors.Count <= 9 ? 3 : 4)));

            visibleTiles = allDescriptors.Take(cols * cols).ToList();
        }

        _matrixGrid.Columns = cols;
        _matrixGrid.Rows = cols;

        string baseQuality = (_qualityCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "sub";
        bool isSingleHd = cols == 1;
        string effectiveQuality = isSingleHd ? "main" : baseQuality;

        int renderW = isSingleHd ? 1600 : (cols == 2 ? 1280 : 854);
        int renderH = isSingleHd ? 900 : (cols == 2 ? 720 : 480);

        foreach (MatrixTileDescriptor desc in visibleTiles)
        {
            string escapedSid = Uri.EscapeDataString(desc.Node.SourceId);
            string streamPath = _preferSnapshotOnly
                ? string.Empty
                : $"{_liveStreamPrefix}/{escapedSid}?quality={effectiveQuality}";

            int reqW = (desc.DisplayIndex == 0 && desc.AllMonitorsForCycle != null) ? Math.Max(renderW, 1600) : renderW;
            int reqH = (desc.DisplayIndex == 0 && desc.AllMonitorsForCycle != null) ? Math.Max(renderH, 900) : renderH;
            string snapPath = $"{_snapshotPrefix}/{escapedSid}/snapshot?display={desc.DisplayIndex}&max_w={reqW}&max_h={reqH}&cb={Environment.TickCount64}";

            var tile = new CtsStreamTileControl(
                _api,
                desc.TileKey,
                desc.DisplayTitle,
                desc.DisplaySubtitle,
                streamPath,
                snapPath,
                isRecording: desc.Node.RecordingMode.Equals("always", StringComparison.OrdinalIgnoreCase),
                renderWidth: reqW,
                renderHeight: reqH,
                cachingMs: 400,
                preferSnapshotOnly: _preferSnapshotOnly);

            if (_preferSnapshotOnly && desc.AllMonitorsForCycle is { Count: > 1 })
            {
                var cycleOpts = new List<(int DisplayId, string Label, string SnapshotEndpoint)>
                {
                    (0, $"All ({desc.AllMonitorsForCycle.Count})",
                     $"{_snapshotPrefix}/{escapedSid}/snapshot?display=0&max_w=1600&max_h=900")
                };
                foreach (EndpointMonitorSpec m in desc.AllMonitorsForCycle)
                {
                    cycleOpts.Add((
                        m.Id,
                        $"{m.Id}: {m.Name}",
                        $"{_snapshotPrefix}/{escapedSid}/snapshot?display={m.Id}&max_w=1280&max_h=720"));
                }
                tile.ConfigureMonitorCycleButton(cycleOpts, initialIndex: 0);
            }

            tile.OnTileDoubleClicked += clicked =>
            {
                _maximisedSourceId = string.Equals(_maximisedSourceId, clicked.SourceId, StringComparison.OrdinalIgnoreCase)
                    ? null
                    : clicked.SourceId;
                RebuildMatrixTiles();
            };

            _activeTiles.Add(tile);
            _matrixGrid.Children.Add(tile);
        }
    }

    internal static List<CtsStreamNodeSummary> ParseNodeInventory(string json)
    {
        var list = new List<CtsStreamNodeSummary>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return list;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement arr = doc.RootElement;
            if (arr.ValueKind == JsonValueKind.Object)
            {
                if (arr.TryGetProperty("rows", out JsonElement rowsProp))
                {
                    arr = rowsProp;
                }
                else if (arr.TryGetProperty("sources", out JsonElement sourcesProp))
                {
                    arr = sourcesProp;
                }
                else if (arr.TryGetProperty("devices", out JsonElement devicesProp))
                {
                    arr = devicesProp;
                }
            }

            if (arr.ValueKind != JsonValueKind.Array)
            {
                return list;
            }

            foreach (JsonElement el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;

                string sid = ReadFirstString(el, "source_id", "camera_id", "device_id", "node_id", "id");
                if (string.IsNullOrWhiteSpace(sid)) continue;

                string name = ReadFirstString(el, "name", "machine_name", "display_name", "title");
                if (string.IsNullOrWhiteSpace(name)) name = sid;

                string addr = ReadFirstString(el, "address", "ip_address", "vpn_ip_address", "host");
                bool enabled = ReadEnabledFlag(el);
                string recMode = ReadFirstString(el, "recording_mode", "capture_mode");
                if (string.IsNullOrWhiteSpace(recMode)) recMode = "off";

                list.Add(new CtsStreamNodeSummary
                {
                    SourceId = sid,
                    Name = name,
                    EndpointAddress = addr,
                    IsEnabled = enabled,
                    RecordingMode = recMode
                });
            }
        }
        catch (Exception ex)
        {
            CtsDiagnostics.Warn("CTS-STREAM-UI", $"Failed parsing stream inventory JSON: {ex.Message}");
        }

        return list;
    }

    private static string ReadFirstString(JsonElement obj, params string[] keys)
    {
        foreach (string k in keys)
        {
            if (obj.TryGetProperty(k, out JsonElement p) && p.ValueKind == JsonValueKind.String)
            {
                string? val = p.GetString();
                if (!string.IsNullOrWhiteSpace(val))
                {
                    return val;
                }
            }
        }
        return string.Empty;
    }

    private static bool ReadEnabledFlag(JsonElement obj)
    {
        foreach (string k in new[] { "is_enabled", "is_online", "is_active" })
        {
            if (obj.TryGetProperty(k, out JsonElement enEl))
            {
                return enEl.ValueKind == JsonValueKind.True ||
                       (enEl.ValueKind == JsonValueKind.String &&
                        enEl.GetString()?.Equals("true", StringComparison.OrdinalIgnoreCase) == true);
            }
        }
        return true;
    }
}
// ==============================================================================
// [LANDMARK END: SECTION_SDUI_LIVE_STREAM_MATRIX_CONTROL]
// ==============================================================================

// ==============================================================================// ==============================================================================

// ==============================================================================
// [LANDMARK START: SECTION_CTS_ARCHIVE_MONTH_CALENDAR_CONTROL]
// Agnostic NVR / Session Monthly Calendar with Corner Colour Tips:
//   * Top-Right Emerald Corner Tip (#10b981)    -> Recorded footage on day
//   * Bottom-Right Cyan Corner Tip (#06b6d4)    -> Motion / activity events on day
//   * Shared across OSVMS and Open Source Secure Central (OSSC)
//   * Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (AGPL-3.0-or-later)
// ==============================================================================
internal sealed class CtsCalendarDayActivity
{
    public int Segments { get; init; }
    public long Bytes { get; init; }
    public int Events { get; init; }

    public bool HasRecordings => Segments > 0;
    public bool HasEvents => Events > 0;
}

internal sealed class CtsArchiveMonthCalendarControl : Border
{
    private sealed class DayCellSlot
    {
        public required Border CellBorder { get; init; }
        public required TextBlock DayNumberText { get; init; }
        public required Polygon RecordingCornerTip { get; init; }
        public required Polygon EventCornerTip { get; init; }
        public DateTime AssignedDate { get; set; }
        public bool IsHovered { get; set; }
    }

    private static readonly IBrush BgEmptyInMonth = Brush.Parse("#0b1120");
    private static readonly IBrush BgEmptyOutMonth = Brush.Parse("#070b14");
    private static readonly IBrush BgRecordedInMonth = Brush.Parse("#0e2322");
    private static readonly IBrush BgRecordedOutMonth = Brush.Parse("#0a1819");
    private static readonly IBrush BgToday = Brush.Parse("#162238");
    private static readonly IBrush BgSelected = Brush.Parse("#233876");

    private static readonly IBrush BorderIdle = Brush.Parse("#1e293b");
    private static readonly IBrush BorderRecorded = Brush.Parse("#1f4b43");
    private static readonly IBrush BorderHover = Brush.Parse("#64748b");
    private static readonly IBrush BorderToday = Brush.Parse("#3b82f6");
    private static readonly IBrush BorderSelected = Brush.Parse("#d4af37");

    private static readonly IBrush TextInMonth = Brush.Parse("#f8fafc");
    private static readonly IBrush TextEmptyInMonth = Brush.Parse("#94a3b8");
    private static readonly IBrush TextOutMonth = Brush.Parse("#475569");
    private static readonly IBrush TextToday = Brush.Parse("#d4af37");

    private static readonly IBrush TipRecordingEmerald = Brush.Parse("#10b981");
    private static readonly IBrush TipEventCyan = Brush.Parse("#06b6d4");

    private readonly TextBlock _monthTitleText;
    private readonly DayCellSlot[] _slots = new DayCellSlot[42];
    private readonly Dictionary<string, CtsCalendarDayActivity> _activities = new(StringComparer.Ordinal);

    private DateTime _selectedDate;
    private DateTime _displayMonth;

    public DateTime SelectedDate => _selectedDate;
    public DateTime DisplayMonth => _displayMonth;

    public event Action<DateTime>? OnSelectedDateChanged;
    public event Action<DateTime>? OnDisplayMonthChanged;

    public CtsArchiveMonthCalendarControl()
    {
        _selectedDate = DateTime.Today;
        _displayMonth = new DateTime(_selectedDate.Year, _selectedDate.Month, 1);

        Background = Brush.Parse("#0f172a");
        Padding = new Thickness(6);

        var prevBtn = new Button
        {
            Content = "◀",
            Width = 28,
            Height = 26,
            FontSize = 11,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = Brush.Parse("#1e293b"),
            Foreground = Brushes.White
        };
        prevBtn.Click += (_, _) => StepDisplayMonth(-1);

        var nextBtn = new Button
        {
            Content = "▶",
            Width = 28,
            Height = 26,
            FontSize = 11,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = Brush.Parse("#1e293b"),
            Foreground = Brushes.White
        };
        nextBtn.Click += (_, _) => StepDisplayMonth(1);

        _monthTitleText = new TextBlock
        {
            Text = _displayMonth.ToString("MMMM yyyy", CultureInfo.InvariantCulture),
            FontSize = 13,
            FontWeight = FontWeight.Bold,
            Foreground = Brush.Parse("#f8fafc"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var headerBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto, *, Auto"),
            Margin = new Thickness(0, 0, 0, 6)
        };
        Grid.SetColumn(prevBtn, 0);
        Grid.SetColumn(_monthTitleText, 1);
        Grid.SetColumn(nextBtn, 2);
        headerBar.Children.Add(prevBtn);
        headerBar.Children.Add(_monthTitleText);
        headerBar.Children.Add(nextBtn);

        // Australian Monday-first weekday strip
        var weekdayStrip = new UniformGrid
        {
            Columns = 7,
            Margin = new Thickness(0, 0, 0, 4)
        };
        foreach (string wd in new[] { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" })
        {
            weekdayStrip.Children.Add(new TextBlock
            {
                Text = wd,
                FontSize = 10,
                FontWeight = FontWeight.Bold,
                Foreground = Brush.Parse("#94a3b8"),
                HorizontalAlignment = HorizontalAlignment.Center
            });
        }

        var dayGrid = new UniformGrid
        {
            Columns = 7,
            Rows = 6,
            ColumnSpacing = 3,
            RowSpacing = 3
        };

        for (int i = 0; i < 42; i++)
        {
            var dayNum = new TextBlock
            {
                Text = "1",
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };

            // Top-right emerald corner triangle indicating recorded segments
            var recTip = new Polygon
            {
                Width = 10,
                Height = 10,
                Points = new Points
                {
                    new Point(0, 0),
                    new Point(10, 0),
                    new Point(10, 10)
                },
                Fill = TipRecordingEmerald,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                IsVisible = false,
                IsHitTestVisible = false
            };

            // Bottom-right cyan corner triangle indicating motion/activity triggers
            var evtTip = new Polygon
            {
                Width = 8,
                Height = 8,
                Points = new Points
                {
                    new Point(8, 0),
                    new Point(8, 8),
                    new Point(0, 8)
                },
                Fill = TipEventCyan,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                IsVisible = false,
                IsHitTestVisible = false
            };

            var cellSurface = new Grid
            {
                Children = { dayNum, recTip, evtTip }
            };

            var cellBorder = new Border
            {
                Height = 31,
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                ClipToBounds = true,
                Cursor = new Cursor(StandardCursorType.Hand),
                Background = BgEmptyInMonth,
                BorderBrush = BorderIdle,
                Child = cellSurface
            };

            var slot = new DayCellSlot
            {
                CellBorder = cellBorder,
                DayNumberText = dayNum,
                RecordingCornerTip = recTip,
                EventCornerTip = evtTip,
                AssignedDate = _selectedDate
            };
            _slots[i] = slot;

            cellBorder.PointerEntered += (_, _) =>
            {
                slot.IsHovered = true;
                ApplySingleSlotVisual(slot);
            };
            cellBorder.PointerExited += (_, _) =>
            {
                slot.IsHovered = false;
                ApplySingleSlotVisual(slot);
            };
            cellBorder.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(cellBorder).Properties.IsLeftButtonPressed)
                {
                    return;
                }
                e.Handled = true;
                HandleDayCellClicked(slot.AssignedDate);
            };

            dayGrid.Children.Add(cellBorder);
        }

        // Compact Corner-Tip Legend Row
        var legendRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 14,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 7, 0, 2),
            Children =
            {
                BuildLegendBadge(TipRecordingEmerald, topRight: true, "Recorded"),
                BuildLegendBadge(TipEventCyan, topRight: false, "Motion / Event")
            }
        };

        Child = new StackPanel
        {
            Children = { headerBar, weekdayStrip, dayGrid, legendRow }
        };

        RefreshGridVisuals();
    }

    private static Control BuildLegendBadge(IBrush fill, bool topRight, string label)
    {
        var iconBox = new Border
        {
            Width = 12,
            Height = 12,
            CornerRadius = new CornerRadius(2),
            Background = Brush.Parse("#0b1120"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Polygon
            {
                Width = 8,
                Height = 8,
                Points = topRight
                    ? new Points { new Point(0, 0), new Point(8, 0), new Point(8, 8) }
                    : new Points { new Point(8, 0), new Point(8, 8), new Point(0, 8) },
                Fill = fill,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = topRight ? VerticalAlignment.Top : VerticalAlignment.Bottom
            }
        };

        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                iconBox,
                new TextBlock
                {
                    Text = label,
                    FontSize = 10,
                    Foreground = Brush.Parse("#94a3b8"),
                    VerticalAlignment = VerticalAlignment.Center
                }
            }
        };
    }

    public void SetSelectedAndDisplayDate(DateTime date)
    {
        _selectedDate = date.Date;
        _displayMonth = new DateTime(_selectedDate.Year, _selectedDate.Month, 1);
        RefreshGridVisuals();
    }

    public void SetDayActivities(IReadOnlyDictionary<string, CtsCalendarDayActivity> activities)
    {
        _activities.Clear();
        foreach (var (dayKey, info) in activities)
        {
            _activities[dayKey] = info;
        }
        RefreshGridVisuals();
    }

    public void EnsureDayMarkedHasRecording(DateTime localDate, int minSegments = 1)
    {
        string key = localDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (_activities.TryGetValue(key, out CtsCalendarDayActivity? existing))
        {
            if (existing.HasRecordings) return;
            _activities[key] = new CtsCalendarDayActivity
            {
                Segments = Math.Max(1, minSegments),
                Bytes = existing.Bytes,
                Events = existing.Events
            };
        }
        else
        {
            _activities[key] = new CtsCalendarDayActivity
            {
                Segments = Math.Max(1, minSegments)
            };
        }
        RefreshGridVisuals();
    }

    private void StepDisplayMonth(int deltaMonths)
    {
        _displayMonth = _displayMonth.AddMonths(deltaMonths);
        CtsDiagnostics.Trace("CTS-CALENDAR-UI", $"Stepped archive calendar month to {_displayMonth:yyyy-MM}");
        RefreshGridVisuals();
        OnDisplayMonthChanged?.Invoke(_displayMonth);
    }

    private void HandleDayCellClicked(DateTime clickedDate)
    {
        DateTime clean = clickedDate.Date;
        bool monthChanged = clean.Year != _displayMonth.Year || clean.Month != _displayMonth.Month;

        _selectedDate = clean;
        if (monthChanged)
        {
            _displayMonth = new DateTime(clean.Year, clean.Month, 1);
        }

        RefreshGridVisuals();

        if (monthChanged)
        {
            OnDisplayMonthChanged?.Invoke(_displayMonth);
        }
        OnSelectedDateChanged?.Invoke(_selectedDate);
    }

    private void RefreshGridVisuals()
    {
        _monthTitleText.Text = _displayMonth.ToString("MMMM yyyy", CultureInfo.InvariantCulture);

        DateTime firstOfMonth = new(_displayMonth.Year, _displayMonth.Month, 1);
        int leadDays = ((int)firstOfMonth.DayOfWeek + 6) % 7; // Monday = 0 .. Sunday = 6
        DateTime gridStart = firstOfMonth.AddDays(-leadDays);

        for (int i = 0; i < 42; i++)
        {
            DayCellSlot slot = _slots[i];
            slot.AssignedDate = gridStart.AddDays(i).Date;
            ApplySingleSlotVisual(slot);
        }
    }

    private void ApplySingleSlotVisual(DayCellSlot slot)
    {
        DateTime d = slot.AssignedDate;
        string key = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        bool inMonth = d.Year == _displayMonth.Year && d.Month == _displayMonth.Month;
        bool isSelected = d == _selectedDate;
        bool isToday = d == DateTime.Today;

        _activities.TryGetValue(key, out CtsCalendarDayActivity? act);
        bool hasRec = act is { HasRecordings: true };
        bool hasEvt = act is { HasEvents: true };

        slot.DayNumberText.Text = d.Day.ToString(CultureInfo.InvariantCulture);
        slot.RecordingCornerTip.IsVisible = hasRec;
        slot.EventCornerTip.IsVisible = hasEvt;

        if (isSelected)
        {
            slot.CellBorder.Background = BgSelected;
            slot.CellBorder.BorderBrush = BorderSelected;
            slot.CellBorder.BorderThickness = new Thickness(1.5);
            slot.DayNumberText.Foreground = Brushes.White;
            slot.DayNumberText.FontWeight = FontWeight.Black;
        }
        else if (isToday)
        {
            slot.CellBorder.Background = hasRec ? BgRecordedInMonth : BgToday;
            slot.CellBorder.BorderBrush = slot.IsHovered ? BorderSelected : BorderToday;
            slot.CellBorder.BorderThickness = new Thickness(1);
            slot.DayNumberText.Foreground = TextToday;
            slot.DayNumberText.FontWeight = FontWeight.Bold;
        }
        else if (inMonth)
        {
            slot.CellBorder.Background = hasRec ? BgRecordedInMonth : BgEmptyInMonth;
            slot.CellBorder.BorderBrush = slot.IsHovered
                ? BorderHover
                : (hasRec ? BorderRecorded : BorderIdle);
            slot.CellBorder.BorderThickness = new Thickness(1);
            slot.DayNumberText.Foreground = hasRec ? TextInMonth : TextEmptyInMonth;
            slot.DayNumberText.FontWeight = hasRec ? FontWeight.SemiBold : FontWeight.Normal;
        }
        else
        {
            slot.CellBorder.Background = hasRec ? BgRecordedOutMonth : BgEmptyOutMonth;
            slot.CellBorder.BorderBrush = slot.IsHovered ? BorderHover : BorderIdle;
            slot.CellBorder.BorderThickness = new Thickness(1);
            slot.DayNumberText.Foreground = TextOutMonth;
            slot.DayNumberText.FontWeight = FontWeight.Normal;
        }

        string dateLabel = d.ToString("ddd dd MMM yyyy", CultureInfo.InvariantCulture);
        if (hasRec || hasEvt)
        {
            double gb = (act?.Bytes ?? 0L) / (1024.0 * 1024.0 * 1024.0);
            string recPart = hasRec
                ? (gb >= 0.01 ? $"{act!.Segments} segment(s) ({gb:F2} GB)" : $"{act!.Segments} segment(s)")
                : "0 segments";
            string evtPart = hasEvt ? $" • {act!.Events} event(s)" : string.Empty;
            ToolTip.SetTip(slot.CellBorder, $"{dateLabel} — {recPart}{evtPart}");
        }
        else
        {
            ToolTip.SetTip(slot.CellBorder, $"{dateLabel} — No recordings");
        }
    }
}
// ==============================================================================
// [LANDMARK END: SECTION_CTS_ARCHIVE_MONTH_CALENDAR_CONTROL]
// ==============================================================================

// ==============================================================================
// [LANDMARK START: SECTION_SDUI_GAPLESS_ARCHIVE_MATRIX_CONTROL]
// Agnostic Multi-Stream 24-Hour Archive & Session Playback Console:
//   * Always-visible Corner-Tip Monthly Calendar + HH:MM:SS Jump-To-Time
//   * Full Transport Deck (Prev/Next Event, -30/-10/-1/+1/+10/+30s, 0.25x..8x)
//   * Instant PNG Frame Grab + [In / Out] Playhead Clip Markers + Lossless MP4 Export
//   * Shared across OSVMS video archives and OSSC recorded remote desktop sessions
// ==============================================================================
public sealed class SduiArchiveMatrixControl : Border
{
    private sealed class ArchiveSegmentSpan
    {
        public string ChunkId { get; init; } = string.Empty;
        public DateTimeOffset StartUtc { get; init; }
        public DateTimeOffset EndUtc { get; init; }
    }

    private readonly DaemonGatewayClient _api;
    private readonly string _inventoryEndpoint;
    private readonly string _archivePrefix;
    private readonly string _exportFilePrefix;

    private readonly CtsArchiveMonthCalendarControl _monthCalendar;
    private readonly TextBox _jumpTimeInput;
    private readonly StackPanel _sourceChecklistStack;
    private readonly TextBlock _retentionDaysText;
    private readonly TextBlock _retentionOldestText;
    private readonly UniformGrid _playbackMatrixGrid;
    private readonly TextBlock _matrixPlaceholderText;
    private readonly TextBlock _playheadDateBadgeText;
    private readonly TextBlock _playheadClockText;
    private readonly TextBlock _exportToastText;

    private readonly Button _playPauseBtn;
    private readonly Button _exportModeBtn;
    private readonly Button _setInBtn;
    private readonly Button _setOutBtn;
    private readonly Button _saveClipBtn;
    private readonly ComboBox _speedCombo;
    private readonly ComboBox _zoomCombo;

    private readonly ScrollViewer _timelineScroll;
    private readonly Grid _timelineZoomHost;
    private readonly Canvas _rulerCanvas;
    private readonly Canvas _tracksCanvas;
    private readonly Canvas _exportOverlayCanvas;
    private readonly Rectangle _exportHighlightRect;
    private readonly Border _exportStartPip;
    private readonly Border _exportEndPip;
    private readonly Rectangle _playheadLine;

    private readonly HashSet<string> _selectedSourceIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CtsStreamNodeSummary> _sourceDirectory = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<ArchiveSegmentSpan>> _timelineSpans = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<long>> _activityEpochs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CtsStreamTileControl> _playbackTiles = new(StringComparer.OrdinalIgnoreCase);

    private readonly DispatcherTimer _playheadTicker;
    private readonly Stopwatch _playbackStopwatch = new();

    private DateTimeOffset _playheadAnchorUtc;
    private string? _focusedSourceId;
    private int _calendarFetchGen;
    private bool _suppressCalendarEvent;
    private bool _awaitingFirstFrameAfterSeek;
    private bool _hasActiveStream;
    private bool _isPlaying;
    private float _playbackRate = 1.0f;
    private int _zoomMultiplier = 1;
    private bool _isExportMode;
    private Border? _draggingPip;
    private double _exportStartPct = 0.45;
    private double _exportEndPct = 0.55;

    public SduiArchiveMatrixControl(
        DaemonGatewayClient api,
        string inventoryEndpoint,
        string archivePrefix,
        string exportFilePrefix = "CTS")
    {
        _api = api;
        _inventoryEndpoint = inventoryEndpoint.Trim();
        _archivePrefix = archivePrefix.TrimEnd('/');
        _exportFilePrefix = SanitiseFileToken(string.IsNullOrWhiteSpace(exportFilePrefix) ? "CTS" : exportFilePrefix);

        Background = Brush.Parse("#1e293b");
        BorderBrush = Brush.Parse("#334155");
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(8);
        Padding = new Thickness(12);
        MinHeight = 620;

        // --- LEFT SIDEBAR: Corner-Tip Monthly Calendar, Time Jump & Stream Sync ---
        _monthCalendar = new CtsArchiveMonthCalendarControl();
        _monthCalendar.OnDisplayMonthChanged += async _ =>
        {
            if (_suppressCalendarEvent) return;
            await RefreshCalendarMonthIndicatorsAsync();
        };
        _monthCalendar.OnSelectedDateChanged += async _ =>
        {
            if (_suppressCalendarEvent) return;
            if (_selectedSourceIds.Count > 0)
            {
                await LoadTimelinesAndInitialiseMatrixAsync();
            }
            else
            {
                RedrawTimelineCanvas();
            }
        };

        var todayBtn = new Button
        {
            Content = "Today",
            Background = Brush.Parse("#334155"),
            Foreground = Brushes.White,
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Padding = new Thickness(10, 4)
        };
        todayBtn.Click += async (_, _) =>
        {
            _suppressCalendarEvent = true;
            _monthCalendar.SetSelectedAndDisplayDate(DateTime.Today);
            _suppressCalendarEvent = false;
            await RefreshCalendarMonthIndicatorsAsync();
            if (_selectedSourceIds.Count > 0) await LoadTimelinesAndInitialiseMatrixAsync();
        };

        _jumpTimeInput = new TextBox
        {
            Text = "08:00:00",
            MaxLength = 8,
            Width = 92,
            FontSize = 12,
            FontFamily = new FontFamily("Consolas, Monospace"),
            Background = Brush.Parse("#0f172a"),
            BorderBrush = Brush.Parse("#334155"),
            Foreground = Brushes.White,
            Padding = new Thickness(8, 5)
        };

        var jumpBtn = new Button
        {
            Content = "Go To Time",
            Background = Brush.Parse("#3f5bca"),
            Foreground = Brushes.White,
            FontWeight = FontWeight.Bold,
            FontSize = 11,
            Padding = new Thickness(10, 6)
        };
        jumpBtn.Click += async (_, _) => await JumpToEnteredLocalTimeAsync();

        var quickHoursBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4
        };
        foreach (string hhmm in new[] { "00:00", "06:00", "12:00", "18:00" })
        {
            var chip = new Button
            {
                Content = hhmm,
                FontSize = 10,
                Padding = new Thickness(7, 3),
                Background = Brush.Parse("#1e293b"),
                Foreground = Brush.Parse("#cbd5e1")
            };
            string captured = $"{hhmm}:00";
            chip.Click += async (_, _) =>
            {
                _jumpTimeInput.Text = captured;
                await JumpToEnteredLocalTimeAsync();
            };
            quickHoursBar.Children.Add(chip);
        }

        _sourceChecklistStack = new StackPanel { Spacing = 5 };
        var checklistScroll = new ScrollViewer
        {
            Height = 145,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _sourceChecklistStack
        };

        var fetchBtn = new Button
        {
            Content = "↻ LOAD & SYNC STREAMS",
            Background = Brush.Parse("#007b5f"),
            Foreground = Brushes.White,
            FontWeight = FontWeight.Bold,
            FontSize = 12,
            Padding = new Thickness(10, 8),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        fetchBtn.Click += async (_, _) =>
        {
            await RefreshCalendarMonthIndicatorsAsync();
            await LoadTimelinesAndInitialiseMatrixAsync();
        };

        _retentionDaysText = new TextBlock
        {
            Text = "— DAYS",
            FontSize = 12,
            FontWeight = FontWeight.Black,
            Foreground = Brush.Parse("#10b981"),
            HorizontalAlignment = HorizontalAlignment.Right
        };
        _retentionOldestText = new TextBlock
        {
            Text = "OLDEST: —",
            FontSize = 10,
            FontFamily = new FontFamily("Consolas, Monospace"),
            Foreground = Brush.Parse("#94a3b8")
        };

        var retentionCard = new Border
        {
            Background = Brush.Parse("#0f172a"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8),
            Child = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new Grid
                    {
                        Children =
                        {
                            new TextBlock
                            {
                                Text = "ARCHIVE RETENTION",
                                FontSize = 10,
                                FontWeight = FontWeight.Bold,
                                Foreground = Brush.Parse("#94a3b8"),
                                VerticalAlignment = VerticalAlignment.Center
                            },
                            _retentionDaysText
                        }
                    },
                    _retentionOldestText
                }
            }
        };

        var calHeaderRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*, Auto") };
        calHeaderRow.Children.Add(new TextBlock
        {
            Text = "ARCHIVE CALENDAR & SOURCES",
            FontSize = 12,
            FontWeight = FontWeight.Bold,
            Foreground = Brush.Parse("#d4af37"),
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(todayBtn, 1);
        calHeaderRow.Children.Add(todayBtn);

        var leftSidebar = new Border
        {
            Background = Brush.Parse("#141d2e"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12),
            Child = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        calHeaderRow,
                        new Border
                        {
                            Background = Brush.Parse("#0f172a"),
                            BorderBrush = Brush.Parse("#334155"),
                            BorderThickness = new Thickness(1),
                            CornerRadius = new CornerRadius(6),
                            Padding = new Thickness(2),
                            Child = _monthCalendar
                        },
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 6,
                            Children = { _jumpTimeInput, jumpBtn }
                        },
                        quickHoursBar,
                        new TextBlock
                        {
                            Text = "Synced Streams (Max 4 • Double-click tile to solo)",
                            FontSize = 11,
                            Foreground = Brush.Parse("#94a3b8"),
                            Margin = new Thickness(0, 4, 0, 0)
                        },
                        new Border
                        {
                            Background = Brush.Parse("#0f172a"),
                            BorderBrush = Brush.Parse("#334155"),
                            BorderThickness = new Thickness(1),
                            CornerRadius = new CornerRadius(6),
                            Padding = new Thickness(8),
                            Child = checklistScroll
                        },
                        fetchBtn,
                        retentionCard
                    }
                }
            }
        };

        // --- RIGHT PANE: Stream Matrix + Full Transport Deck + 24h Scrubber ---
        _playbackMatrixGrid = new UniformGrid
        {
            ColumnSpacing = 4,
            RowSpacing = 4,
            MinHeight = 300
        };
        _matrixPlaceholderText = new TextBlock
        {
            Text = "Tick up to 4 stream sources on the left and click a date on the calendar (or LOAD & SYNC STREAMS).",
            Foreground = Brush.Parse("#94a3b8"),
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var videoViewport = new Border
        {
            Background = Brush.Parse("#050811"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(4),
            Child = new Grid { Children = { _playbackMatrixGrid, _matrixPlaceholderText } }
        };

        // --- TRANSPORT & CLIP EXPORT DECK ---
        _playheadDateBadgeText = new TextBlock
        {
            Text = DateTime.Today.ToString("dd MMM yyyy", CultureInfo.InvariantCulture),
            FontSize = 11,
            FontFamily = new FontFamily("Consolas, Monospace"),
            Foreground = Brush.Parse("#94a3b8"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };

        _playheadClockText = new TextBlock
        {
            Text = "00:00:00",
            FontSize = 15,
            FontWeight = FontWeight.Black,
            FontFamily = new FontFamily("Consolas, Monospace"),
            Foreground = Brush.Parse("#d4af37"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
        };

        var prevEvtBtn = MakeDeckBtn("⏮ Prev Event", "#1e293b", "Jump to previous recorded activity/motion trigger");
        prevEvtBtn.Click += async (_, _) => await JumpToAdjacentActivityEventAsync(forward: false);

        var back30Btn = MakeDeckBtn("⏪ -30s", "#334155");
        back30Btn.Click += async (_, _) => await StepRelativeSecondsAsync(-30);

        var back10Btn = MakeDeckBtn("◀ -10s", "#334155");
        back10Btn.Click += async (_, _) => await StepRelativeSecondsAsync(-10);

        var back1Btn = MakeDeckBtn("◁ -1s", "#334155");
        back1Btn.Click += async (_, _) => await StepRelativeSecondsAsync(-1);

        _playPauseBtn = new Button
        {
            Content = "▶ PLAY",
            Background = Brush.Parse("#007b5f"),
            Foreground = Brushes.White,
            FontWeight = FontWeight.Bold,
            FontSize = 12,
            Width = 96,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(10, 6)
        };
        _playPauseBtn.Click += (_, _) => TogglePlayPause();

        var stopBtn = MakeDeckBtn("⏹ STOP", "#475569");
        stopBtn.Click += async (_, _) => await StopAllPlaybackAsync();

        var fwd1Btn = MakeDeckBtn("+1s ▷", "#334155");
        fwd1Btn.Click += async (_, _) => await StepRelativeSecondsAsync(1);

        var fwd10Btn = MakeDeckBtn("+10s ▶", "#334155");
        fwd10Btn.Click += async (_, _) => await StepRelativeSecondsAsync(10);

        var fwd30Btn = MakeDeckBtn("+30s ⏩", "#334155");
        fwd30Btn.Click += async (_, _) => await StepRelativeSecondsAsync(30);

        var nextEvtBtn = MakeDeckBtn("Next Event ⏭", "#1e293b", "Jump to next recorded activity/motion trigger");
        nextEvtBtn.Click += async (_, _) => await JumpToAdjacentActivityEventAsync(forward: true);

        _speedCombo = new ComboBox
        {
            Width = 84,
            SelectedIndex = 2,
            FontSize = 12,
            ItemsSource = new[]
            {
                new ComboBoxItem { Content = "0.25x", Tag = 0.25f },
                new ComboBoxItem { Content = "0.5x",  Tag = 0.5f },
                new ComboBoxItem { Content = "1.0x",  Tag = 1.0f },
                new ComboBoxItem { Content = "2.0x",  Tag = 2.0f },
                new ComboBoxItem { Content = "4.0x",  Tag = 4.0f },
                new ComboBoxItem { Content = "8.0x",  Tag = 8.0f }
            }
        };
        _speedCombo.SelectionChanged += (_, _) =>
        {
            if (_speedCombo.SelectedItem is ComboBoxItem item && item.Tag is float rate)
            {
                UpdatePlaybackRate(rate);
            }
        };

        _zoomCombo = new ComboBox
        {
            Width = 98,
            SelectedIndex = 0,
            FontSize = 12,
            ItemsSource = new[]
            {
                new ComboBoxItem { Content = "24 HR",  Tag = 1 },
                new ComboBoxItem { Content = "6 HR",   Tag = 4 },
                new ComboBoxItem { Content = "1 HR",   Tag = 24 },
                new ComboBoxItem { Content = "15 MIN", Tag = 96 },
                new ComboBoxItem { Content = "5 MIN",  Tag = 288 }
            }
        };
        _zoomCombo.SelectionChanged += (_, _) =>
        {
            if (_zoomCombo.SelectedItem is ComboBoxItem item && item.Tag is int mult)
            {
                _zoomMultiplier = mult;
                RedrawTimelineCanvas();
                ScrollScrubberToPlayhead();
            }
        };

        var snapPngBtn = MakeDeckBtn("📷 Still PNG", "#334155", "Save current frame to PNG");
        snapPngBtn.Click += async (_, _) => await SaveStillSnapshotPngAsync();

        _exportModeBtn = MakeDeckBtn("✂ Clip Range", "#3f5bca", "Toggle blue/red MP4 clip markers on timeline");
        _exportModeBtn.Click += (_, _) => ToggleExportSelectionMode();

        _setInBtn = MakeDeckBtn("[ Set In", "#1d4ed8", "Snap clip start to current playhead");
        _setInBtn.IsVisible = false;
        _setInBtn.Click += (_, _) => SetClipMarkerFromPlayhead(isStart: true);

        _setOutBtn = MakeDeckBtn("Set Out ]", "#b91c1c", "Snap clip end to current playhead");
        _setOutBtn.IsVisible = false;
        _setOutBtn.Click += (_, _) => SetClipMarkerFromPlayhead(isStart: false);

        _saveClipBtn = MakeDeckBtn("💾 Export MP4", "#007b5f", "Stitch lossless +faststart MP4 clip");
        _saveClipBtn.IsVisible = false;
        _saveClipBtn.Click += async (_, _) => await ExportSelectedMp4ClipAsync();

        _exportToastText = new TextBlock
        {
            Text = string.Empty,
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brush.Parse("#10b981"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };

        var deckRow1 = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Children =
            {
                _playheadDateBadgeText,
                _playheadClockText,
                WrapGap(prevEvtBtn),
                WrapGap(back30Btn),
                WrapGap(back10Btn),
                WrapGap(back1Btn),
                WrapGap(_playPauseBtn),
                WrapGap(stopBtn),
                WrapGap(fwd1Btn),
                WrapGap(fwd10Btn),
                WrapGap(fwd30Btn),
                WrapGap(nextEvtBtn)
            }
        };

        var deckRow2 = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 6, 0, 0),
            Children =
            {
                WrapLabel("SPEED:"),
                WrapGap(_speedCombo),
                WrapLabel("TIMELINE ZOOM:"),
                WrapGap(_zoomCombo),
                WrapGap(snapPngBtn),
                WrapGap(_exportModeBtn),
                WrapGap(_setInBtn),
                WrapGap(_setOutBtn),
                WrapGap(_saveClipBtn),
                _exportToastText
            }
        };

        var transportBar = new Border
        {
            Background = Brush.Parse("#141d2e"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8),
            Margin = new Thickness(0, 6, 0, 6),
            Child = new StackPanel { Children = { deckRow1, deckRow2 } }
        };

        // --- 24-HOUR ZOOMABLE TIMELINE SCRUBBER CANVAS ---
        _rulerCanvas = new Canvas { Height = 22, Background = Brush.Parse("#090e1a") };
        _tracksCanvas = new Canvas
        {
            Height = 96,
            Background = Brush.Parse("#0f172a"),
            Cursor = new Cursor(StandardCursorType.Cross)
        };

        _exportHighlightRect = new Rectangle
        {
            Fill = Brush.Parse("#383b82f6"),
            Height = 96,
            IsHitTestVisible = false
        };
        _exportStartPip = new Border
        {
            Width = 10,
            Height = 96,
            Background = Brush.Parse("#3b82f6"),
            BorderBrush = Brushes.White,
            BorderThickness = new Thickness(1),
            Cursor = new Cursor(StandardCursorType.SizeWestEast)
        };
        _exportEndPip = new Border
        {
            Width = 10,
            Height = 96,
            Background = Brush.Parse("#ef4444"),
            BorderBrush = Brushes.White,
            BorderThickness = new Thickness(1),
            Cursor = new Cursor(StandardCursorType.SizeWestEast)
        };

        _exportOverlayCanvas = new Canvas
        {
            Height = 96,
            IsVisible = false,
            Children = { _exportHighlightRect, _exportStartPip, _exportEndPip }
        };

        _playheadLine = new Rectangle
        {
            Width = 2.5,
            Height = 96,
            Fill = Brush.Parse("#ef4444"),
            HorizontalAlignment = HorizontalAlignment.Left,
            IsVisible = false,
            IsHitTestVisible = false,
            ZIndex = 40
        };

        _timelineZoomHost = new Grid
        {
            RowDefinitions = new RowDefinitions("22, 96"),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        Grid.SetRow(_rulerCanvas, 0);
        Grid.SetRow(_tracksCanvas, 1);
        Grid.SetRow(_exportOverlayCanvas, 1);
        Grid.SetRow(_playheadLine, 1);
        _timelineZoomHost.Children.Add(_rulerCanvas);
        _timelineZoomHost.Children.Add(_tracksCanvas);
        _timelineZoomHost.Children.Add(_exportOverlayCanvas);
        _timelineZoomHost.Children.Add(_playheadLine);

        _timelineScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _timelineZoomHost
        };
        _timelineScroll.SizeChanged += (_, _) => RedrawTimelineCanvas();
        _timelineScroll.PointerWheelChanged += (_, e) =>
        {
            if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
            e.Handled = true;
            int nextIdx = Math.Clamp(_zoomCombo.SelectedIndex + (e.Delta.Y > 0 ? 1 : -1), 0, 4);
            _zoomCombo.SelectedIndex = nextIdx;
        };

        WireTimelineMouseInteractions();

        var timelineFrame = new Border
        {
            Background = Brush.Parse("#090e1a"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            ClipToBounds = true,
            Child = _timelineScroll
        };

        var rightPane = new Grid
        {
            RowDefinitions = new RowDefinitions("*, Auto, Auto")
        };
        Grid.SetRow(videoViewport, 0);
        Grid.SetRow(transportBar, 1);
        Grid.SetRow(timelineFrame, 2);
        rightPane.Children.Add(videoViewport);
        rightPane.Children.Add(transportBar);
        rightPane.Children.Add(timelineFrame);

        var outerSplit = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("305, 12, *")
        };
        Grid.SetColumn(leftSidebar, 0);
        Grid.SetColumn(rightPane, 2);
        outerSplit.Children.Add(leftSidebar);
        outerSplit.Children.Add(rightPane);

        Child = outerSplit;

        _playheadTicker = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _playheadTicker.Tick += (_, _) => TickPlayheadVisual();

        AttachedToVisualTree += (_, _) =>
        {
            BindViewportHeightToHostWindow();
            if (_hasActiveStream && !_playheadTicker.IsEnabled)
            {
                _playheadTicker.Start();
            }
        };

        Loaded += async (_, _) =>
        {
            BindViewportHeightToHostWindow();
            if (_archiveInitialLoadCompleted)
            {
                RedrawTimelineCanvas();
                return;
            }
            _archiveInitialLoadCompleted = true;
            try
            {
                await PopulateArchiveSourcesAndRetentionAsync();
                RedrawTimelineCanvas();
            }
            catch (Exception ex)
            {
                CtsDiagnostics.Error("CTS-STREAM-UI", $"Archive initial load error: {ex.Message}");
            }
        };

        DetachedFromVisualTree += (_, _) =>
        {
            UnbindHostWindowBoundsHandler();
            _playheadTicker.Stop();
        };
    }

    private static string SanitiseFileToken(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            bool ok = (c >= 'A' && c <= 'Z') ||
                      (c >= 'a' && c <= 'z') ||
                      (c >= '0' && c <= '9') ||
                      c == '_' || c == '-';
            sb.Append(ok ? c : '_');
        }
        return sb.Length > 0 ? sb.ToString() : "CTS";
    }

    private bool _archiveInitialLoadCompleted;
    private Window? _boundHostWindow;
    private EventHandler<AvaloniaPropertyChangedEventArgs>? _hostWindowBoundsHandler;

    private void UnbindHostWindowBoundsHandler()
    {
        if (_boundHostWindow != null && _hostWindowBoundsHandler != null)
        {
            _boundHostWindow.PropertyChanged -= _hostWindowBoundsHandler;
        }
        _boundHostWindow = null;
        _hostWindowBoundsHandler = null;
    }

    private void BindViewportHeightToHostWindow()
    {
        if (TopLevel.GetTopLevel(this) is not Window hostWin) return;
        if (ReferenceEquals(_boundHostWindow, hostWin))
        {
            if (hostWin.Bounds.Height > 420)
            {
                Height = Math.Clamp(hostWin.Bounds.Height - 175, 580, 1400);
            }
            return;
        }

        UnbindHostWindowBoundsHandler();

        void SyncHeight()
        {
            if (hostWin.Bounds.Height > 420)
            {
                Height = Math.Clamp(hostWin.Bounds.Height - 175, 580, 1400);
            }
        }

        SyncHeight();
        _boundHostWindow = hostWin;
        _hostWindowBoundsHandler = (_, e) =>
        {
            if (e.Property == BoundsProperty) SyncHeight();
        };
        hostWin.PropertyChanged += _hostWindowBoundsHandler;
    }

    private static Button MakeDeckBtn(string label, string hexBg, string? tip = null)
    {
        var b = new Button
        {
            Content = label,
            Background = Brush.Parse(hexBg),
            Foreground = Brushes.White,
            FontWeight = FontWeight.SemiBold,
            FontSize = 11,
            Padding = new Thickness(9, 6)
        };
        if (!string.IsNullOrEmpty(tip)) ToolTip.SetTip(b, tip);
        return b;
    }

    private static Control WrapGap(Control c)
    {
        c.Margin = new Thickness(0, 0, 6, 0);
        return c;
    }

    private static Control WrapLabel(string text) => new TextBlock
    {
        Text = text,
        FontSize = 10,
        FontWeight = FontWeight.Bold,
        Foreground = Brush.Parse("#94a3b8"),
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(4, 0, 5, 0)
    };

    private DateTime SelectedLocalDay => _monthCalendar.SelectedDate;

    private async Task RefreshCalendarMonthIndicatorsAsync()
    {
        int reqGen = System.Threading.Interlocked.Increment(ref _calendarFetchGen);
        string monthStr = _monthCalendar.DisplayMonth.ToString("yyyy-MM", CultureInfo.InvariantCulture);

        string url = $"{_archivePrefix}/calendar?month={Uri.EscapeDataString(monthStr)}";
        if (_selectedSourceIds.Count > 0)
        {
            string csv = string.Join(",", _selectedSourceIds.Select(Uri.EscapeDataString));
            url += $"&sources={csv}";
        }

        CtsDiagnostics.Trace("CTS-CALENDAR-UI", $"Fetching monthly recording indicators: GET {url}");
        GatewayApiResult res = await _api.GetAsync(url, silentPoll: true);
        if (reqGen != System.Threading.Volatile.Read(ref _calendarFetchGen) || !res.IsSuccess)
        {
            return;
        }

        var parsed = new Dictionary<string, CtsCalendarDayActivity>(StringComparer.Ordinal);
        try
        {
            using JsonDocument doc = JsonDocument.Parse(res.BodyText);
            JsonElement daysNode = doc.RootElement.ValueKind == JsonValueKind.Object &&
                                   doc.RootElement.TryGetProperty("days", out JsonElement dProp)
                ? dProp
                : doc.RootElement;

            if (daysNode.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty prop in daysNode.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Object)
                    {
                        int segs = prop.Value.TryGetProperty("segments", out JsonElement sEl) && sEl.TryGetInt32(out int s) ? s : 0;
                        long bytes = prop.Value.TryGetProperty("bytes", out JsonElement bEl) && bEl.TryGetInt64(out long b) ? b : 0L;
                        int evts = prop.Value.TryGetProperty("events", out JsonElement eEl) && eEl.TryGetInt32(out int ev) ? ev : 0;

                        if (segs > 0 || evts > 0)
                        {
                            parsed[prop.Name] = new CtsCalendarDayActivity
                            {
                                Segments = segs,
                                Bytes = bytes,
                                Events = evts
                            };
                        }
                    }
                    else if (prop.Value.ValueKind == JsonValueKind.True ||
                             (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out int cnt) && cnt > 0))
                    {
                        parsed[prop.Name] = new CtsCalendarDayActivity { Segments = 1 };
                    }
                }
            }
            else if (daysNode.ValueKind == JsonValueKind.Array)
            {
                // Agnostic fallback for array-only calendar providers (["YYYY-MM-DD", ...])
                foreach (JsonElement item in daysNode.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        string? dKey = item.GetString();
                        if (!string.IsNullOrWhiteSpace(dKey))
                        {
                            parsed[dKey] = new CtsCalendarDayActivity { Segments = 1 };
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            CtsDiagnostics.Warn("CTS-CALENDAR-UI", $"Failed parsing monthly calendar summary: {ex.Message}");
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (reqGen == System.Threading.Volatile.Read(ref _calendarFetchGen))
            {
                _monthCalendar.SetDayActivities(parsed);
            }
        });
    }

    private async Task PopulateArchiveSourcesAndRetentionAsync()
    {
        CtsDiagnostics.Trace("CTS-STREAM-UI", $"Populating archive sources from '{_inventoryEndpoint}'...");

        GatewayApiResult invRes = await _api.GetAsync(_inventoryEndpoint, silentPoll: true);
        if (invRes.IsSuccess)
        {
            _sourceDirectory.Clear();
            _sourceChecklistStack.Children.Clear();

            List<CtsStreamNodeSummary> nodes = SduiLiveStreamMatrixControl.ParseNodeInventory(invRes.BodyText);

            if (_selectedSourceIds.Count == 0)
            {
                CtsStreamNodeSummary? firstEnabled = nodes.FirstOrDefault(n => n.IsEnabled) ?? nodes.FirstOrDefault();
                if (firstEnabled != null)
                {
                    _selectedSourceIds.Add(firstEnabled.SourceId);
                }
            }

            foreach (CtsStreamNodeSummary node in nodes)
            {
                _sourceDirectory[node.SourceId] = node;
                string labelText = string.IsNullOrWhiteSpace(node.EndpointAddress)
                    ? node.Name
                    : $"{node.Name} ({node.EndpointAddress})";

                var cb = new CheckBox
                {
                    Content = labelText,
                    IsChecked = _selectedSourceIds.Contains(node.SourceId),
                    Foreground = Brushes.White,
                    FontSize = 12
                };

                string capturedId = node.SourceId;
                cb.IsCheckedChanged += async (_, _) =>
                {
                    if (cb.IsChecked == true)
                    {
                        if (_selectedSourceIds.Count >= 4)
                        {
                            cb.IsChecked = false;
                            _exportToastText.Text = "Maximum 4 synced archive streams.";
                            return;
                        }
                        _selectedSourceIds.Add(capturedId);
                    }
                    else
                    {
                        _selectedSourceIds.Remove(capturedId);
                    }

                    await RefreshCalendarMonthIndicatorsAsync();
                };
                _sourceChecklistStack.Children.Add(cb);
            }
        }

        GatewayApiResult retRes = await _api.GetAsync($"{_archivePrefix}/retention", silentPoll: true);
        if (retRes.IsSuccess)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(retRes.BodyText);
                double days = doc.RootElement.TryGetProperty("retention_days", out JsonElement dEl) && dEl.TryGetDouble(out double d) ? d : 0;
                string oldest = doc.RootElement.TryGetProperty("oldest_record", out JsonElement oEl) ? oEl.GetString() ?? "—" : "—";

                _retentionDaysText.Text = $"{days:0.#} DAYS";
                _retentionOldestText.Text = DateTimeOffset.TryParse(oldest, out DateTimeOffset dto)
                    ? $"OLDEST: {dto.ToLocalTime():dd MMM yyyy}"
                    : $"OLDEST: {oldest}";
            }
            catch { }
        }

        await RefreshCalendarMonthIndicatorsAsync();

        if (_selectedSourceIds.Count > 0)
        {
            await LoadTimelinesAndInitialiseMatrixAsync();
        }
    }

    private async Task LoadTimelinesAndInitialiseMatrixAsync()
    {
        if (_selectedSourceIds.Count == 0)
        {
            _exportToastText.Text = "Tick at least 1 stream source on the left first.";
            _exportToastText.Foreground = Brush.Parse("#f59e0b");
            return;
        }

        await StopAllPlaybackAsync();

        DateTime targetDate = SelectedLocalDay;
        string dateStr = targetDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        _playheadDateBadgeText.Text = targetDate.ToString("dd MMM yyyy", CultureInfo.InvariantCulture);

        CtsDiagnostics.Trace("CTS-STREAM-UI", $"Loading archive timelines for {dateStr} ({_selectedSourceIds.Count} source(s))...");

        _timelineSpans.Clear();
        _activityEpochs.Clear();
        _playbackTiles.Clear();
        _playbackMatrixGrid.Children.Clear();
        _focusedSourceId = null;

        int count = _selectedSourceIds.Count;
        int cols = count <= 1 ? 1 : 2;
        _playbackMatrixGrid.Columns = cols;
        _playbackMatrixGrid.Rows = count <= 2 ? 1 : 2;

        GatewayApiResult evtRes = await _api.GetAsync($"{_archivePrefix}/events?date={dateStr}", silentPoll: true);
        if (evtRes.IsSuccess)
        {
            try
            {
                using JsonDocument evtDoc = JsonDocument.Parse(evtRes.BodyText);
                if (evtDoc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty prop in evtDoc.RootElement.EnumerateObject())
                    {
                        var tsList = new List<long>();
                        if (prop.Value.ValueKind == JsonValueKind.Array)
                        {
                            foreach (JsonElement tsEl in prop.Value.EnumerateArray())
                            {
                                if (tsEl.TryGetInt64(out long unixSec)) tsList.Add(unixSec);
                            }
                        }
                        _activityEpochs[prop.Name] = tsList;
                    }
                }
            }
            catch { }
        }

        DateTimeOffset? earliestSegmentUtc = null;
        int totalLoadedSegments = 0;

        foreach (string srcId in _selectedSourceIds)
        {
            GatewayApiResult tlRes = await _api.GetAsync(
                $"{_archivePrefix}/{Uri.EscapeDataString(srcId)}/timeline?date={dateStr}&cb={DateTime.UtcNow.Ticks}",
                silentPoll: true);

            var spans = new List<ArchiveSegmentSpan>();
            if (tlRes.IsSuccess)
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(tlRes.BodyText);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item in doc.RootElement.EnumerateArray())
                        {
                            string cid = item.TryGetProperty("chunk_id", out JsonElement cEl) ? cEl.GetString() ?? "" : "";
                            string sStr = item.TryGetProperty("start_time", out JsonElement sEl) ? sEl.GetString() ?? "" : "";
                            string eStr = item.TryGetProperty("end_time", out JsonElement eEl) ? eEl.GetString() ?? "" : "";

                            if (DateTimeOffset.TryParse(sStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset sUtc))
                            {
                                DateTimeOffset eUtc = DateTimeOffset.TryParse(eStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset parsedEnd) &&
                                                      parsedEnd > sUtc
                                    ? parsedEnd
                                    : sUtc.AddSeconds(60);

                                spans.Add(new ArchiveSegmentSpan
                                {
                                    ChunkId = cid,
                                    StartUtc = sUtc.ToUniversalTime(),
                                    EndUtc = eUtc.ToUniversalTime()
                                });
                            }
                        }
                    }
                }
                catch { }
            }

            spans.Sort((a, b) => a.StartUtc.CompareTo(b.StartUtc));
            _timelineSpans[srcId] = spans;
            totalLoadedSegments += spans.Count;

            if (spans.Count > 0 && (!earliestSegmentUtc.HasValue || spans[0].StartUtc < earliestSegmentUtc.Value))
            {
                earliestSegmentUtc = spans[0].StartUtc;
            }

            CtsStreamNodeSummary meta = _sourceDirectory.TryGetValue(srcId, out CtsStreamNodeSummary? m)
                ? m
                : new CtsStreamNodeSummary { SourceId = srcId, Name = srcId };

            var tile = new CtsStreamTileControl(
                _api,
                srcId,
                meta.Name,
                meta.EndpointAddress,
                streamEndpoint: string.Empty,
                snapshotEndpoint: string.Empty,
                isRecording: false,
                renderWidth: cols == 1 ? 1280 : 854,
                renderHeight: cols == 1 ? 720 : 480,
                cachingMs: 500);

            tile.OnTileDoubleClicked += clicked => ToggleSoloArchiveTile(clicked.SourceId);

            _playbackTiles[srcId] = tile;
            _playbackMatrixGrid.Children.Add(tile);
        }

        _matrixPlaceholderText.IsVisible = _playbackTiles.Count == 0;
        RedrawTimelineCanvas();

        if (earliestSegmentUtc.HasValue)
        {
            _monthCalendar.EnsureDayMarkedHasRecording(targetDate, totalLoadedSegments);
            _exportToastText.Text = string.Empty;
            await SeekSyncedPlaybackToUtcAsync(earliestSegmentUtc.Value);
        }
        else
        {
            _exportToastText.Text = $"No recorded segments on {dateStr}.";
            _exportToastText.Foreground = Brush.Parse("#f59e0b");
        }
    }

    private void ToggleSoloArchiveTile(string sourceId)
    {
        _focusedSourceId = string.Equals(_focusedSourceId, sourceId, StringComparison.OrdinalIgnoreCase)
            ? null
            : sourceId;

        foreach (var (sid, tile) in _playbackTiles)
        {
            tile.IsVisible = string.IsNullOrEmpty(_focusedSourceId) ||
                             sid.Equals(_focusedSourceId, StringComparison.OrdinalIgnoreCase);
        }

        int visCount = _playbackTiles.Values.Count(t => t.IsVisible);
        _playbackMatrixGrid.Columns = visCount <= 1 ? 1 : 2;
        _playbackMatrixGrid.Rows = visCount <= 2 ? 1 : 2;
    }

    private async Task JumpToEnteredLocalTimeAsync()
    {
        string raw = (_jumpTimeInput.Text ?? "00:00:00").Trim();
        if (raw.Length == 5) raw += ":00";
        if (!TimeSpan.TryParse(raw, CultureInfo.InvariantCulture, out TimeSpan tod))
        {
            _exportToastText.Foreground = Brush.Parse("#ef4444");
            _exportToastText.Text = "Enter time as HH:MM:SS (e.g. 14:30:00).";
            return;
        }

        if (_playbackTiles.Count == 0 && _selectedSourceIds.Count > 0)
        {
            await LoadTimelinesAndInitialiseMatrixAsync();
        }
        if (_playbackTiles.Count == 0) return;

        DateTime day = SelectedLocalDay;
        var localTarget = new DateTimeOffset(day.Add(tod), TimeZoneInfo.Local.GetUtcOffset(day));
        await SeekSyncedPlaybackToUtcAsync(localTarget.ToUniversalTime());
        ScrollScrubberToPlayhead();
    }

    private async Task JumpToAdjacentActivityEventAsync(bool forward)
    {
        long curEpoch = GetCurrentPlayheadUtc().ToUnixTimeSeconds();
        List<long> allEvents = _activityEpochs.Values
            .SelectMany(x => x)
            .Distinct()
            .OrderBy(x => x)
            .ToList();

        if (allEvents.Count == 0)
        {
            _exportToastText.Foreground = Brush.Parse("#f59e0b");
            _exportToastText.Text = "No activity triggers logged on selected date.";
            return;
        }

        long? targetEpoch = forward
            ? allEvents.FirstOrDefault(ts => ts > curEpoch + 2)
            : allEvents.LastOrDefault(ts => ts < curEpoch - 2);

        if (!targetEpoch.HasValue || targetEpoch.Value == 0)
        {
            _exportToastText.Foreground = Brush.Parse("#94a3b8");
            _exportToastText.Text = forward ? "At final event of day." : "At earliest event of day.";
            return;
        }

        DateTimeOffset targetUtc = DateTimeOffset.FromUnixTimeSeconds(Math.Max(0, targetEpoch.Value - 2));
        _exportToastText.Foreground = Brush.Parse("#06b6d4");
        _exportToastText.Text = $"Jumped to event @ {targetUtc.ToLocalTime():HH:mm:ss}";
        await SeekSyncedPlaybackToUtcAsync(targetUtc);
        ScrollScrubberToPlayhead();
    }

    private async Task SaveStillSnapshotPngAsync()
    {
        CtsStreamTileControl? targetTile = (!string.IsNullOrEmpty(_focusedSourceId) &&
                                            _playbackTiles.TryGetValue(_focusedSourceId, out CtsStreamTileControl? focused))
            ? focused
            : _playbackTiles.Values.FirstOrDefault();

        if (targetTile == null)
        {
            _exportToastText.Foreground = Brush.Parse("#f59e0b");
            _exportToastText.Text = "No active stream frame to capture.";
            return;
        }

        IStorageProvider? sp = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (sp == null) return;

        DateTimeOffset tsLocal = GetCurrentPlayheadUtc().ToLocalTime();
        IStorageFile? outFile = await sp.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save Evidentiary Frame Still (PNG)",
            SuggestedFileName = $"{_exportFilePrefix}_Still_{SanitiseFileToken(targetTile.SourceTitle)}_{tsLocal:yyyyMMdd_HHmmss}.png",
            DefaultExtension = "png",
            FileTypeChoices = new[]
            {
                new FilePickerFileType("PNG Image") { Patterns = new[] { "*.png" } }
            }
        });

        if (outFile == null) return;

        await using Stream s = await outFile.OpenWriteAsync();
        if (targetTile.TrySaveCurrentFramePng(s))
        {
            _exportToastText.Foreground = Brush.Parse("#10b981");
            _exportToastText.Text = $"Saved frame still '{outFile.Name}'.";
        }
        else
        {
            _exportToastText.Foreground = Brush.Parse("#ef4444");
            _exportToastText.Text = "No decoded frame buffer available yet.";
        }
    }

    private void SetClipMarkerFromPlayhead(bool isStart)
    {
        DateTimeOffset curLocal = GetCurrentPlayheadUtc().ToLocalTime();
        double pct = Math.Clamp(curLocal.TimeOfDay.TotalSeconds / 86400.0, 0.0, 1.0);
        if (isStart) _exportStartPct = pct;
        else _exportEndPct = pct;
        UpdateExportPipsLayout();
        _exportToastText.Foreground = Brush.Parse("#3b82f6");
        _exportToastText.Text = $"Clip {(isStart ? "In" : "Out")} set @ {curLocal:HH:mm:ss}";
    }

    private void ScrollScrubberToPlayhead()
    {
        double totalW = _timelineZoomHost.Width;
        double viewW = _timelineScroll.Bounds.Width;
        if (double.IsNaN(totalW) || totalW <= viewW || viewW <= 0) return;

        DateTimeOffset curLocal = GetCurrentPlayheadUtc().ToLocalTime();
        double pct = Math.Clamp(curLocal.TimeOfDay.TotalSeconds / 86400.0, 0.0, 1.0);
        double targetX = Math.Max(0, (pct * totalW) - (viewW * 0.5));
        _timelineScroll.Offset = new Vector(targetX, 0);
    }

    // ==========================================================================
    // [LANDMARK START: SECTION_ARCHIVE_GAP_SNAP_AND_FIRST_FRAME_SYNC]
    // Snaps playhead across unrecorded gaps and arms stopwatch on first frame
    // ==========================================================================
    private void HandleArchiveTileFirstFrame()
    {
        if (_awaitingFirstFrameAfterSeek && _isPlaying)
        {
            _awaitingFirstFrameAfterSeek = false;
            if (!_playbackStopwatch.IsRunning)
            {
                _playbackStopwatch.Restart();
            }
        }
    }

    private DateTimeOffset ResolvePlayableTargetUtc(DateTimeOffset requestedUtc)
    {
        List<ArchiveSegmentSpan> allSpans = _selectedSourceIds
            .Where(id => _timelineSpans.ContainsKey(id))
            .SelectMany(id => _timelineSpans[id])
            .OrderBy(s => s.StartUtc)
            .ToList();

        if (allSpans.Count == 0)
        {
            return requestedUtc;
        }

        if (allSpans.Any(s => requestedUtc >= s.StartUtc && requestedUtc < s.EndUtc))
        {
            return requestedUtc;
        }

        ArchiveSegmentSpan? nextSpan = allSpans.FirstOrDefault(s => s.StartUtc > requestedUtc);
        if (nextSpan != null)
        {
            _exportToastText.Foreground = Brush.Parse("#06b6d4");
            _exportToastText.Text = $"Snapped across gap to {nextSpan.StartUtc.ToLocalTime():HH:mm:ss}";
            return nextSpan.StartUtc;
        }

        return allSpans[^1].StartUtc;
    }

    private async Task SeekSyncedPlaybackToUtcAsync(DateTimeOffset targetUtc)
    {
        _playheadAnchorUtc = ResolvePlayableTargetUtc(targetUtc.ToUniversalTime());
        _playbackStopwatch.Reset();
        _awaitingFirstFrameAfterSeek = true;
        _hasActiveStream = true;
        _isPlaying = true;

        _playPauseBtn.Content = "⏸ PAUSE";
        _playPauseBtn.Background = Brush.Parse("#b91c1c");
        _playheadLine.IsVisible = true;

        string isoStart = Uri.EscapeDataString(
            _playheadAnchorUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));

        CtsDiagnostics.Trace("CTS-STREAM-UI", $"Seeking synced playback to {_playheadAnchorUtc:O} across {_playbackTiles.Count} tile(s)");

        var tasks = new List<Task>();
        foreach (var (srcId, tile) in _playbackTiles)
        {
            tile.OnStreamFirstFrame -= HandleArchiveTileFirstFrame;
            tile.OnStreamFirstFrame += HandleArchiveTileFirstFrame;

            string streamUrl = $"{_archivePrefix}/stream/{Uri.EscapeDataString(srcId)}?start={isoStart}";
            tasks.Add(tile.NavigateStreamAsync(streamUrl, _playbackRate));
        }

        await Task.WhenAll(tasks);

        if (!_playheadTicker.IsEnabled)
        {
            _playheadTicker.Start();
        }
        TickPlayheadVisual();
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_ARCHIVE_GAP_SNAP_AND_FIRST_FRAME_SYNC]
    // ==========================================================================

    private DateTimeOffset GetCurrentPlayheadUtc()
    {
        if (!_hasActiveStream)
        {
            DateTime localDay = SelectedLocalDay;
            return new DateTimeOffset(localDay, TimeZoneInfo.Local.GetUtcOffset(localDay)).ToUniversalTime();
        }

        double elapsedSec = _playbackStopwatch.Elapsed.TotalSeconds * _playbackRate;
        return _playheadAnchorUtc.AddSeconds(elapsedSec);
    }

    private void TogglePlayPause()
    {
        if (!_hasActiveStream)
        {
            if (_selectedSourceIds.Count > 0)
            {
                _ = LoadTimelinesAndInitialiseMatrixAsync();
            }
            return;
        }

        if (_isPlaying)
        {
            _playheadAnchorUtc = GetCurrentPlayheadUtc();
            _playbackStopwatch.Reset();
            _isPlaying = false;
            foreach (CtsStreamTileControl tile in _playbackTiles.Values) tile.SetPaused(true);

            _playPauseBtn.Content = "▶ PLAY";
            _playPauseBtn.Background = Brush.Parse("#007b5f");
        }
        else
        {
            _isPlaying = true;
            _playbackStopwatch.Restart();
            foreach (CtsStreamTileControl tile in _playbackTiles.Values) tile.SetPaused(false);

            _playPauseBtn.Content = "⏸ PAUSE";
            _playPauseBtn.Background = Brush.Parse("#b91c1c");
        }
    }

    private void UpdatePlaybackRate(float newRate)
    {
        if (_hasActiveStream)
        {
            _playheadAnchorUtc = GetCurrentPlayheadUtc();
            if (_isPlaying) _playbackStopwatch.Restart();
            else _playbackStopwatch.Reset();
        }

        _playbackRate = newRate;
        foreach (CtsStreamTileControl tile in _playbackTiles.Values)
        {
            tile.SetPlaybackRate(newRate);
        }
    }

    private async Task StepRelativeSecondsAsync(int deltaSeconds)
    {
        if (!_hasActiveStream) return;
        await SeekSyncedPlaybackToUtcAsync(GetCurrentPlayheadUtc().AddSeconds(deltaSeconds));
    }

    private async Task StopAllPlaybackAsync()
    {
        _playheadTicker.Stop();
        _playbackStopwatch.Reset();
        _isPlaying = false;
        _hasActiveStream = false;

        _playPauseBtn.Content = "▶ PLAY";
        _playPauseBtn.Background = Brush.Parse("#007b5f");

        foreach (CtsStreamTileControl tile in _playbackTiles.Values)
        {
            await tile.StopAndReleaseTicketAsync();
        }
    }

    private void TickPlayheadVisual()
    {
        if (!_hasActiveStream) return;

        DateTimeOffset curLocal = GetCurrentPlayheadUtc().ToLocalTime();
        _playheadDateBadgeText.Text = curLocal.ToString("dd MMM yyyy", CultureInfo.InvariantCulture);
        _playheadClockText.Text = curLocal.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

        double totalW = _timelineZoomHost.Width;
        if (double.IsNaN(totalW) || totalW <= 0) return;

        double pct = Math.Clamp(curLocal.TimeOfDay.TotalSeconds / 86400.0, 0.0, 1.0);
        _playheadLine.Margin = new Thickness(pct * totalW, 0, 0, 0);
    }

    private void RedrawTimelineCanvas()
    {
        double viewportW = _timelineScroll.Bounds.Width;
        if (viewportW <= 20) viewportW = 860;

        double totalW = viewportW * _zoomMultiplier;
        _timelineZoomHost.Width = totalW;
        _rulerCanvas.Width = totalW;
        _tracksCanvas.Width = totalW;
        _exportOverlayCanvas.Width = totalW;

        _rulerCanvas.Children.Clear();
        _tracksCanvas.Children.Clear();

        int stepMins = _zoomMultiplier switch
        {
            4   => 15,
            24  => 5,
            96  => 1,
            288 => 1,
            _   => 60
        };

        for (int m = 0; m < 24 * 60; m += stepMins)
        {
            double x = (m / 1440.0) * totalW;
            var tick = new Rectangle
            {
                Width = 1,
                Height = 6,
                Fill = Brush.Parse("#475569")
            };
            Canvas.SetLeft(tick, x);
            Canvas.SetTop(tick, 15);
            _rulerCanvas.Children.Add(tick);

            var lbl = new TextBlock
            {
                Text = TimeSpan.FromMinutes(m).ToString(@"hh\:mm", CultureInfo.InvariantCulture),
                FontSize = 9,
                FontFamily = new FontFamily("Consolas, Monospace"),
                Foreground = Brush.Parse("#94a3b8")
            };
            Canvas.SetLeft(lbl, x + 3);
            Canvas.SetTop(lbl, 1);
            _rulerCanvas.Children.Add(lbl);
        }

        List<string> sources = _selectedSourceIds.ToList();
        if (sources.Count == 0) return;

        DateTime localDay = SelectedLocalDay;
        var localMidnight = new DateTimeOffset(localDay, TimeZoneInfo.Local.GetUtcOffset(localDay));
        long midnightEpoch = localMidnight.ToUnixTimeSeconds();

        double laneH = Math.Max(20.0, 92.0 / sources.Count);
        for (int idx = 0; idx < sources.Count; idx++)
        {
            string srcId = sources[idx];
            double laneTop = idx * laneH;

            if (_timelineSpans.TryGetValue(srcId, out List<ArchiveSegmentSpan>? spans))
            {
                foreach (ArchiveSegmentSpan span in spans)
                {
                    double startSec = (span.StartUtc - localMidnight).TotalSeconds;
                    double endSec = (span.EndUtc - localMidnight).TotalSeconds;
                    if (endSec <= 0 || startSec >= 86400) continue;

                    double clampedStart = Math.Clamp(startSec, 0, 86400);
                    double clampedEnd = Math.Clamp(endSec, 0, 86400);

                    var block = new Rectangle
                    {
                        Width = Math.Max(1.5, ((clampedEnd - clampedStart) / 86400.0) * totalW),
                        Height = Math.Max(12, laneH - 4),
                        Fill = Brush.Parse("#007b5f"),
                        Opacity = 0.85,
                        IsHitTestVisible = false
                    };
                    Canvas.SetLeft(block, (clampedStart / 86400.0) * totalW);
                    Canvas.SetTop(block, laneTop + 2);
                    _tracksCanvas.Children.Add(block);
                }
            }

            if (_activityEpochs.TryGetValue(srcId, out List<long>? events))
            {
                foreach (long evTs in events)
                {
                    long off = evTs - midnightEpoch;
                    if (off is < 0 or >= 86400) continue;

                    var spike = new Rectangle
                    {
                        Width = 2.5,
                        Height = Math.Max(12, laneH - 2),
                        Fill = Brush.Parse("#06b6d4"),
                        IsHitTestVisible = false
                    };
                    Canvas.SetLeft(spike, (off / 86400.0) * totalW);
                    Canvas.SetTop(spike, laneTop + 1);
                    _tracksCanvas.Children.Add(spike);
                }
            }
        }

        UpdateExportPipsLayout();
        TickPlayheadVisual();
    }

    private void WireTimelineMouseInteractions()
    {
        _tracksCanvas.PointerPressed += async (_, e) =>
        {
            if (_draggingPip != null || _tracksCanvas.Bounds.Width <= 0 || _playbackTiles.Count == 0)
            {
                return;
            }

            double clickX = Math.Clamp(e.GetPosition(_tracksCanvas).X, 0, _tracksCanvas.Bounds.Width);
            double pct = clickX / _tracksCanvas.Bounds.Width;

            DateTime localDay = SelectedLocalDay;
            var localMidnight = new DateTimeOffset(localDay, TimeZoneInfo.Local.GetUtcOffset(localDay));
            DateTimeOffset clickedUtc = localMidnight.AddSeconds(pct * 86400.0).ToUniversalTime();

            _jumpTimeInput.Text = clickedUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            await SeekSyncedPlaybackToUtcAsync(clickedUtc);
        };

        void ArmPipDrag(Border pip, PointerPressedEventArgs e)
        {
            _draggingPip = pip;
            e.Pointer.Capture(pip);
            e.Handled = true;
        }

        _exportStartPip.PointerPressed += (_, e) => ArmPipDrag(_exportStartPip, e);
        _exportEndPip.PointerPressed += (_, e) => ArmPipDrag(_exportEndPip, e);

        _exportOverlayCanvas.PointerMoved += (_, e) =>
        {
            if (_draggingPip == null || _exportOverlayCanvas.Bounds.Width <= 0) return;

            double x = Math.Clamp(e.GetPosition(_exportOverlayCanvas).X, 0, _exportOverlayCanvas.Bounds.Width);
            double pct = x / _exportOverlayCanvas.Bounds.Width;

            if (ReferenceEquals(_draggingPip, _exportStartPip)) _exportStartPct = pct;
            else _exportEndPct = pct;

            UpdateExportPipsLayout();
        };

        _exportOverlayCanvas.PointerReleased += (_, e) =>
        {
            if (_draggingPip != null)
            {
                e.Pointer.Capture(null);
                _draggingPip = null;
                e.Handled = true;
            }
        };
    }

    private void ToggleExportSelectionMode()
    {
        _isExportMode = !_isExportMode;
        if (_isExportMode)
        {
            DateTimeOffset curLocal = GetCurrentPlayheadUtc().ToLocalTime();
            double centerPct = Math.Clamp(curLocal.TimeOfDay.TotalSeconds / 86400.0, 0.03, 0.97);
            _exportStartPct = Math.Max(0.0, centerPct - 0.015);
            _exportEndPct = Math.Min(1.0, centerPct + 0.015);

            _exportModeBtn.Content = "✕ Cancel Clip";
            _exportModeBtn.Background = Brush.Parse("#b91c1c");
            _setInBtn.IsVisible = true;
            _setOutBtn.IsVisible = true;
            _saveClipBtn.IsVisible = true;
            _exportOverlayCanvas.IsVisible = true;
            UpdateExportPipsLayout();
        }
        else
        {
            _exportModeBtn.Content = "✂ Clip Range";
            _exportModeBtn.Background = Brush.Parse("#3f5bca");
            _setInBtn.IsVisible = false;
            _setOutBtn.IsVisible = false;
            _saveClipBtn.IsVisible = false;
            _exportOverlayCanvas.IsVisible = false;
        }
    }

    private void UpdateExportPipsLayout()
    {
        double w = _timelineZoomHost.Width;
        if (double.IsNaN(w) || w <= 0) return;

        double leftPct = Math.Min(_exportStartPct, _exportEndPct);
        double rightPct = Math.Max(_exportStartPct, _exportEndPct);

        Canvas.SetLeft(_exportStartPip, (_exportStartPct * w) - 5);
        Canvas.SetLeft(_exportEndPip, (_exportEndPct * w) - 5);
        Canvas.SetLeft(_exportHighlightRect, leftPct * w);
        _exportHighlightRect.Width = Math.Max(2, (rightPct - leftPct) * w);
    }

    private async Task ExportSelectedMp4ClipAsync()
    {
        string? primarySourceId = !string.IsNullOrEmpty(_focusedSourceId)
            ? _focusedSourceId
            : _selectedSourceIds.FirstOrDefault();

        if (string.IsNullOrEmpty(primarySourceId))
        {
            _exportToastText.Text = "Select a stream source before exporting.";
            return;
        }

        double sPct = Math.Min(_exportStartPct, _exportEndPct);
        double ePct = Math.Max(_exportStartPct, _exportEndPct);

        DateTime localDay = SelectedLocalDay;
        var localMidnight = new DateTimeOffset(localDay, TimeZoneInfo.Local.GetUtcOffset(localDay));

        DateTimeOffset startUtc = localMidnight.AddSeconds(sPct * 86400.0).ToUniversalTime();
        DateTimeOffset endUtc = localMidnight.AddSeconds(ePct * 86400.0).ToUniversalTime();

        IStorageProvider? sp = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (sp == null) return;

        string shortToken = SanitiseFileToken(primarySourceId[..Math.Min(8, primarySourceId.Length)]);
        IStorageFile? outFile = await sp.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Lossless Evidentiary MP4 Clip",
            SuggestedFileName = $"{_exportFilePrefix}_{shortToken}_{startUtc.ToLocalTime():yyyyMMdd_HHmmss}.mp4",
            DefaultExtension = "mp4",
            FileTypeChoices = new[]
            {
                new FilePickerFileType("MP4 Video Container") { Patterns = new[] { "*.mp4" } }
            }
        });

        if (outFile == null) return;

        _saveClipBtn.IsEnabled = false;
        _exportToastText.Foreground = Brush.Parse("#d4af37");
        _exportToastText.Text = "Stitching lossless MP4 stream on server...";

        try
        {
            await using Stream dest = await outFile.OpenWriteAsync();
            var payload = new
            {
                source_id = primarySourceId,
                camera_id = primarySourceId,
                start_time = startUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                end_time = endUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)
            };

            var (ok, err) = await _api.DownloadLargeStreamToAsync(
                "POST",
                $"{_archivePrefix}/export",
                payload,
                dest,
                bytes => Dispatcher.UIThread.Post(() =>
                    _exportToastText.Text = $"Downloading MP4: {bytes / (1024.0 * 1024.0):F1} MiB..."));

            if (ok)
            {
                _exportToastText.Foreground = Brush.Parse("#10b981");
                _exportToastText.Text = $"Saved '{outFile.Name}' cleanly.";
                ToggleExportSelectionMode();
            }
            else
            {
                _exportToastText.Foreground = Brush.Parse("#ef4444");
                _exportToastText.Text = $"Export rejected: {err}";
            }
        }
        finally
        {
            _saveClipBtn.IsEnabled = true;
        }
    }
}
// ==============================================================================
// [LANDMARK END: SECTION_SDUI_GAPLESS_ARCHIVE_MATRIX_CONTROL]
// ==============================================================================
