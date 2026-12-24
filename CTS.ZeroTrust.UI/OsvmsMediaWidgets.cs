// ==============================================================================
// CTS ZERO TRUST ENGINE - OSVMS / CELAI VMS SURVEILLANCE & ARCHIVE SDUI WIDGETS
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
using System.Text.Json;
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

internal sealed class OsvmsCameraSummary
{
    public string CameraId { get; init; } = string.Empty;
    public string Name { get; init; } = "Camera";
    public string IpAddress { get; init; } = string.Empty;
    public bool IsEnabled { get; init; }
    public string RecordingMode { get; init; } = "off";
}

// ==============================================================================
// [LANDMARK START: SECTION_OSVMS_LIVE_MATRIX_CONTROL]
// Dynamic multi-camera Live Surveillance Wall (1x1..4x4, Sub/Main & Double-Click Zoom)
// ==============================================================================
public sealed class OsvmsLiveMatrixControl : Border
{
    private readonly DaemonGatewayClient _api;
    private readonly string _camerasEndpoint;
    private readonly string _liveStreamPrefix;
    private readonly string _snapshotPrefix;

    private readonly UniformGrid _matrixGrid;
    private readonly TextBlock _emptyOrStatusText;
    private readonly ComboBox _gridSizeCombo;
    private readonly ComboBox _qualityCombo;

    private readonly List<OsvmsVideoTileControl> _activeTiles = new();
    private List<OsvmsCameraSummary> _activeCameras = new();
    private string? _maximisedCameraId;

    public OsvmsLiveMatrixControl(
        DaemonGatewayClient api,
        string camerasEndpoint,
        string liveStreamPrefix,
        string snapshotPrefix)
    {
        _api = api;
        _camerasEndpoint = string.IsNullOrWhiteSpace(camerasEndpoint) ? "/api/osvms/cameras" : camerasEndpoint.Trim();
        _liveStreamPrefix = string.IsNullOrWhiteSpace(liveStreamPrefix) ? "/api/osvms/streams/live" : liveStreamPrefix.TrimEnd('/');
        _snapshotPrefix = string.IsNullOrWhiteSpace(snapshotPrefix) ? "/api/osvms/cameras" : snapshotPrefix.TrimEnd('/');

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
                    : "SNAPSHOT FALLBACK (Install 64-bit VLC for Live Video)",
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
            _maximisedCameraId = null;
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
        refreshBtn.Click += async (_, _) => await ReloadCameraInventoryAsync();

        var toolbar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*, Auto"),
            Margin = new Thickness(0, 0, 0, 10)
        };

