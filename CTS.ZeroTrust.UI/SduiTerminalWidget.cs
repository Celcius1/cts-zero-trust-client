// ==============================================================================
// CTS ZERO TRUST ENGINE - GROUPED FLEET DIRECTORY & VT100/CONPTY CONSOLE WIDGET
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CTS.ZeroTrust.Core;

namespace CTS.ZeroTrust.UI;

// ==============================================================================
// 2D VT100 / XTERM / WINDOWS CONPTY SCREEN BUFFER EMULATOR
// ==============================================================================
internal sealed class VtScreenBuffer
{
    private const int MaxScrollbackLines = 1200;
    private readonly List<string> _scrollback = new();
    private readonly char[][] _grid;
    private readonly int _cols;
    private readonly int _rows;
    private int _curRow;
    private int _curCol;

    private enum ParseState { Ground, Esc, Csi, Osc, OscEsc }
    private ParseState _state = ParseState.Ground;
    private readonly StringBuilder _csiParams = new(32);

    public int Cols => _cols;
    public int Rows => _rows;

    public VtScreenBuffer(int cols = 120, int rows = 32)
    {
        _cols = Math.Clamp(cols, 40, 300);
        _rows = Math.Clamp(rows, 10, 120);
        _grid = AllocateGrid(_cols, _rows);
    }

    private static char[][] AllocateGrid(int cols, int rows)
    {
        var g = new char[rows][];
        for (int r = 0; r < rows; r++)
        {
            g[r] = new char[cols];
            Array.Fill(g[r], ' ');
        }
        return g;
    }

    public void ClearAll()
    {
        _scrollback.Clear();
        for (int r = 0; r < _rows; r++) Array.Fill(_grid[r], ' ');
        _curRow = 0;
        _curCol = 0;
        _state = ParseState.Ground;
        _csiParams.Clear();
    }

    public void FeedUtf8(string text)
    {
        foreach (char ch in text)
        {
            ProcessChar(ch);
        }
    }

    private void ProcessChar(char ch)
    {
        switch (_state)
        {
            case ParseState.Ground:
                if (ch == '\x1b') { _state = ParseState.Esc; return; }
                if (ch == '\r') { _curCol = 0; return; }
                if (ch == '\n') { LineFeed(); return; }
                if (ch == '\b') { if (_curCol > 0) _curCol--; return; }
                if (ch == '\a') { return; }
                if (ch == '\t')
                {
                    int nextStop = ((_curCol / 8) + 1) * 8;
                    while (_curCol < Math.Min(nextStop, _cols)) PutPrintable(' ');
                    return;
                }
                if (ch >= ' ')
                {
                    PutPrintable(ch);
                }
                break;

            case ParseState.Esc:
                if (ch == '[') { _csiParams.Clear(); _state = ParseState.Csi; }
                else if (ch == ']') { _state = ParseState.Osc; }
                else if (ch == 'c') { ClearAll(); _state = ParseState.Ground; }
                else if (ch is '(' or ')' or '#' or '%') { }
                else { _state = ParseState.Ground; }
                break;

            case ParseState.Osc:
                if (ch == '\a') _state = ParseState.Ground;
                else if (ch == '\x1b') _state = ParseState.OscEsc;
                break;

            case ParseState.OscEsc:
                _state = (ch == '\\') ? ParseState.Ground : ParseState.Osc;
                break;

            case ParseState.Csi:
                if (ch >= '\x40' && ch <= '\x7e')
                {
                    ExecuteCsi(ch, _csiParams.ToString());
                    _state = ParseState.Ground;
                }
                else if (_csiParams.Length < 48)
                {
                    _csiParams.Append(ch);
                }
                break;
        }
    }

    private void PutPrintable(char ch)
    {
        if (_curCol >= _cols)
        {
            _curCol = 0;
            LineFeed();
        }
        _grid[_curRow][_curCol++] = ch;
    }

    private void LineFeed()
    {
        if (_curRow + 1 < _rows)
        {
            _curRow++;
            return;
        }

        string topLine = TrimRightSpaces(_grid[0]);
        _scrollback.Add(topLine);
        if (_scrollback.Count > MaxScrollbackLines)
        {
            _scrollback.RemoveRange(0, _scrollback.Count - MaxScrollbackLines);
        }

        char[] recycled = _grid[0];
        for (int r = 1; r < _rows; r++)
        {
            _grid[r - 1] = _grid[r];
        }
        Array.Fill(recycled, ' ');
        _grid[_rows - 1] = recycled;
    }

    private void ExecuteCsi(char finalByte, string rawParams)
    {
        string clean = rawParams.TrimStart('?', '>', '!');
        string[] parts = string.IsNullOrEmpty(clean) ? Array.Empty<string>() : clean.Split(';');
        int P(int idx, int defVal) => (idx < parts.Length && int.TryParse(parts[idx], out int v) && v > 0) ? v : defVal;
        int P0(int idx, int defVal) => (idx < parts.Length && int.TryParse(parts[idx], out int v) && v >= 0) ? v : defVal;

        switch (finalByte)
        {
            case 'H':
            case 'f':
                _curRow = Math.Clamp(P(0, 1) - 1, 0, _rows - 1);
                _curCol = Math.Clamp(P(1, 1) - 1, 0, _cols - 1);
                break;
            case 'A':
                _curRow = Math.Max(0, _curRow - P(0, 1));
                break;
            case 'B':
                _curRow = Math.Min(_rows - 1, _curRow + P(0, 1));
                break;
            case 'C':
                _curCol = Math.Min(_cols - 1, _curCol + P(0, 1));
                break;
            case 'D':
                _curCol = Math.Max(0, _curCol - P(0, 1));
                break;
            case 'G':
                _curCol = Math.Clamp(P(0, 1) - 1, 0, _cols - 1);
                break;
            case 'd':
                _curRow = Math.Clamp(P(0, 1) - 1, 0, _rows - 1);
                break;
            case 'J':
            {
                int mode = P0(0, 0);
                if (mode is 2 or 3)
                {
                    for (int r = 0; r < _rows; r++) Array.Fill(_grid[r], ' ');
                    if (mode == 3) _scrollback.Clear();
                }
                else if (mode == 0)
                {
                    for (int c = _curCol; c < _cols; c++) _grid[_curRow][c] = ' ';
                    for (int r = _curRow + 1; r < _rows; r++) Array.Fill(_grid[r], ' ');
                }
                break;
            }
            case 'K':
            {
                int mode = P0(0, 0);
                if (mode == 0)
                {
                    for (int c = Math.Min(_curCol, _cols - 1); c < _cols; c++) _grid[_curRow][c] = ' ';
                }
                else if (mode == 1)
                {
                    for (int c = 0; c <= Math.Min(_curCol, _cols - 1); c++) _grid[_curRow][c] = ' ';
                }
                else if (mode == 2)
                {
                    Array.Fill(_grid[_curRow], ' ');
                }
                break;
            }
            case 'X':
            {
                int count = P(0, 1);
                int end = Math.Min(_cols, _curCol + count);
                for (int c = Math.Min(_curCol, _cols); c < end; c++) _grid[_curRow][c] = ' ';
                break;
            }
        }
    }

    public string RenderSnapshotText()
    {
        int lastNonEmptyRow = _curRow;
        for (int r = _rows - 1; r > _curRow; r--)
        {
            if (HasNonSpace(_grid[r]))
            {
                lastNonEmptyRow = r;
                break;
            }
        }

        var sb = new StringBuilder((_scrollback.Count + lastNonEmptyRow + 1) * 48);
        foreach (string line in _scrollback)
        {
            sb.Append(line).Append('\n');
        }
        for (int r = 0; r <= lastNonEmptyRow; r++)
        {
            sb.Append(TrimRightSpaces(_grid[r]));
            if (r < lastNonEmptyRow) sb.Append('\n');
        }
        return sb.ToString();
    }

    private static bool HasNonSpace(char[] row)
    {
        for (int i = 0; i < row.Length; i++)
        {
            if (row[i] != ' ') return true;
        }
        return false;
    }

    private static string TrimRightSpaces(char[] row)
    {
        int end = row.Length - 1;
        while (end >= 0 && row[end] == ' ') end--;
        return end < 0 ? string.Empty : new string(row, 0, end + 1);
    }
}

// ==============================================================================
// INTERACTIVE TERMINAL WORKSPACE CONTROL (GROUPED DEVICE DIRECTORY + CONSOLE)
// ==============================================================================
public sealed class SduiInteractiveTerminalControl : Border
{
    private sealed class TargetEndpointItem
    {
        public required string DeviceId { get; init; }
        public required string MachineName { get; init; }
        public required string VpnIp { get; init; }
        public required string OsSummary { get; init; }
        public required string GroupName { get; set; }
        public required bool IsLiveTlv { get; init; }
    }

    private sealed record GroupFilterOption(string Key, string Label)
    {
        public override string ToString() => Label;
    }

    private const string DefaultGroupName = "Unassigned";

    private readonly DaemonGatewayClient _api;
    private readonly string _fixedDeviceId;
    private readonly bool _readOnly;
    private readonly VtScreenBuffer _vt = new(120, 32);
    private readonly ConcurrentQueue<byte[]> _pendingStdin = new();
    private readonly List<string> _history = new();
    private int _historyCursor = -1;

    private List<TargetEndpointItem> _allEndpoints = new();
    private readonly HashSet<string> _collapsedGroups = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _localGroupOverrides = new(StringComparer.OrdinalIgnoreCase);
    private string? _selectedDeviceId;
    private bool _suppressFilterEvents;

    // Directory UI Controls
    private readonly Border _directoryPanel;
    private readonly ComboBox _groupFilterCombo;
    private readonly ComboBox _sortModeCombo;
    private readonly TextBox _searchBox;
    private readonly TextBox _groupAssignBox;
    private readonly TextBlock _selectedTargetText;
    private readonly StackPanel _groupedListContainer;

    // Console UI Controls
    private readonly ComboBox _inputModeCombo;
    private readonly Button _connectBtn;
    private readonly TextBlock _statusBadgeText;
    private readonly Border _statusBadgeBorder;
    private readonly TextBox _screenBox;
    private readonly TextBox _inputBox;
    private readonly DispatcherTimer _ioTimer;

    private string? _activeDeviceId;
    private string? _activePtyId;
    private int _ioInFlight;
    private long _lastActiveIoMs;
    private int _detachGeneration;

    public SduiInteractiveTerminalControl(
        DaemonGatewayClient api,
        string title,
        string sessionEndpoint,
        bool readOnly)
    {
        _api = api;
        _readOnly = readOnly;
        _fixedDeviceId = TryExtractEmbeddedDeviceId(sessionEndpoint);
        LoadLocalGroupMap();

        Background = Brush.Parse("#1e293b");
        BorderBrush = Brush.Parse("#334155");
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(8);
        Padding = new Thickness(14);

        _statusBadgeText = new TextBlock
        {
            Text = "DISCONNECTED",
            FontSize = 11,
            FontFamily = new FontFamily("Consolas, Monospace"),
            FontWeight = FontWeight.Bold,
            Foreground = Brush.Parse("#94a3b8")
        };

        _statusBadgeBorder = new Border
        {
            Background = Brush.Parse("#0f172a"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 4),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _statusBadgeText
        };

        var titleRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*, Auto"),
            Margin = new Thickness(0, 0, 0, 10)
        };