        var leftHeader = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = "LIVE SURVEILLANCE MATRIX",
                    FontSize = 15,
                    FontWeight = FontWeight.Bold,
                    Foreground = Brush.Parse("#d4af37"),
                    VerticalAlignment = VerticalAlignment.Center
                },
                codecBadge
            }
        };

        var rightControls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _qualityCombo, _gridSizeCombo, refreshBtn }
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
            Text = "Querying OSVMS camera inventory over mTLS 1.3...",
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

        Loaded += async (_, _) => await ReloadCameraInventoryAsync();
    }

    public async Task ReloadCameraInventoryAsync()
    {
        _emptyOrStatusText.Text = "Synchronising camera inventory...";
        _emptyOrStatusText.IsVisible = true;

        GatewayApiResult res = await _api.GetAsync(_camerasEndpoint, silentPoll: true);
        if (!res.IsSuccess)
        {
            _emptyOrStatusText.Text = $"Unable to reach OSVMS camera ledger (HTTP {res.StatusCode}).";
            return;
        }

        _activeCameras = ParseCameraList(res.BodyText).Where(c => c.IsEnabled).ToList();
        RebuildMatrixTiles();
    }

    private void RebuildMatrixTiles()
    {
        _matrixGrid.Children.Clear();
        _activeTiles.Clear();

        if (_activeCameras.Count == 0)
        {
            _emptyOrStatusText.Text = "No active cameras enabled in this tenancy. Enable cameras in the Commissioning / Config tab.";
            _emptyOrStatusText.IsVisible = true;
            return;
        }

        _emptyOrStatusText.IsVisible = false;

        List<OsvmsCameraSummary> visibleCams;
        int cols;

        if (!string.IsNullOrEmpty(_maximisedCameraId))
        {
            OsvmsCameraSummary? match = _activeCameras.FirstOrDefault(c =>
                c.CameraId.Equals(_maximisedCameraId, StringComparison.OrdinalIgnoreCase));
            visibleCams = match != null ? new List<OsvmsCameraSummary> { match } : _activeCameras;
            cols = 1;
        }
        else
        {
            int selectedTag = (_gridSizeCombo.SelectedItem as ComboBoxItem)?.Tag is int t ? t : 0;
            cols = selectedTag > 0
                ? selectedTag
                : (_activeCameras.Count <= 1 ? 1 : (_activeCameras.Count <= 4 ? 2 : (_activeCameras.Count <= 9 ? 3 : 4)));

            visibleCams = _activeCameras.Take(cols * cols).ToList();
        }

        _matrixGrid.Columns = cols;
        _matrixGrid.Rows = cols;

        string baseQuality = (_qualityCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "sub";
        bool isSingleHd = cols == 1;
        string effectiveQuality = isSingleHd ? "main" : baseQuality;

        int renderW = isSingleHd ? 1280 : (cols == 2 ? 854 : 640);
        int renderH = isSingleHd ? 720 : (cols == 2 ? 480 : 360);

        foreach (OsvmsCameraSummary cam in visibleCams)
        {
            string streamPath = $"{_liveStreamPrefix}/{Uri.EscapeDataString(cam.CameraId)}?quality={effectiveQuality}";
            string snapPath = $"{_snapshotPrefix}/{Uri.EscapeDataString(cam.CameraId)}/snapshot";

            var tile = new OsvmsVideoTileControl(
                _api,
                cam.CameraId,
                cam.Name,
                cam.IpAddress,
                streamPath,
                snapPath,
                isRecording: cam.RecordingMode.Equals("always", StringComparison.OrdinalIgnoreCase),
                renderWidth: renderW,
                renderHeight: renderH,
                cachingMs: 400);

            tile.OnTileDoubleClicked += clicked =>
            {
                _maximisedCameraId = string.Equals(_maximisedCameraId, clicked.CameraId, StringComparison.OrdinalIgnoreCase)
                    ? null
                    : clicked.CameraId;
                RebuildMatrixTiles();
            };

            _activeTiles.Add(tile);
            _matrixGrid.Children.Add(tile);
        }
    }

    internal static List<OsvmsCameraSummary> ParseCameraList(string json)
    {
        var list = new List<OsvmsCameraSummary>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return list;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement arr = doc.RootElement;
            if (arr.ValueKind == JsonValueKind.Object && arr.TryGetProperty("rows", out JsonElement rowsProp))
            {
                arr = rowsProp;
            }

            if (arr.ValueKind != JsonValueKind.Array)
            {
                return list;
            }

            foreach (JsonElement el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                string cid = el.TryGetProperty("camera_id", out JsonElement idEl) ? idEl.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(cid)) continue;

                string name = el.TryGetProperty("name", out JsonElement nEl) ? nEl.GetString() ?? cid : cid;
                string ip = el.TryGetProperty("ip_address", out JsonElement ipEl) ? ipEl.GetString() ?? "" : "";
                bool enabled = !el.TryGetProperty("is_enabled", out JsonElement enEl) ||
                               (enEl.ValueKind == JsonValueKind.True ||
                                (enEl.ValueKind == JsonValueKind.String && enEl.GetString()?.Equals("true", StringComparison.OrdinalIgnoreCase) == true));
                string recMode = el.TryGetProperty("recording_mode", out JsonElement rmEl) ? rmEl.GetString() ?? "off" : "off";

                list.Add(new OsvmsCameraSummary
                {
                    CameraId = cid,
                    Name = name,
                    IpAddress = ip,
                    IsEnabled = enabled,
                    RecordingMode = recMode
                });
            }
        }
        catch (Exception ex)
        {
            CtsDiagnostics.Warn("CTS-OSVMS-UI", $"Failed parsing camera list JSON: {ex.Message}");
        }

        return list;
    }
}
// ==============================================================================
// [LANDMARK END: SECTION_OSVMS_LIVE_MATRIX_CONTROL]
// ==============================================================================

// ==============================================================================
// [LANDMARK START: SECTION_OSVMS_GAPLESS_ARCHIVE_MATRIX_CONTROL]
// Multi-Camera Synchronised 24-Hour Zoomable Scrubber & Lossless MP4 Clip Exporter
// ==============================================================================
public sealed class OsvmsArchiveMatrixControl : Border
{
    private sealed class ArchiveSegmentSpan
    {
        public string ChunkId { get; init; } = string.Empty;
        public DateTimeOffset StartUtc { get; init; }
        public DateTimeOffset EndUtc { get; init; }
    }

    private readonly DaemonGatewayClient _api;
    private readonly string _camerasEndpoint;
    private readonly string _archivePrefix;

    private readonly CalendarDatePicker _datePicker;
    private readonly StackPanel _cameraChecklistStack;
    private readonly TextBlock _retentionDaysText;
    private readonly TextBlock _retentionOldestText;
    private readonly UniformGrid _playbackMatrixGrid;
    private readonly TextBlock _matrixPlaceholderText;
    private readonly TextBlock _playheadClockText;
    private readonly TextBlock _exportToastText;

    private readonly Button _playPauseBtn;
    private readonly Button _exportModeBtn;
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

    private readonly HashSet<string> _selectedCameraIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, OsvmsCameraSummary> _cameraDirectory = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<ArchiveSegmentSpan>> _timelineSpans = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<long>> _motionEpochs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, OsvmsVideoTileControl> _playbackTiles = new(StringComparer.OrdinalIgnoreCase);

    private readonly DispatcherTimer _playheadTicker;
    private readonly Stopwatch _playbackStopwatch = new();

    private DateTimeOffset _playheadAnchorUtc;
    private bool _hasActiveStream;
    private bool _isPlaying;
    private float _playbackRate = 1.0f;
    private int _zoomMultiplier = 1;
    private bool _isExportMode;
    private Border? _draggingPip;
    private double _exportStartPct = 0.45;
    private double _exportEndPct = 0.55;