        var titleText = new TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = FontWeight.Bold,
            Foreground = Brush.Parse("#d4af37"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        Grid.SetColumn(titleText, 0);
        Grid.SetColumn(_statusBadgeBorder, 1);
        titleRow.Children.Add(titleText);
        titleRow.Children.Add(_statusBadgeBorder);

        // ======================================================================
        // SECTION 1: MESHCENTRAL-STYLE CLICKABLE GROUPED SYSTEM DIRECTORY
        // ======================================================================
        _groupFilterCombo = new ComboBox
        {
            Width = 210,
            PlaceholderText = "All Groups"
        };
        _groupFilterCombo.SelectionChanged += (_, _) =>
        {
            if (!_suppressFilterEvents) RebuildGroupedEndpointRows();
        };

        _sortModeCombo = new ComboBox
        {
            Width = 205,
            SelectedIndex = 0,
            ItemsSource = new[]
            {
                new ComboBoxItem { Content = "Sort: Group → Hostname", Tag = "group_name" },
                new ComboBoxItem { Content = "Sort: LIVE-TLV Online First", Tag = "status" },
                new ComboBoxItem { Content = "Sort: Hostname (A–Z)", Tag = "name" },
                new ComboBoxItem { Content = "Sort: WireGuard IP", Tag = "ip" }
            }
        };
        _sortModeCombo.SelectionChanged += (_, _) => RebuildGroupedEndpointRows();

        _searchBox = new TextBox
        {
            Width = 220,
            PlaceholderText = "Filter hostname, IP, OS, group...",
            FontSize = 12,
            Background = Brush.Parse("#0f172a"),
            Padding = new Thickness(8, 6)
        };
        _searchBox.TextChanged += (_, _) => RebuildGroupedEndpointRows();

        var refreshNodesBtn = new Button
        {
            Content = "↻ Refresh Fleet",
            Background = Brush.Parse("#334155"),
            Foreground = Brushes.White,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Padding = new Thickness(10, 6)
        };
        refreshNodesBtn.Click += async (_, _) => await ReloadEndpointsAsync();

        _groupAssignBox = new TextBox
        {
            Width = 175,
            PlaceholderText = "Group (e.g. Workstations)",
            FontSize = 12,
            Background = Brush.Parse("#0f172a"),
            Padding = new Thickness(8, 6)
        };

        var assignGroupBtn = new Button
        {
            Content = "Set Group",
            Background = Brush.Parse("#3f5bca"),
            Foreground = Brushes.White,
            FontSize = 12,
            FontWeight = FontWeight.Bold,
            Padding = new Thickness(12, 6)
        };
        assignGroupBtn.Click += async (_, _) => await AssignSelectedSystemGroupAsync();

        var directoryFilterBar = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 8)
        };

        foreach (Control ctrl in new Control[]
                 {
                     _groupFilterCombo, _sortModeCombo, _searchBox, refreshNodesBtn,
                     new TextBlock
                     {
                         Text = "Move Selected:",
                         FontSize = 12,
                         Foreground = Brush.Parse("#94a3b8"),
                         VerticalAlignment = VerticalAlignment.Center,
                         Margin = new Thickness(10, 0, 4, 0)
                     },
                     _groupAssignBox, assignGroupBtn
                 })
        {
            if (ctrl is not TextBlock) ctrl.Margin = new Thickness(0, 2, 8, 2);
            directoryFilterBar.Children.Add(ctrl);
        }

        _groupedListContainer = new StackPanel { Spacing = 4 };
        var listScroll = new ScrollViewer
        {
            MaxHeight = 205,
            MinHeight = 110,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _groupedListContainer
        };

        var listBorder = new Border
        {
            Background = Brush.Parse("#090e1a"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6),
            Child = listScroll
        };

        var dirStack = new StackPanel();
        dirStack.Children.Add(directoryFilterBar);
        dirStack.Children.Add(listBorder);

        _directoryPanel = new Border
        {
            IsVisible = string.IsNullOrEmpty(_fixedDeviceId),
            Margin = new Thickness(0, 0, 0, 10),
            Child = dirStack
        };

        // ======================================================================
        // SECTION 2: SESSION ACTION BAR & VT100 / CONPTY SCREEN
        // ======================================================================
        _selectedTargetText = new TextBlock
        {
            Text = "Target: Click a system above (double-click to open shell immediately)",
            FontSize = 12,
            FontFamily = new FontFamily("Consolas, Monospace"),
            Foreground = Brush.Parse("#cbd5e1"),
            VerticalAlignment = VerticalAlignment.Center
        };

        _inputModeCombo = new ComboBox
        {
            Width = 175,
            SelectedIndex = 0,
            IsVisible = !_readOnly,
            ItemsSource = new[]
            {
                new ComboBoxItem { Content = "Input: Line + History", Tag = "line" },
                new ComboBoxItem { Content = "Input: Live Keystrokes", Tag = "raw" }
            }
        };

        _connectBtn = new Button
        {
            Content = "Connect Shell",
            Background = Brush.Parse("#007b5f"),
            Foreground = Brushes.White,
            FontWeight = FontWeight.Bold,
            Padding = new Thickness(14, 6)
        };
        _connectBtn.Click += async (_, _) =>
        {
            if (string.IsNullOrEmpty(_activePtyId))
            {
                await ConnectPtyAsync();
            }
            else if (!string.IsNullOrEmpty(_selectedDeviceId) &&
                     !string.Equals(_selectedDeviceId, _activeDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                await DisconnectPtyAsync();
                await ConnectPtyAsync();
            }
            else
            {
                await DisconnectPtyAsync();
            }
        };

        var ctrlCBtn = new Button
        {
            Content = "Ctrl+C",
            IsVisible = !_readOnly,
            Background = Brush.Parse("#7f1d1d"),
            Foreground = Brushes.White,
            FontWeight = FontWeight.SemiBold,
            Padding = new Thickness(10, 6)
        };
        ctrlCBtn.Click += (_, _) => EnqueueRawBytes(new byte[] { 0x03 });

        var clearBtn = new Button
        {
            Content = "Clear",
            Background = Brush.Parse("#334155"),
            Foreground = Brushes.White,
            Padding = new Thickness(10, 6)
        };
        clearBtn.Click += (_, _) =>
        {
            _vt.ClearAll();
            _screenBox.Text = string.Empty;
        };

        var sessionActionRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*, Auto"),
            Margin = new Thickness(0, 0, 0, 8)
        };
        var actionButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { _inputModeCombo, _connectBtn, ctrlCBtn, clearBtn }
        };
        Grid.SetColumn(_selectedTargetText, 0);
        Grid.SetColumn(actionButtons, 1);
        sessionActionRow.Children.Add(_selectedTargetText);
        sessionActionRow.Children.Add(actionButtons);

        _screenBox = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            MinHeight = 320,
            MaxHeight = 560,
            TextWrapping = TextWrapping.NoWrap,
            FontFamily = new FontFamily("Consolas, Cascadia Mono, DejaVu Sans Mono, Monospace"),
            FontSize = 13,
            Background = Brush.Parse("#050811"),
            Foreground = Brush.Parse("#10b981"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10),
            Text = "[Cel-Tech-Serv ZTE Audited PTY Multiplexer] Click or double-click an online LIVE-TLV system above to open a shell.\n"
        };

        _inputBox = new TextBox
        {
            IsVisible = !_readOnly,
            PlaceholderText = "Type command (Enter = Execute, Tab = Remote Autocomplete, Up/Down = History, Ctrl+C = Interrupt)...",
            FontFamily = new FontFamily("Consolas, Cascadia Mono, DejaVu Sans Mono, Monospace"),
            FontSize = 13,
            Background = Brush.Parse("#0f172a"),
            Foreground = Brushes.White,
            Padding = new Thickness(10, 8)
        };
        _inputBox.AddHandler(KeyDownEvent, OnInputKeyDown, RoutingStrategies.Tunnel);

        var sendBtn = new Button
        {
            Content = "Send ↵",
            IsVisible = !_readOnly,
            Background = Brush.Parse("#3f5bca"),
            Foreground = Brushes.White,
            FontWeight = FontWeight.Bold,
            Padding = new Thickness(16, 8)
        };
        sendBtn.Click += (_, _) => SubmitCurrentInputLine();

        var inputGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*, Auto"),
            ColumnSpacing = 8,
            Margin = new Thickness(0, 8, 0, 0)
        };
        Grid.SetColumn(_inputBox, 0);
        Grid.SetColumn(sendBtn, 1);
        inputGrid.Children.Add(_inputBox);
        inputGrid.Children.Add(sendBtn);

        var root = new StackPanel();
        root.Children.Add(titleRow);
        root.Children.Add(_directoryPanel);
        root.Children.Add(sessionActionRow);
        root.Children.Add(_screenBox);
        root.Children.Add(inputGrid);
        Child = root;

        _ioTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        _ioTimer.Tick += async (_, _) => await PumpPtyIoTickAsync();

        Loaded += async (_, _) =>
        {
            if (string.IsNullOrEmpty(_fixedDeviceId))
            {
                await ReloadEndpointsAsync();
            }
        };

        AttachedToVisualTree += (_, _) =>
        {
            Interlocked.Increment(ref _detachGeneration);
            if (!string.IsNullOrEmpty(_activePtyId))
            {
                _ioTimer.Start();
            }
        };

        DetachedFromVisualTree += async (_, _) =>
        {
            int gen = Interlocked.Increment(ref _detachGeneration);
            _ioTimer.Stop();
            await Task.Delay(1500);
            if (Volatile.Read(ref _detachGeneration) == gen && !string.IsNullOrEmpty(_activePtyId))
            {
                await DisconnectPtyAsync();
            }
        };
    }

    // ==========================================================================
    // FLEET INVENTORY, GROUP SORTING & PERSISTENCE
    // ==========================================================================
    public async Task ReloadEndpointsAsync()
    {
        if (!string.IsNullOrEmpty(_fixedDeviceId)) return;

        var items = new List<TargetEndpointItem>();

        GatewayApiResult res = await _api.GetAsync("/api/v1/endpoints", silentPoll: true);
        if (res.IsSuccess && !string.IsNullOrWhiteSpace(res.BodyText))
        {
            ParseEndpointInventoryJson(res.BodyText, items);
        }

        if (items.Count == 0)
        {
            GatewayApiResult fallback = await _api.GetAsync("/api/ossc/nodes", silentPoll: true);
            if (fallback.IsSuccess && !string.IsNullOrWhiteSpace(fallback.BodyText))
            {
                ParseEndpointInventoryJson(fallback.BodyText, items);
            }
        }

        _allEndpoints = items;

        if (string.IsNullOrEmpty(_selectedDeviceId) ||
            !_allEndpoints.Any(e => e.DeviceId.Equals(_selectedDeviceId, StringComparison.OrdinalIgnoreCase)))
        {
            TargetEndpointItem? pick = _allEndpoints.FirstOrDefault(e => e.IsLiveTlv) ?? _allEndpoints.FirstOrDefault();
            if (pick != null)
            {
                SelectEndpointItem(pick, rebuildRows: false);
            }
        }

        RefreshGroupFilterDropdown();
        RebuildGroupedEndpointRows();

        if (string.IsNullOrEmpty(_activePtyId))
        {
            int liveCount = _allEndpoints.Count(e => e.IsLiveTlv);
            SetBadge(_allEndpoints.Count > 0 ? $"READY ({liveCount}/{_allEndpoints.Count} LIVE)" : "NO ENDPOINTS",
                     _allEndpoints.Count > 0 ? "#94a3b8" : "#f59e0b");
        }
    }

    private void ParseEndpointInventoryJson(string json, List<TargetEndpointItem> dest)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement arr = doc.RootElement;
            if (arr.ValueKind == JsonValueKind.Object)
            {
                foreach (string key in new[] { "rows", "endpoints", "devices", "nodes", "sources" })
                {
                    if (arr.TryGetProperty(key, out JsonElement candidate) && candidate.ValueKind == JsonValueKind.Array)
                    {
                        arr = candidate;
                        break;
                    }
                }
            }

            if (arr.ValueKind != JsonValueKind.Array) return;

            foreach (JsonElement el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;

                string did = ReadStr(el, "device_id", "node_id", "source_id", "id");
                if (string.IsNullOrWhiteSpace(did)) continue;

                string name = ReadStr(el, "machine_name", "display_name", "name");
                if (string.IsNullOrWhiteSpace(name)) name = did;

                string ip = ReadStr(el, "vpn_ip_address", "assigned_ip", "ip_address", "address");
                string osDesc = ReadStr(el, "os_description", "platform", "architecture");
                string serverGroup = ReadStr(el, "group_name", "device_group", "group");
                string mux = ReadStr(el, "mux_mode");

                bool isOnline = el.TryGetProperty("is_online", out JsonElement onEl) &&
                                (onEl.ValueKind == JsonValueKind.True ||
                                 (onEl.ValueKind == JsonValueKind.String &&
                                  string.Equals(onEl.GetString(), "true", StringComparison.OrdinalIgnoreCase)));
                bool live = mux.Contains("LIVE", StringComparison.OrdinalIgnoreCase) || (string.IsNullOrEmpty(mux) && isOnline);

                string effectiveGroup = !string.IsNullOrWhiteSpace(serverGroup)
                    ? SanitiseGroupLabel(serverGroup)
                    : (_localGroupOverrides.TryGetValue(did, out string? localGrp) && !string.IsNullOrWhiteSpace(localGrp)
                        ? localGrp
                        : DefaultGroupName);

                dest.Add(new TargetEndpointItem
                {
                    DeviceId = did,
                    MachineName = name,
                    VpnIp = string.IsNullOrWhiteSpace(ip) ? "—" : ip,
                    OsSummary = ShortenOsSummary(osDesc),
                    GroupName = effectiveGroup,
                    IsLiveTlv = live
                });
            }
        }
        catch { }
    }

    private void RefreshGroupFilterDropdown()
    {
        string prevKey = (_groupFilterCombo.SelectedItem as GroupFilterOption)?.Key ?? "*";
        var opts = new List<GroupFilterOption>
        {
            new("*", $"All Groups ({_allEndpoints.Count})")
        };

        foreach (var grp in _allEndpoints
                     .GroupBy(e => e.GroupName, StringComparer.OrdinalIgnoreCase)
                     .OrderBy(g => string.Equals(g.Key, DefaultGroupName, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                     .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            int live = grp.Count(x => x.IsLiveTlv);
            opts.Add(new GroupFilterOption(grp.Key, $"{grp.Key} ({live}/{grp.Count()})"));
        }

        _suppressFilterEvents = true;
        try
        {
            _groupFilterCombo.ItemsSource = opts;
            _groupFilterCombo.SelectedItem = opts.FirstOrDefault(o => o.Key.Equals(prevKey, StringComparison.OrdinalIgnoreCase)) ?? opts[0];
        }
        finally
        {
            _suppressFilterEvents = false;
        }
    }

    private void RebuildGroupedEndpointRows()
    {
        _groupedListContainer.Children.Clear();

        string filterGroup = (_groupFilterCombo.SelectedItem as GroupFilterOption)?.Key ?? "*";
        string search = (_searchBox.Text ?? string.Empty).Trim();
        string sortMode = (_sortModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "group_name";

        IEnumerable<TargetEndpointItem> query = _allEndpoints;
        if (filterGroup != "*")
        {
            query = query.Where(e => e.GroupName.Equals(filterGroup, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrEmpty(search))
        {
            query = query.Where(e =>
                e.MachineName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                e.VpnIp.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                e.GroupName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                e.OsSummary.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        List<TargetEndpointItem> filtered = query.ToList();
        if (filtered.Count == 0)
        {
            _groupedListContainer.Children.Add(new TextBlock
            {
                Text = "No endpoints match the current group or search filter.",
                Foreground = Brush.Parse("#64748b"),
                FontSize = 12,
                Margin = new Thickness(8, 10)
            });
            return;
        }

        IEnumerable<TargetEndpointItem> SortItems(IEnumerable<TargetEndpointItem> src) => sortMode switch
        {
            "status" => src.OrderByDescending(x => x.IsLiveTlv).ThenBy(x => x.MachineName, StringComparer.OrdinalIgnoreCase),
            "ip"     => src.OrderBy(x => x.VpnIp, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.MachineName, StringComparer.OrdinalIgnoreCase),
            _        => src.OrderBy(x => x.MachineName, StringComparer.OrdinalIgnoreCase)
        };

        if (sortMode is "name" or "ip" or "status" && filterGroup != "*")
        {
            foreach (TargetEndpointItem item in SortItems(filtered))
            {
                _groupedListContainer.Children.Add(BuildEndpointRowControl(item));
            }
            return;
        }

        var groups = filtered
            .GroupBy(e => e.GroupName, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => string.Equals(g.Key, DefaultGroupName, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

        foreach (var grp in groups)
        {
            string grpName = grp.Key;
            bool isCollapsed = _collapsedGroups.Contains(grpName);
            int liveInGrp = grp.Count(x => x.IsLiveTlv);

            var grpHeader = new Border
            {
                Background = Brush.Parse("#131c2e"),
                BorderBrush = Brush.Parse("#26334d"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 5),
                Margin = new Thickness(0, 2, 0, 1),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = new TextBlock
                {
                    Text = $"{(isCollapsed ? "▸" : "▾")}  [{grpName}]  •  {liveInGrp} LIVE-TLV / {grp.Count()} system(s)",
                    FontSize = 11,
                    FontWeight = FontWeight.Bold,
                    FontFamily = new FontFamily("Consolas, Monospace"),
                    Foreground = Brush.Parse("#d4af37")
                }
            };

            grpHeader.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(grpHeader).Properties.IsLeftButtonPressed) return;
                if (!_collapsedGroups.Add(grpName))
                {
                    _collapsedGroups.Remove(grpName);
                }
                RebuildGroupedEndpointRows();
            };

            _groupedListContainer.Children.Add(grpHeader);

            if (!isCollapsed)
            {
                foreach (TargetEndpointItem item in SortItems(grp))
                {
                    _groupedListContainer.Children.Add(BuildEndpointRowControl(item));
                }
            }
        }
    }

    private Control BuildEndpointRowControl(TargetEndpointItem item)
    {
        bool isSelected = string.Equals(item.DeviceId, _selectedDeviceId, StringComparison.OrdinalIgnoreCase);
        bool isActiveShell = !string.IsNullOrEmpty(_activePtyId) &&
                             string.Equals(item.DeviceId, _activeDeviceId, StringComparison.OrdinalIgnoreCase);

        string rowBg = isActiveShell ? "#132f28" : (isSelected ? "#1e2e4a" : "#0b1220");
        string rowBorder = isActiveShell ? "#10b981" : (isSelected ? "#d4af37" : "#1e293b");

        var ledDot = new Border
        {
            Width = 9,
            Height = 9,
            CornerRadius = new CornerRadius(5),
            Background = Brush.Parse(item.IsLiveTlv ? "#10b981" : "#64748b"),
            VerticalAlignment = VerticalAlignment.Center
        };

        var leftInfo = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                ledDot,
                new TextBlock
                {
                    Text = item.MachineName,
                    FontSize = 13,
                    FontWeight = FontWeight.Bold,
                    Foreground = Brush.Parse("#f8fafc"),
                    VerticalAlignment = VerticalAlignment.Center
                },
                new TextBlock
                {
                    Text = item.VpnIp,
                    FontSize = 11,
                    FontFamily = new FontFamily("Consolas, Monospace"),
                    Foreground = Brush.Parse("#94a3b8"),
                    VerticalAlignment = VerticalAlignment.Center
                }
            }
        };

        var rightBadges = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };

        if (!string.IsNullOrWhiteSpace(item.OsSummary))
        {
            rightBadges.Children.Add(new Border
            {
                Background = Brush.Parse("#0f172a"),
                BorderBrush = Brush.Parse("#334155"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 2),
                Child = new TextBlock
                {
                    Text = item.OsSummary,
                    FontSize = 10,
                    Foreground = Brush.Parse("#cbd5e1")
                }
            });
        }

        rightBadges.Children.Add(new Border
        {
            Background = Brush.Parse("#0f172a"),
            BorderBrush = Brush.Parse(item.IsLiveTlv ? "#10b981" : "#475569"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2),
            Child = new TextBlock
            {
                Text = isActiveShell ? "ACTIVE SHELL" : (item.IsLiveTlv ? "LIVE-TLV" : "POLL/OFFLINE"),
                FontSize = 10,
                FontFamily = new FontFamily("Consolas, Monospace"),
                FontWeight = FontWeight.Bold,
                Foreground = Brush.Parse(item.IsLiveTlv ? "#10b981" : "#94a3b8")
            }
        });

        var rowGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*, Auto") };
        Grid.SetColumn(leftInfo, 0);
        Grid.SetColumn(rightBadges, 1);
        rowGrid.Children.Add(leftInfo);
        rowGrid.Children.Add(rightBadges);

        var rowBorderCtrl = new Border
        {
            Background = Brush.Parse(rowBg),
            BorderBrush = Brush.Parse(rowBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(10, 6),
            Margin = new Thickness(10, 1, 0, 1),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = rowGrid
        };

        rowBorderCtrl.PointerPressed += async (_, e) =>
        {
            if (!e.GetCurrentPoint(rowBorderCtrl).Properties.IsLeftButtonPressed) return;
            SelectEndpointItem(item, rebuildRows: true);

            if (e.ClickCount >= 2)
            {
                e.Handled = true;
                if (!string.IsNullOrEmpty(_activePtyId))
                {
                    await DisconnectPtyAsync();
                }
                await ConnectPtyAsync();
            }
        };

        return rowBorderCtrl;
    }

    private void SelectEndpointItem(TargetEndpointItem item, bool rebuildRows)
    {
        _selectedDeviceId = item.DeviceId;
        _groupAssignBox.Text = string.Equals(item.GroupName, DefaultGroupName, StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : item.GroupName;
        _selectedTargetText.Text =
            $"Selected: {item.MachineName} ({item.VpnIp} • Group: {item.GroupName} • {(item.IsLiveTlv ? "LIVE-TLV" : "POLL/OFFLINE")})";

        UpdateConnectButtonVisual();
        if (rebuildRows)
        {
            RebuildGroupedEndpointRows();
        }
    }

    private void UpdateConnectButtonVisual()
    {
        if (string.IsNullOrEmpty(_activePtyId))
        {
            _connectBtn.Content = "Connect Shell";
            _connectBtn.Background = Brush.Parse("#007b5f");
        }
        else if (!string.IsNullOrEmpty(_selectedDeviceId) &&
                 !string.Equals(_selectedDeviceId, _activeDeviceId, StringComparison.OrdinalIgnoreCase))
        {
            _connectBtn.Content = "Switch & Connect";
            _connectBtn.Background = Brush.Parse("#3f5bca");
        }
        else
        {
            _connectBtn.Content = "Disconnect";
            _connectBtn.Background = Brush.Parse("#b91c1c");
        }
    }

    private async Task AssignSelectedSystemGroupAsync()
    {
        if (string.IsNullOrEmpty(_selectedDeviceId)) return;
        TargetEndpointItem? target = _allEndpoints.FirstOrDefault(e =>
            e.DeviceId.Equals(_selectedDeviceId, StringComparison.OrdinalIgnoreCase));
        if (target == null) return;

        string cleanGroup = SanitiseGroupLabel(_groupAssignBox.Text);
        target.GroupName = cleanGroup;

        if (string.Equals(cleanGroup, DefaultGroupName, StringComparison.OrdinalIgnoreCase))
            _localGroupOverrides.Remove(target.DeviceId);
        else
            _localGroupOverrides[target.DeviceId] = cleanGroup;

        SaveLocalGroupMap();

        // Sync server-side group assignment when supported by ZTE gateway
        try
        {
            await _api.PostJsonAsync(
                $"/api/v1/endpoints/{Uri.EscapeDataString(target.DeviceId)}/group",
                new { group_name = cleanGroup });
        }
        catch { }

        SelectEndpointItem(target, rebuildRows: false);
        RefreshGroupFilterDropdown();
        RebuildGroupedEndpointRows();
    }

    private static string SanitiseGroupLabel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return DefaultGroupName;
        var sb = new StringBuilder(48);
        foreach (char ch in raw.Trim())
        {
            if (sb.Length >= 48) break;
            if (char.IsLetterOrDigit(ch) || ch is ' ' or '_' or '-' or '/' or '.')
            {
                sb.Append(ch);
            }
        }
        string clean = sb.ToString().Trim();
        return string.IsNullOrEmpty(clean) ? DefaultGroupName : clean;
    }

    private static string ShortenOsSummary(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string trimmed = raw.Trim();
        return trimmed.Length <= 28 ? trimmed : trimmed[..28] + "…";
    }

    private static string GetLocalGroupMapFilePath()
    {
        string baseDir = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Cel-Tech-Serv", "ZTE")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "cts-zte");
        return Path.Combine(baseDir, "endpoint_groups.json");
    }

    private void LoadLocalGroupMap()
    {
        try
        {
            string path = GetLocalGroupMapFilePath();
            if (!File.Exists(path)) return;
            var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
            if (loaded == null) return;
            _localGroupOverrides.Clear();
            foreach (var kv in loaded)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                {
                    _localGroupOverrides[kv.Key] = SanitiseGroupLabel(kv.Value);
                }
            }
        }
        catch { }
    }

    private void SaveLocalGroupMap()
    {
        try
        {
            string path = GetLocalGroupMapFilePath();
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(_localGroupOverrides, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    // ==========================================================================
    // PTY / CONPTY SESSION LIFECYCLE & IO PUMP
    // ==========================================================================
    private async Task ConnectPtyAsync()
    {
        string targetDevice = !string.IsNullOrEmpty(_fixedDeviceId)
            ? _fixedDeviceId
            : (_selectedDeviceId ?? string.Empty);

        if (string.IsNullOrWhiteSpace(targetDevice))
        {
            SetBadge("SELECT SYSTEM", "#f59e0b");
            return;
        }

        _connectBtn.IsEnabled = false;
        SetBadge("OPENING PTY...", "#d4af37");

        try
        {
            GatewayApiResult res = await _api.PostJsonAsync(
                $"/api/v1/endpoints/{Uri.EscapeDataString(targetDevice)}/pty/open",
                new { cols = _vt.Cols, rows = _vt.Rows });

            if (!res.IsSuccess)
            {
                string err = DaemonGatewayClient.ExtractJsonField(res.BodyText, "error") ?? $"HTTP {res.StatusCode}";
                SetBadge($"FAILED ({res.StatusCode})", "#ef4444");
                _vt.FeedUtf8($"\r\n[ZTE PTY ERROR] {err}\r\n");
                SyncScreenText();
                return;
            }

            string? ptyId = DaemonGatewayClient.ExtractJsonField(res.BodyText, "pty_id");
            string shell = DaemonGatewayClient.ExtractJsonField(res.BodyText, "shell") ?? "shell";
            string machine = DaemonGatewayClient.ExtractJsonField(res.BodyText, "machine") ?? targetDevice;

            if (string.IsNullOrWhiteSpace(ptyId))
            {
                SetBadge("INVALID PTY ID", "#ef4444");
                return;
            }

            _vt.ClearAll();
            while (_pendingStdin.TryDequeue(out _)) { }

            _activeDeviceId = targetDevice;
            _activePtyId = ptyId;
            _lastActiveIoMs = Environment.TickCount64;
            UpdateConnectButtonVisual();
            RebuildGroupedEndpointRows();
            SetBadge($"LIVE • {machine} ({shell})", "#10b981");

            _ioTimer.Interval = TimeSpan.FromMilliseconds(140);
            _ioTimer.Start();
            _inputBox.Focus();
            await PumpPtyIoTickAsync();
        }
        finally
        {
            _connectBtn.IsEnabled = true;
        }
    }

    private async Task DisconnectPtyAsync()
    {
        _ioTimer.Stop();
        string? dev = _activeDeviceId;
        string? pty = _activePtyId;
        _activeDeviceId = null;
        _activePtyId = null;

        UpdateConnectButtonVisual();
        RebuildGroupedEndpointRows();
        SetBadge("DISCONNECTED", "#94a3b8");

        if (!string.IsNullOrEmpty(dev) && !string.IsNullOrEmpty(pty))
        {
            try
            {
                await _api.PostJsonAsync(
                    $"/api/v1/endpoints/{Uri.EscapeDataString(dev)}/pty/{Uri.EscapeDataString(pty)}/close",
                    new { });
            }
            catch { }
        }
    }

    private async Task PumpPtyIoTickAsync()
    {
        string? dev = _activeDeviceId;
        string? pty = _activePtyId;
        if (string.IsNullOrEmpty(dev) || string.IsNullOrEmpty(pty)) return;

        if (Interlocked.CompareExchange(ref _ioInFlight, 1, 0) != 0) return;

        try
        {
            using var batch = new MemoryStream();
            while (_pendingStdin.TryDequeue(out byte[]? chunk))
            {
                if (batch.Length + chunk.Length > 16384) break;
                batch.Write(chunk, 0, chunk.Length);
            }

            bool hasInput = batch.Length > 0;
            string stdinB64 = hasInput ? Convert.ToBase64String(batch.ToArray()) : string.Empty;
            if (hasInput)
            {
                _lastActiveIoMs = Environment.TickCount64;
            }

            GatewayApiResult res = await _api.PostJsonAsync(
                $"/api/v1/endpoints/{Uri.EscapeDataString(dev)}/pty/{Uri.EscapeDataString(pty)}/io",
                new { stdin_b64 = stdinB64 });

            if (!res.IsSuccess)
            {
                if (res.StatusCode == 404)
                {
                    await DisconnectPtyAsync();
                }
                return;
            }

            using JsonDocument doc = JsonDocument.Parse(res.BodyText);
            JsonElement root = doc.RootElement;

            if (root.TryGetProperty("stdout_b64", out JsonElement outEl) && outEl.ValueKind == JsonValueKind.String)
            {
                string? b64 = outEl.GetString();
                if (!string.IsNullOrEmpty(b64))
                {
                    byte[] rawOut = Convert.FromBase64String(b64);
                    _vt.FeedUtf8(Encoding.UTF8.GetString(rawOut));
                    SyncScreenText();
                    _lastActiveIoMs = Environment.TickCount64;
                }
            }

            if (root.TryGetProperty("exited", out JsonElement exEl) && exEl.ValueKind == JsonValueKind.True)
            {
                int code = root.TryGetProperty("exit_code", out JsonElement cEl) && cEl.TryGetInt32(out int ec) ? ec : 0;
                _vt.FeedUtf8($"\r\n[Remote shell exited with code {code}]\r\n");
                SyncScreenText();
                await DisconnectPtyAsync();
                return;
            }

            bool recentlyActive = (Environment.TickCount64 - _lastActiveIoMs) < 6_000;
            TimeSpan desired = TimeSpan.FromMilliseconds(recentlyActive ? 140 : 550);
            if (_ioTimer.Interval != desired)
            {
                _ioTimer.Interval = desired;
            }
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _ioInFlight, 0);
        }
    }

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (_readOnly || string.IsNullOrEmpty(_activePtyId)) return;

        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        bool isRawMode = string.Equals((_inputModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), "raw", StringComparison.Ordinal);

        if (ctrl && e.Key == Key.C && string.IsNullOrEmpty(_inputBox.SelectedText))
        {
            EnqueueRawBytes(new byte[] { 0x03 });
            _inputBox.Text = string.Empty;
            e.Handled = true;
            return;
        }

        if (ctrl && e.Key == Key.D)
        {
            EnqueueRawBytes(new byte[] { 0x04 });
            e.Handled = true;
            return;
        }

        if (ctrl && e.Key == Key.L)
        {
            EnqueueRawBytes(new byte[] { 0x0C });
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Tab)
        {
            string partial = _inputBox.Text ?? string.Empty;
            _inputBox.Text = string.Empty;
            EnqueueRawBytes(Encoding.UTF8.GetBytes(partial + "\t"));
            e.Handled = true;
            return;
        }

        if (isRawMode)
        {
            switch (e.Key)
            {
                case Key.Enter:  EnqueueRawBytes(Encoding.ASCII.GetBytes("\r")); e.Handled = true; return;
                case Key.Back:   EnqueueRawBytes(new byte[] { 0x7F }); e.Handled = true; return;
                case Key.Up:     EnqueueRawBytes(Encoding.ASCII.GetBytes("\x1b[A")); e.Handled = true; return;
                case Key.Down:   EnqueueRawBytes(Encoding.ASCII.GetBytes("\x1b[B")); e.Handled = true; return;
                case Key.Right:  EnqueueRawBytes(Encoding.ASCII.GetBytes("\x1b[C")); e.Handled = true; return;
                case Key.Left:   EnqueueRawBytes(Encoding.ASCII.GetBytes("\x1b[D")); e.Handled = true; return;
                case Key.Escape: EnqueueRawBytes(new byte[] { 0x1B }); e.Handled = true; return;
            }

            if (!string.IsNullOrEmpty(e.KeySymbol) && !ctrl)
            {
                EnqueueRawBytes(Encoding.UTF8.GetBytes(e.KeySymbol));
                _inputBox.Text = string.Empty;
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.Enter)
        {
            SubmitCurrentInputLine();
            e.Handled = true;
        }
        else if (e.Key == Key.Up && _history.Count > 0)
        {
            _historyCursor = _historyCursor <= 0 ? 0 : _historyCursor - 1;
            _inputBox.Text = _history[_historyCursor];
            _inputBox.CaretIndex = _inputBox.Text.Length;
            e.Handled = true;
        }
        else if (e.Key == Key.Down && _history.Count > 0)
        {
            if (_historyCursor < _history.Count - 1)
            {
                _historyCursor++;
                _inputBox.Text = _history[_historyCursor];
                _inputBox.CaretIndex = _inputBox.Text.Length;
            }
            else
            {
                _historyCursor = _history.Count;
                _inputBox.Text = string.Empty;
            }
            e.Handled = true;
        }
    }

    private void SubmitCurrentInputLine()
    {
        if (_readOnly || string.IsNullOrEmpty(_activePtyId)) return;

        string line = _inputBox.Text ?? string.Empty;
        _inputBox.Text = string.Empty;

        if (!string.IsNullOrWhiteSpace(line) &&
            (_history.Count == 0 || !string.Equals(_history[^1], line, StringComparison.Ordinal)))
        {
            _history.Add(line);
            if (_history.Count > 100) _history.RemoveAt(0);
        }
        _historyCursor = _history.Count;

        EnqueueRawBytes(Encoding.UTF8.GetBytes(line + "\r"));
    }

    private void EnqueueRawBytes(byte[] bytes)
    {
        if (bytes.Length == 0 || string.IsNullOrEmpty(_activePtyId)) return;
        _pendingStdin.Enqueue(bytes);
        _ = PumpPtyIoTickAsync();
    }

    private void SyncScreenText()
    {
        string rendered = _vt.RenderSnapshotText();
        _screenBox.Text = rendered;
        _screenBox.CaretIndex = rendered.Length;
    }

    private void SetBadge(string text, string hexColour)
    {
        _statusBadgeText.Text = text;
        _statusBadgeText.Foreground = Brush.Parse(hexColour);
        _statusBadgeBorder.BorderBrush = Brush.Parse(hexColour);
    }

    private static string ReadStr(JsonElement obj, params string[] keys)
    {
        foreach (string k in keys)
        {
            if (obj.TryGetProperty(k, out JsonElement p) && p.ValueKind == JsonValueKind.String)
            {
                string? v = p.GetString();
                if (!string.IsNullOrWhiteSpace(v)) return v;
            }
        }
        return string.Empty;
    }

    private static string TryExtractEmbeddedDeviceId(string endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return string.Empty;
        foreach (string seg in endpoint.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (Guid.TryParse(seg, out Guid g)) return g.ToString("D");
        }
        return string.Empty;
    }
}