    public OsvmsArchiveMatrixControl(
        DaemonGatewayClient api,
        string camerasEndpoint,
        string archivePrefix)
    {
        _api = api;
        _camerasEndpoint = string.IsNullOrWhiteSpace(camerasEndpoint) ? "/api/osvms/cameras" : camerasEndpoint.Trim();
        _archivePrefix = string.IsNullOrWhiteSpace(archivePrefix) ? "/api/osvms/archive" : archivePrefix.TrimEnd('/');

        Background = Brush.Parse("#1e293b");
        BorderBrush = Brush.Parse("#334155");
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(8);
        Padding = new Thickness(14);
        MinHeight = 640;

        // --- LEFT SIDEBAR: Date Picker, Multi-Sync Checklist & Retention Card ---
        _datePicker = new CalendarDatePicker
        {
            SelectedDate = DateTime.Today,
            SelectedDateFormat = CalendarDatePickerFormat.Custom,
            CustomDateFormatString = "yyyy-MM-dd",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        _cameraChecklistStack = new StackPanel { Spacing = 6 };
        var checklistScroll = new ScrollViewer
        {
            Height = 250,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _cameraChecklistStack
        };

        var fetchBtn = new Button
        {
            Content = "FETCH TIMELINE & SYNC",
            Background = Brush.Parse("#007b5f"),
            Foreground = Brushes.White,
            FontWeight = FontWeight.Bold,
            Padding = new Thickness(12, 10),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        fetchBtn.Click += async (_, _) => await LoadTimelinesAndInitialiseMatrixAsync();

        _retentionDaysText = new TextBlock
        {
            Text = "— DAYS",
            FontSize = 13,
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
            Padding = new Thickness(12, 10),
            Child = new StackPanel
            {
                Spacing = 6,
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

        var leftSidebar = new Border
        {
            Background = Brush.Parse("#141d2e"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14),
            Child = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new TextBlock
                    {
                        Text = "ARCHIVE SEARCH (MULTI-SYNC)",
                        FontSize = 13,
                        FontWeight = FontWeight.Bold,
                        Foreground = Brush.Parse("#d4af37")
                    },
                    new TextBlock { Text = "Target Date (Local)", FontSize = 11, Foreground = Brush.Parse("#94a3b8") },
                    _datePicker,
                    new TextBlock { Text = "Sync Cameras (Max 4)", FontSize = 11, Foreground = Brush.Parse("#94a3b8") },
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
        };

        // --- RIGHT PANE: Video Matrix + Transport/Export Bar + 24-Hour Zoom Scrubber ---
        _playbackMatrixGrid = new UniformGrid
        {
            ColumnSpacing = 4,
            RowSpacing = 4,
            MinHeight = 360
        };
        _matrixPlaceholderText = new TextBlock
        {
            Text = "Select up to 4 cameras on the left and click FETCH TIMELINE & SYNC.",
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

        _playheadClockText = new TextBlock
        {
            Text = "00:00:00",
            FontSize = 14,
            FontWeight = FontWeight.Black,
            FontFamily = new FontFamily("Consolas, Monospace"),
            Foreground = Brush.Parse("#d4af37"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
        };

        var skipBackBtn = new Button { Content = "⏪ -10s", Background = Brush.Parse("#334155"), Foreground = Brushes.White, Padding = new Thickness(10, 6) };
        skipBackBtn.Click += async (_, _) => await StepRelativeSecondsAsync(-10);

        _playPauseBtn = new Button
        {
            Content = "▶ PLAY",
            Background = Brush.Parse("#007b5f"),
            Foreground = Brushes.White,
            FontWeight = FontWeight.Bold,
            Width = 100,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(10, 6)
        };
        _playPauseBtn.Click += (_, _) => TogglePlayPause();

        var stopBtn = new Button { Content = "⏹ STOP", Background = Brush.Parse("#475569"), Foreground = Brushes.White, FontWeight = FontWeight.Bold, Padding = new Thickness(10, 6) };
        stopBtn.Click += async (_, _) => await StopAllPlaybackAsync();

        var skipFwdBtn = new Button { Content = "+10s ⏩", Background = Brush.Parse("#334155"), Foreground = Brushes.White, Padding = new Thickness(10, 6) };
        skipFwdBtn.Click += async (_, _) => await StepRelativeSecondsAsync(10);

        _exportModeBtn = new Button
        {
            Content = "✂ EXPORT CLIP",
            Background = Brush.Parse("#3f5bca"),
            Foreground = Brushes.White,
            FontWeight = FontWeight.Bold,
            Padding = new Thickness(12, 6)
        };
        _exportModeBtn.Click += (_, _) => ToggleExportSelectionMode();

        _saveClipBtn = new Button
        {
            Content = "💾 SAVE MP4",
            IsVisible = false,
            Background = Brush.Parse("#007b5f"),
            Foreground = Brushes.White,
            FontWeight = FontWeight.Bold,
            Padding = new Thickness(12, 6)
        };
        _saveClipBtn.Click += async (_, _) => await ExportSelectedMp4ClipAsync();

        _speedCombo = new ComboBox
        {
            Width = 85,
            SelectedIndex = 1,
            ItemsSource = new[]
            {
                new ComboBoxItem { Content = "0.5x", Tag = 0.5f },
                new ComboBoxItem { Content = "1.0x", Tag = 1.0f },
                new ComboBoxItem { Content = "2.0x", Tag = 2.0f },
                new ComboBoxItem { Content = "4.0x", Tag = 4.0f }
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
            Width = 105,
            SelectedIndex = 0,
            ItemsSource = new[]
            {
                new ComboBoxItem { Content = "24 HR",  Tag = 1 },
                new ComboBoxItem { Content = "12 HR",  Tag = 2 },
                new ComboBoxItem { Content = "1 HR",   Tag = 24 },
                new ComboBoxItem { Content = "15 MIN", Tag = 96 }
            }
        };
        _zoomCombo.SelectionChanged += (_, _) =>
        {
            if (_zoomCombo.SelectedItem is ComboBoxItem item && item.Tag is int mult)
            {
                _zoomMultiplier = mult;
                RedrawTimelineCanvas();
            }
        };

        _exportToastText = new TextBlock
        {
            Text = string.Empty,
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brush.Parse("#10b981"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0)
        };

        var transportBar = new Border
        {
            Background = Brush.Parse("#141d2e"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 8),
            Margin = new Thickness(0, 8, 0, 8),
            Child = new WrapPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    _playheadClockText,
                    WrapGap(skipBackBtn),
                    WrapGap(_playPauseBtn),
                    WrapGap(stopBtn),
                    WrapGap(skipFwdBtn),
                    WrapGap(_exportModeBtn),
                    WrapGap(_saveClipBtn),
                    WrapLabel("SPEED:"),
                    WrapGap(_speedCombo),
                    WrapLabel("ZOOM:"),
                    WrapGap(_zoomCombo),
                    _exportToastText
                }
            }
        };

        // --- 24-HOUR ZOOMABLE TIMELINE SCRUBBER CANVAS ---
        _rulerCanvas = new Canvas { Height = 22, Background = Brush.Parse("#090e1a") };
        _tracksCanvas = new Canvas
        {
            Height = 104,
            Background = Brush.Parse("#0f172a"),
            Cursor = new Cursor(StandardCursorType.Cross)
        };

        _exportHighlightRect = new Rectangle
        {
            Fill = Brush.Parse("#383b82f6"),
            Height = 104,
            IsHitTestVisible = false
        };
        _exportStartPip = new Border
        {
            Width = 10,
            Height = 104,
            Background = Brush.Parse("#3b82f6"),
            BorderBrush = Brushes.White,
            BorderThickness = new Thickness(1),
            Cursor = new Cursor(StandardCursorType.SizeWestEast)
        };
        _exportEndPip = new Border
        {
            Width = 10,
            Height = 104,
            Background = Brush.Parse("#ef4444"),
            BorderBrush = Brushes.White,
            BorderThickness = new Thickness(1),
            Cursor = new Cursor(StandardCursorType.SizeWestEast)
        };

        _exportOverlayCanvas = new Canvas
        {
            Height = 104,
            IsVisible = false,
            Children = { _exportHighlightRect, _exportStartPip, _exportEndPip }
        };

        _playheadLine = new Rectangle
        {
            Width = 2.5,
            Height = 104,
            Fill = Brush.Parse("#ef4444"),
            HorizontalAlignment = HorizontalAlignment.Left,
            IsVisible = false,
            IsHitTestVisible = false,
            ZIndex = 40
        };

        _timelineZoomHost = new Grid
        {
            RowDefinitions = new RowDefinitions("22, 104"),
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
            ColumnDefinitions = new ColumnDefinitions("280, 14, *")
        };
        Grid.SetColumn(leftSidebar, 0);
        Grid.SetColumn(rightPane, 2);
        outerSplit.Children.Add(leftSidebar);
        outerSplit.Children.Add(rightPane);

        Child = outerSplit;

        _playheadTicker = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _playheadTicker.Tick += (_, _) => TickPlayheadVisual();

        Loaded += async (_, _) =>
        {
            await PopulateArchiveCamerasAndRetentionAsync();
            RedrawTimelineCanvas();
        };

        DetachedFromVisualTree += (_, _) => _playheadTicker.Stop();
    }

    private static Control WrapGap(Control c)
    {
        c.Margin = new Thickness(0, 0, 8, 0);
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

    private async Task PopulateArchiveCamerasAndRetentionAsync()
    {
        GatewayApiResult camRes = await _api.GetAsync(_camerasEndpoint, silentPoll: true);
        if (camRes.IsSuccess)
        {
            _cameraDirectory.Clear();
            _cameraChecklistStack.Children.Clear();

            foreach (OsvmsCameraSummary cam in OsvmsLiveMatrixControl.ParseCameraList(camRes.BodyText))
            {
                _cameraDirectory[cam.CameraId] = cam;
                var cb = new CheckBox
                {
                    Content = $"{cam.Name} ({cam.IpAddress})",
                    IsChecked = _selectedCameraIds.Contains(cam.CameraId),
                    Foreground = Brushes.White,
                    FontSize = 12
                };

                string capturedId = cam.CameraId;
                cb.IsCheckedChanged += (_, _) =>
                {
                    if (cb.IsChecked == true)
                    {
                        if (_selectedCameraIds.Count >= 4)
                        {
                            cb.IsChecked = false;
                            _exportToastText.Text = "Maximum 4 synced archive cameras.";
                            return;
                        }
                        _selectedCameraIds.Add(capturedId);
                    }
                    else
                    {
                        _selectedCameraIds.Remove(capturedId);
                    }
                };
                _cameraChecklistStack.Children.Add(cb);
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
    }

    private async Task LoadTimelinesAndInitialiseMatrixAsync()
    {
        if (_selectedCameraIds.Count == 0)
        {
            _exportToastText.Text = "Tick at least 1 camera on the left first.";
            _exportToastText.Foreground = Brush.Parse("#f59e0b");
            return;
        }

        await StopAllPlaybackAsync();

        DateTime targetDate = (_datePicker.SelectedDate ?? DateTime.Today).Date;
        string dateStr = targetDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        _timelineSpans.Clear();
        _motionEpochs.Clear();
        _playbackTiles.Clear();
        _playbackMatrixGrid.Children.Clear();

        int count = _selectedCameraIds.Count;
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
                        _motionEpochs[prop.Name] = tsList;
                    }
                }
            }
            catch { }
        }

        DateTimeOffset? earliestSegmentUtc = null;

        foreach (string camId in _selectedCameraIds)
        {
            GatewayApiResult tlRes = await _api.GetAsync(
                $"{_archivePrefix}/{Uri.EscapeDataString(camId)}/timeline?date={dateStr}&cb={DateTime.UtcNow.Ticks}",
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
            _timelineSpans[camId] = spans;

            if (spans.Count > 0 && (!earliestSegmentUtc.HasValue || spans[0].StartUtc < earliestSegmentUtc.Value))
            {
                earliestSegmentUtc = spans[0].StartUtc;
            }

            OsvmsCameraSummary meta = _cameraDirectory.TryGetValue(camId, out OsvmsCameraSummary? m)
                ? m
                : new OsvmsCameraSummary { CameraId = camId, Name = camId };

            var tile = new OsvmsVideoTileControl(
                _api,
                camId,
                meta.Name,
                meta.IpAddress,
                streamEndpoint: string.Empty,
                snapshotEndpoint: string.Empty,
                isRecording: false,
                renderWidth: cols == 1 ? 1280 : 854,
                renderHeight: cols == 1 ? 720 : 480,
                cachingMs: 500);

            _playbackTiles[camId] = tile;
            _playbackMatrixGrid.Children.Add(tile);
        }

        _matrixPlaceholderText.IsVisible = _playbackTiles.Count == 0;
        RedrawTimelineCanvas();

        if (earliestSegmentUtc.HasValue)
        {
            await SeekSyncedPlaybackToUtcAsync(earliestSegmentUtc.Value);
        }
        else
        {
            _exportToastText.Text = $"No recorded segments found on {dateStr}.";
            _exportToastText.Foreground = Brush.Parse("#f59e0b");
        }
    }

    /// <summary>
    /// Opens OSVMS's continuous gapless fMP4 archive stream starting at targetUtc
    /// across all selected cameras simultaneously (zero 60-second chunk stall).
    /// </summary>
    private async Task SeekSyncedPlaybackToUtcAsync(DateTimeOffset targetUtc)
    {
        _playheadAnchorUtc = targetUtc.ToUniversalTime();
        _playbackStopwatch.Reset();
        _hasActiveStream = true;
        _isPlaying = true;

        _playPauseBtn.Content = "⏸ PAUSE";
        _playPauseBtn.Background = Brush.Parse("#b91c1c");
        _playheadLine.IsVisible = true;

        string isoStart = Uri.EscapeDataString(_playheadAnchorUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
        bool stopwatchArmed = false;

        var tasks = new List<Task>();
        foreach (var (camId, tile) in _playbackTiles)
        {
            string streamUrl = $"{_archivePrefix}/stream/{Uri.EscapeDataString(camId)}?start={isoStart}";
            tile.OnStreamFirstFrame += () =>
            {
                if (!stopwatchArmed && _isPlaying)
                {
                    stopwatchArmed = true;
                    _playbackStopwatch.Restart();
                }
            };
            tasks.Add(tile.NavigateStreamAsync(streamUrl, _playbackRate));
        }

        await Task.WhenAll(tasks);

        if (!_playheadTicker.IsEnabled)
        {
            _playheadTicker.Start();
        }
        TickPlayheadVisual();
    }

    private DateTimeOffset GetCurrentPlayheadUtc()
    {
        if (!_hasActiveStream)
        {
            DateTime localDay = (_datePicker.SelectedDate ?? DateTime.Today).Date;
            return new DateTimeOffset(localDay, TimeZoneInfo.Local.GetUtcOffset(localDay)).ToUniversalTime();
        }

        double elapsedSec = _playbackStopwatch.Elapsed.TotalSeconds * _playbackRate;
        return _playheadAnchorUtc.AddSeconds(elapsedSec);
    }

    private void TogglePlayPause()
    {
        if (!_hasActiveStream)
        {
            return;
        }

        if (_isPlaying)
        {
            _playheadAnchorUtc = GetCurrentPlayheadUtc();
            _playbackStopwatch.Reset();
            _isPlaying = false;
            foreach (OsvmsVideoTileControl tile in _playbackTiles.Values) tile.SetPaused(true);

            _playPauseBtn.Content = "▶ PLAY";
            _playPauseBtn.Background = Brush.Parse("#007b5f");
        }
        else
        {
            _isPlaying = true;
            _playbackStopwatch.Restart();
            foreach (OsvmsVideoTileControl tile in _playbackTiles.Values) tile.SetPaused(false);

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
        foreach (OsvmsVideoTileControl tile in _playbackTiles.Values)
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

        foreach (OsvmsVideoTileControl tile in _playbackTiles.Values)
        {
            await tile.StopAndReleaseTicketAsync();
        }
    }

    private void TickPlayheadVisual()
    {
        if (!_hasActiveStream) return;

        DateTimeOffset curLocal = GetCurrentPlayheadUtc().ToLocalTime();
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
            2  => 30,
            24 => 5,
            96 => 1,
            _  => 60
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

        List<string> cams = _selectedCameraIds.ToList();
        if (cams.Count == 0) return;

        DateTime localDay = (_datePicker.SelectedDate ?? DateTime.Today).Date;
        var localMidnight = new DateTimeOffset(localDay, TimeZoneInfo.Local.GetUtcOffset(localDay));
        long midnightEpoch = localMidnight.ToUnixTimeSeconds();

        double laneH = Math.Max(22.0, 100.0 / cams.Count);
        for (int idx = 0; idx < cams.Count; idx++)
        {
            string camId = cams[idx];
            double laneTop = idx * laneH;

            if (_timelineSpans.TryGetValue(camId, out List<ArchiveSegmentSpan>? spans))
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
                        Opacity = 0.82,
                        IsHitTestVisible = false
                    };
                    Canvas.SetLeft(block, (clampedStart / 86400.0) * totalW);
                    Canvas.SetTop(block, laneTop + 2);
                    _tracksCanvas.Children.Add(block);
                }
            }

            if (_motionEpochs.TryGetValue(camId, out List<long>? events))
            {
                foreach (long evTs in events)
                {
                    long off = evTs - midnightEpoch;
                    if (off is < 0 or >= 86400) continue;

                    var spike = new Rectangle
                    {
                        Width = 2,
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

            DateTime localDay = (_datePicker.SelectedDate ?? DateTime.Today).Date;
            var localMidnight = new DateTimeOffset(localDay, TimeZoneInfo.Local.GetUtcOffset(localDay));
            DateTimeOffset clickedUtc = localMidnight.AddSeconds(pct * 86400.0).ToUniversalTime();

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

            if (ReferenceEquals(_draggingPip, _exportStartPip))
            {
                _exportStartPct = pct;
            }
            else
            {
                _exportEndPct = pct;
            }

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
            double centerPct = Math.Clamp(curLocal.TimeOfDay.TotalSeconds / 86400.0, 0.05, 0.95);
            _exportStartPct = Math.Max(0.0, centerPct - 0.02);
            _exportEndPct = Math.Min(1.0, centerPct + 0.02);

            _exportModeBtn.Content = "✕ CANCEL EXPORT";
            _exportModeBtn.Background = Brush.Parse("#b91c1c");
            _saveClipBtn.IsVisible = true;
            _exportOverlayCanvas.IsVisible = true;
            UpdateExportPipsLayout();
        }
        else
        {
            _exportModeBtn.Content = "✂ EXPORT CLIP";
            _exportModeBtn.Background = Brush.Parse("#3f5bca");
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
        string? primaryCamId = _selectedCameraIds.FirstOrDefault();
        if (string.IsNullOrEmpty(primaryCamId))
        {
            _exportToastText.Text = "Select a camera before exporting.";
            return;
        }

        double sPct = Math.Min(_exportStartPct, _exportEndPct);
        double ePct = Math.Max(_exportStartPct, _exportEndPct);

        DateTime localDay = (_datePicker.SelectedDate ?? DateTime.Today).Date;
        var localMidnight = new DateTimeOffset(localDay, TimeZoneInfo.Local.GetUtcOffset(localDay));

        DateTimeOffset startUtc = localMidnight.AddSeconds(sPct * 86400.0).ToUniversalTime();
        DateTimeOffset endUtc = localMidnight.AddSeconds(ePct * 86400.0).ToUniversalTime();

        IStorageProvider? sp = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (sp == null) return;

        IStorageFile? outFile = await sp.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Lossless Evidentiary MP4 Clip",
            SuggestedFileName = $"OSVMS_{primaryCamId[..Math.Min(8, primaryCamId.Length)]}_{startUtc:yyyyMMdd_HHmmss}.mp4",
            DefaultExtension = "mp4",
            FileTypeChoices = new[]
            {
                new FilePickerFileType("MP4 Video Container") { Patterns = new[] { "*.mp4" } }
            }
        });

        if (outFile == null) return;

        _saveClipBtn.IsEnabled = false;
        _exportToastText.Foreground = Brush.Parse("#d4af37");
        _exportToastText.Text = "Stitching lossless MP4 on OSVMS Core...";

        try
        {
            await using Stream dest = await outFile.OpenWriteAsync();
            var payload = new
            {
                camera_id = primaryCamId,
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
// [LANDMARK END: SECTION_OSVMS_GAPLESS_ARCHIVE_MATRIX_CONTROL]
// ==============================================================================