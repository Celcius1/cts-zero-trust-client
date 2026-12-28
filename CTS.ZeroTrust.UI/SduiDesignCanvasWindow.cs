// ==============================================================================
// CTS ZERO TRUST ENGINE - PUBLISHER-STYLE LIVE DUMB LAYOUT DESIGNER WINDOW
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using CTS.ZeroTrust.Core;

namespace CTS.ZeroTrust.UI;

public enum DesignerResizeDir
{
    None, N, S, E, W, NW, NE, SW, SE
}

// ==============================================================================
// [LANDMARK START: SECTION_STANDALONE_F12_DIAGNOSTIC_WINDOW]
// Top-level OS Diagnostic Console Window accessible via F12 from MainWindow,
// SDUI Layout Studio, Live Layout Designer, and any torn-off floating tab.
// ==============================================================================
public sealed class CtsDiagnosticWindow : Window
{
    private static readonly object SyncLock = new();
    private static readonly StringBuilder Buffer = new();
    private static bool _captureHooked;
    private static CtsDiagnosticWindow? _openInstance;

    private readonly TextBox _logBox;

    public static void EnsureCaptureInitialised()
    {
        lock (SyncLock)
        {
            if (_captureHooked) return;
            _captureHooked = true;
            CtsDiagnostics.OnLogEmitted += HandleEmittedLine;
        }
    }

    private static void HandleEmittedLine(string line)
    {
        CtsDiagnosticWindow? win;
        lock (SyncLock)
        {
            if (Buffer.Length > 256_000)
            {
                Buffer.Remove(0, 64_000);
            }
            Buffer.AppendLine(line);
            win = _openInstance;
        }

        if (win != null)
        {
            Dispatcher.UIThread.Post(() => win.AppendLiveLine(line));
        }
    }

    public static void Toggle(Window? activeWindow)
    {
        EnsureCaptureInitialised();
        Dispatcher.UIThread.Post(() =>
        {
            if (_openInstance != null)
            {
                if (_openInstance.IsActive)
                {
                    _openInstance.Close();
                }
                else
                {
                    _openInstance.Activate();
                }
                return;
            }

            _openInstance = new CtsDiagnosticWindow(activeWindow);
            _openInstance.Show();
            _openInstance.Activate();
        });
    }

    public static void ShutdownForExit()
    {
        Dispatcher.UIThread.Post(() =>
        {
            _openInstance?.Close();
            _openInstance = null;
        });
    }

    private CtsDiagnosticWindow(Window? caller)
    {
        Title = "Zero Trust Engine Routine Trace (F12 Diagnostic Console) | Cel-Tech-Serv Pty Ltd";
        if (caller?.Icon != null) Icon = caller.Icon;
        Width = 960;
        Height = 580;
        MinWidth = 540;
        MinHeight = 340;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Brush.Parse("#090e1a");
        RequestedThemeVariant = ThemeVariant.Dark;

        string initialLogs;
        lock (SyncLock)
        {
            initialLogs = Buffer.ToString();
        }

        _logBox = new TextBox
        {
            Text = string.IsNullOrEmpty(initialLogs)
                ? "[Cel-Tech-Serv Diagnostic Console Ready — awaiting routine trace events]\n"
                : initialLogs,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas, Monospace"),
            FontSize = 12,
            Background = Brush.Parse("#050811"),
            Foreground = Brush.Parse("#10b981"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10)
        };

        var clearBtn = new Button
        {
            Content = "Clear Logs",
            Background = Brush.Parse("#334155"),
            Foreground = Brushes.White,
            Padding = new Thickness(14, 8)
        };
        clearBtn.Click += (_, _) =>
        {
            lock (SyncLock) Buffer.Clear();
            _logBox.Text = string.Empty;
        };

        var copyBtn = new Button
        {
            Content = "Copy All Logs",
            Background = Brush.Parse("#3f5bca"),
            Foreground = Brushes.White,
            FontWeight = FontWeight.Bold,
            Padding = new Thickness(14, 8)
        };
        copyBtn.Click += async (_, _) =>
        {
            IClipboard? cb = TopLevel.GetTopLevel(this)?.Clipboard;
            if (cb != null && !string.IsNullOrEmpty(_logBox.Text))
            {
                await cb.SetTextAsync(_logBox.Text);
            }
        };

        var closeBtn = new Button
        {
            Content = "Close (F12)",
            Background = Brush.Parse("#475569"),
            Foreground = Brushes.White,
            Padding = new Thickness(14, 8)
        };
        closeBtn.Click += (_, _) => Close();

        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*, Auto"), Margin = new Thickness(0, 10, 0, 0) };
        footer.Children.Add(new TextBlock
        {
            Text = "Selectable read-only trace buffer • Press F12 in any window to focus or close",
            FontSize = 11,
            Foreground = Brush.Parse("#94a3b8"),
            VerticalAlignment = VerticalAlignment.Center
        });
        var btnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { clearBtn, copyBtn, closeBtn }
        };
        Grid.SetColumn(btnRow, 1);
        footer.Children.Add(btnRow);

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto, *, Auto"),
            Margin = new Thickness(16)
        };
        root.Children.Add(new TextBlock
        {
            Text = "Cel-Tech-Serv Pty Ltd — Zero Trust Engine Routine Trace (DEBUG)",
            FontSize = 14,
            FontWeight = FontWeight.Bold,
            Foreground = Brush.Parse("#d4af37"),
            Margin = new Thickness(0, 0, 0, 10)
        });
        Grid.SetRow(_logBox, 1);
        root.Children.Add(_logBox);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        Content = root;

        Opened += (_, _) => _logBox.CaretIndex = _logBox.Text?.Length ?? 0;
        KeyDown += (_, ke) =>
        {
            if (ke.Key == Key.F12)
            {
                ke.Handled = true;
                Close();
            }
        };
        Closed += (_, _) =>
        {
            if (ReferenceEquals(_openInstance, this)) _openInstance = null;
        };
    }

    private void AppendLiveLine(string line)
    {
        _logBox.Text += line + "\n";
        _logBox.CaretIndex = _logBox.Text.Length;
    }
}
// ==============================================================================
// [LANDMARK END: SECTION_STANDALONE_F12_DIAGNOSTIC_WINDOW]
// ==============================================================================

// ==============================================================================
// [LANDMARK START: SECTION_STANDALONE_SDUI_APP_WINDOW]
// Compact OS Window for SDUI Layout Studio (Toolbox, Tree & Property Inspector)
// ==============================================================================
public sealed class SduiStandaloneAppWindow : Window
{
    private readonly SduiRenderer _renderer;
    private bool _isTeardownClosing;

    public string AppId { get; }
    public MainWindow MainOwner { get; }

    public SduiStandaloneAppWindow(
        MainWindow mainOwner,
        DaemonGatewayClient api,
        string appId,
        string appTitle,
        JsonElement layoutNode)
    {
        MainOwner = mainOwner;
        AppId = appId;
        Title = $"{appTitle} (Toolbox & Inspector) — Cel-Tech-Serv Pty Ltd";
        Icon = mainOwner.Icon;
        Width = 980;
        Height = 820;
        MinWidth = 680;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Brush.Parse("#0f172a");
        RequestedThemeVariant = ThemeVariant.Dark;

        _renderer = new SduiRenderer(this, api);
        _renderer.SetActiveApplicationContext(appId, appTitle);

        var refreshBtn = new Button
        {
            Content = "↻ Sync Studio",
            Background = Brush.Parse("#334155"),
            Foreground = Brushes.White,
            FontWeight = FontWeight.SemiBold,
            Padding = new Thickness(12, 6)
        };
        refreshBtn.Click += async (_, _) => await _renderer.RefreshAllComponentsAsync();

        var closeBtn = new Button
        {
            Content = "Close Studio",
            Background = Brush.Parse("#475569"),
            Foreground = Brushes.White,
            FontWeight = FontWeight.Bold,
            Padding = new Thickness(12, 6)
        };
        closeBtn.Click += (_, _) => Close();

        var topHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*, Auto") };
        var leftTitle = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = appTitle,
                    FontSize = 16,
                    FontWeight = FontWeight.Bold,
                    Foreground = Brush.Parse("#d4af37"),
                    VerticalAlignment = VerticalAlignment.Center
                },
                new Border
                {
                    Background = Brush.Parse("#1e293b"),
                    BorderBrush = Brush.Parse("#334155"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(8, 3),
                    Child = new TextBlock
                    {
                        Text = "TOOLBOX & INSPECTOR",
                        FontSize = 11,
                        FontFamily = new FontFamily("Consolas, Monospace"),
                        Foreground = Brush.Parse("#10b981")
                    }
                }
            }
        };

        var rightBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { refreshBtn, closeBtn }
        };
        Grid.SetColumn(leftTitle, 0);
        Grid.SetColumn(rightBar, 1);
        topHeader.Children.Add(leftTitle);
        topHeader.Children.Add(rightBar);

        var headerBorder = new Border
        {
            Background = Brush.Parse("#090e1a"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(18, 12),
            Child = topHeader
        };

        Control body = _renderer.RenderComponent(layoutNode);
        var bodyHost = new Border
        {
            Padding = new Thickness(14, 10, 14, 14),
            Child = body
        };

        var rootGrid = new Grid { RowDefinitions = new RowDefinitions("Auto, *") };
        Grid.SetRow(headerBorder, 0);
        Grid.SetRow(bodyHost, 1);
        rootGrid.Children.Add(headerBorder);
        rootGrid.Children.Add(bodyHost);

        Content = rootGrid;

        KeyDown += (_, ke) => mainOwner.OnWindowKeyDown(this, ke);

        Closing += (_, _) =>
        {
            _renderer.CloseAllFloatingWindowsForTeardown();
            _renderer.ResetRegistry();
        };
    }

    public Task RefreshComponentsAsync() => _renderer.RefreshAllComponentsAsync();

    public void CloseForTeardown()
    {
        if (_isTeardownClosing) return;
        _isTeardownClosing = true;
        _renderer.CloseAllFloatingWindowsForTeardown();
        _renderer.ResetRegistry();
        Close();
    }
}
// [LANDMARK END: SECTION_STANDALONE_SDUI_APP_WINDOW]

// ==============================================================================
// [LANDMARK START: SECTION_PUBLISHER_DESIGNER_ITEM_SURFACE]
// Interactive Publisher Gizmo wrapping every SDUI widget inside the Live Dumb
// Layout Window (hover frame, gold selection frame, grab pill & 8 resize handles)
// ==============================================================================
public sealed class SduiDesignerItemSurface : Grid
{
    public string NodeId { get; }
    public string ComponentType { get; }
    public string DesignLabel { get; }
    public bool IsContainer { get; }
    public bool IsSelected { get; }
    public bool IsInsideFreeformCanvas { get; set; }
    public Control InnerRenderedControl { get; }

    private readonly Border _frameBorder;
    private readonly Border _grabPill;

    public SduiDesignerItemSurface(
        SduiLiveDesignerWindow designer,
        Control rendered,
        string componentType,
        string nodeId,
        string designLabel,
        bool isSelected,
        bool showWireframes,
        bool parentIsFreeformCanvas,
        JsonElement props)
    {
        NodeId = nodeId;
        ComponentType = componentType;
        DesignLabel = designLabel;
        IsSelected = isSelected;
        IsInsideFreeformCanvas = parentIsFreeformCanvas;
        InnerRenderedControl = rendered;

        IsContainer = componentType is "StackPanel" or "GridPanel" or "SplitView"
            or "Card" or "TabControl" or "Accordion" or "AccordionSection";

        // Mute all mutating clicks/typing on leaf widgets while letting containers
        // pass clicks to their children first.
        if (!IsContainer)
        {
            rendered.IsHitTestVisible = false;
        }

        // Apply spatial dimensions directly onto this outer surface so 8-handle
        // mouse resizing stretches the inner widget cleanly edge-to-edge.
        if (props.ValueKind == JsonValueKind.Object)
        {
            int w = TryGetInt(props, "layout_width", 0);
            int h = TryGetInt(props, "layout_height", 0);
            if (w > 0)
            {
                Width = w;
                rendered.ClearValue(WidthProperty);
                // Keep fixed-width Flow elements anchored Left (unless Center/Right was chosen)
                // so Avalonia never centres an oversized width and clips the left columns!
                HorizontalAlignment = !parentIsFreeformCanvas && rendered.HorizontalAlignment == HorizontalAlignment.Stretch
                    ? HorizontalAlignment.Left
                    : rendered.HorizontalAlignment;
                rendered.HorizontalAlignment = HorizontalAlignment.Stretch;
            }
            else
            {
                HorizontalAlignment = rendered.HorizontalAlignment;
            }

            if (h > 0)
            {
                Height = h;
                rendered.ClearValue(HeightProperty);
                rendered.VerticalAlignment = VerticalAlignment.Stretch;
            }
            else
            {
                VerticalAlignment = rendered.VerticalAlignment;
            }

            if (parentIsFreeformCanvas)
            {
                if (w <= 0)
                {
                    // Prevent Avalonia Canvas from passing PositiveInfinity width into DataGrid star columns
                    Width = IsContainer ? 520 : 420;
                    rendered.HorizontalAlignment = HorizontalAlignment.Stretch;
                }
                double x = TryGetInt(props, "layout_x", 16);
                double y = TryGetInt(props, "layout_y", 16);
                int z = TryGetInt(props, "layout_z", 1);
                Canvas.SetLeft(this, Math.Max(0, x));
                Canvas.SetTop(this, Math.Max(0, y));
                ZIndex = isSelected ? 500 : Math.Clamp(z, 1, 400);
            }
        }

        bool showPill = isSelected || (showWireframes && (IsContainer || parentIsFreeformCanvas));

        var contentHost = new Border
        {
            Padding = showPill
                ? new Thickness(isSelected ? 5 : 4, 17, isSelected ? 5 : 4, isSelected ? 5 : 4)
                : new Thickness(1),
            Child = rendered
        };
        Children.Add(contentHost);

        if (!IsContainer)
        {
            Children.Add(new Border
            {
                Background = Brushes.Transparent,
                Cursor = new Cursor(parentIsFreeformCanvas ? StandardCursorType.SizeAll : StandardCursorType.Hand)
            });
        }

        IBrush idleBrush = isSelected
            ? Brush.Parse("#d4af37")
            : (showWireframes
                ? Brush.Parse(IsContainer ? "#475569" : "#2d3d54")
                : Brushes.Transparent);

        _frameBorder = new Border
        {
            Background = isSelected ? Brush.Parse("#10d4af37") : null,
            BorderBrush = idleBrush,
            BorderThickness = new Thickness(isSelected ? 2 : 1),
            CornerRadius = new CornerRadius(6),
            IsHitTestVisible = false
        };
        Children.Add(_frameBorder);

        _grabPill = new Border
        {
            IsVisible = showPill,
            Background = Brush.Parse(isSelected ? "#d4af37" : (IsContainer ? "#0f172a" : "#1e293b")),
            BorderBrush = Brush.Parse(isSelected ? "#fbbf24" : (IsContainer ? "#64748b" : "#475569")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1),
            Margin = new Thickness(5, 2, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Cursor = new Cursor(StandardCursorType.SizeAll),
            ZIndex = 20,
            Child = new TextBlock
            {
                Text = $"⠿ {ShortLabel(componentType, designLabel)}",
                FontSize = 10,
                FontWeight = isSelected ? FontWeight.Black : FontWeight.SemiBold,
                FontFamily = new FontFamily("Consolas, Monospace"),
                Foreground = Brush.Parse(isSelected ? "#090e1a" : "#cbd5e1")
            }
        };
        ToolTip.SetTip(_grabPill, $"Drag to move {designLabel}");
        Children.Add(_grabPill);

        // 8 Publisher Resize Handles on the selected element
        // ======================================================================
        // [LANDMARK START: SECTION_FULL_EDGE_AND_HANDLE_RESIZE_ZONES]
        // Adds 10px full-border resize strips along the active edges PLUS 20x20
        // hit-padded visual handles so dragging anywhere on the gold border works.
        // ======================================================================
        if (isSelected)
        {
            if (parentIsFreeformCanvas)
            {
                _grabPill.Margin = new Thickness(16, 2, 0, 0);
                AddEdgeResizeStrip(designer, DesignerResizeDir.N, StandardCursorType.SizeNorthSouth);
                AddEdgeResizeStrip(designer, DesignerResizeDir.W, StandardCursorType.SizeWestEast);
                AddResizeHandle(designer, DesignerResizeDir.NW, HorizontalAlignment.Left,   VerticalAlignment.Top,    StandardCursorType.TopLeftCorner);
                AddResizeHandle(designer, DesignerResizeDir.N,  HorizontalAlignment.Center, VerticalAlignment.Top,    StandardCursorType.SizeNorthSouth);
                AddResizeHandle(designer, DesignerResizeDir.NE, HorizontalAlignment.Right,  VerticalAlignment.Top,    StandardCursorType.TopRightCorner);
                AddResizeHandle(designer, DesignerResizeDir.W,  HorizontalAlignment.Left,   VerticalAlignment.Center, StandardCursorType.SizeWestEast);
                AddResizeHandle(designer, DesignerResizeDir.SW, HorizontalAlignment.Left,   VerticalAlignment.Bottom, StandardCursorType.BottomLeftCorner);
            }

            // Full right-edge and bottom-edge resize strips + visible gold handles
            AddEdgeResizeStrip(designer, DesignerResizeDir.E, StandardCursorType.SizeWestEast);
            AddEdgeResizeStrip(designer, DesignerResizeDir.S, StandardCursorType.SizeNorthSouth);
            AddResizeHandle(designer, DesignerResizeDir.E,  HorizontalAlignment.Right,  VerticalAlignment.Center, StandardCursorType.SizeWestEast);
            AddResizeHandle(designer, DesignerResizeDir.S,  HorizontalAlignment.Center, VerticalAlignment.Bottom, StandardCursorType.SizeNorthSouth);
            AddResizeHandle(designer, DesignerResizeDir.SE, HorizontalAlignment.Right,  VerticalAlignment.Bottom, StandardCursorType.BottomRightCorner);
        }
        // [LANDMARK END: SECTION_FULL_EDGE_AND_HANDLE_RESIZE_ZONES]

        PointerEntered += (_, _) =>
        {
            if (!IsSelected)
            {
                _frameBorder.BorderBrush = Brush.Parse("#3b82f6");
                _frameBorder.BorderThickness = new Thickness(1.5);
                _grabPill.IsVisible = true;
            }
        };

        PointerExited += (_, _) =>
        {
            if (!IsSelected)
            {
                _frameBorder.BorderBrush = idleBrush;
                _frameBorder.BorderThickness = new Thickness(1);
                _grabPill.IsVisible = showPill;
            }
        };

        // Grabbing the top-left pill ALWAYS drags this surface (critical for moving Cards!)
        _grabPill.PointerPressed += (s, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                e.Handled = true;
                designer.BeginSurfaceMoveGesture(this, _grabPill, e);
            }
        };

        // Clicking or dragging the surface body
        PointerPressed += (s, e) =>
        {
            if (e.Handled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                return;
            }
            e.Handled = true;
            designer.BeginSurfaceMoveGesture(this, this, e);
        };
    }

    // [LANDMARK START: SECTION_SURFACE_RESIZE_GRIP_BUILDERS]
    private void AddEdgeResizeStrip(
        SduiLiveDesignerWindow designer,
        DesignerResizeDir dir,
        StandardCursorType cursor)
    {
        var strip = new Border
        {
            Background = Brushes.Transparent,
            Cursor = new Cursor(cursor),
            ZIndex = 25
        };

        switch (dir)
        {
            case DesignerResizeDir.E:
                strip.Width = 10;
                strip.HorizontalAlignment = HorizontalAlignment.Right;
                strip.VerticalAlignment = VerticalAlignment.Stretch;
                strip.Margin = new Thickness(0, 10, -5, 10);
                break;
            case DesignerResizeDir.W:
                strip.Width = 10;
                strip.HorizontalAlignment = HorizontalAlignment.Left;
                strip.VerticalAlignment = VerticalAlignment.Stretch;
                strip.Margin = new Thickness(-5, 10, 0, 10);
                break;
            case DesignerResizeDir.S:
                strip.Height = 10;
                strip.HorizontalAlignment = HorizontalAlignment.Stretch;
                strip.VerticalAlignment = VerticalAlignment.Bottom;
                strip.Margin = new Thickness(10, 0, 10, -5);
                break;
            case DesignerResizeDir.N:
                strip.Height = 10;
                strip.HorizontalAlignment = HorizontalAlignment.Stretch;
                strip.VerticalAlignment = VerticalAlignment.Top;
                strip.Margin = new Thickness(10, -5, 10, 0);
                break;
        }

        strip.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(strip).Properties.IsLeftButtonPressed)
            {
                e.Handled = true;
                designer.BeginSurfaceResizeGesture(this, strip, dir, e);
            }
        };

        Children.Add(strip);
    }

    private void AddResizeHandle(
        SduiLiveDesignerWindow designer,
        DesignerResizeDir dir,
        HorizontalAlignment hAlign,
        VerticalAlignment vAlign,
        StandardCursorType cursor)
    {
        var visualKnob = new Border
        {
            Width = 12,
            Height = 12,
            Background = Brush.Parse("#d4af37"),
            BorderBrush = Brush.Parse("#090e1a"),
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var hitTarget = new Border
        {
            Width = 22,
            Height = 22,
            Background = Brushes.Transparent,
            HorizontalAlignment = hAlign,
            VerticalAlignment = vAlign,
            Margin = new Thickness(-10),
            Cursor = new Cursor(cursor),
            ZIndex = 30,
            Child = visualKnob
        };
        ToolTip.SetTip(hitTarget, $"Drag to resize ({dir}) • Click 'Auto Fit W/H' in toolbar to reset");

        hitTarget.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(hitTarget).Properties.IsLeftButtonPressed)
            {
                e.Handled = true;
                designer.BeginSurfaceResizeGesture(this, hitTarget, dir, e);
            }
        };

        Children.Add(hitTarget);
    }
    // [LANDMARK END: SECTION_SURFACE_RESIZE_GRIP_BUILDERS]

    private static string ShortLabel(string type, string full)
    {
        int paren = full.LastIndexOf(" (n_", StringComparison.Ordinal);
        string clean = paren > 0 ? full[..paren] : full;
        return clean.Length > 34 ? clean[..31] + "..." : clean;
    }

    private static int TryGetInt(JsonElement obj, string key, int fallback)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(key, out JsonElement p))
        {
            return fallback;
        }
        if (p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int v))
        {
            return v;
        }
        if (p.ValueKind == JsonValueKind.String &&
            int.TryParse(p.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int sv))
        {
            return sv;
        }
        return fallback;
    }
}
// [LANDMARK END: SECTION_PUBLISHER_DESIGNER_ITEM_SURFACE]

// ==============================================================================
// [LANDMARK START: SECTION_PUBLISHER_LIVE_DUMB_DESIGNER_WINDOW]
// Separate 1:1 OS Window rendering a LIVE (real read-only GETs) but DUMB (no
// mutations) replica of the target layout with 60fps mouse drag, 8-handle
// resize, smart snap alignment guides, and 1-click Freeform Publisher Canvas.
// ==============================================================================
public sealed class SduiLiveDesignerWindow : Window
{
    private readonly DaemonGatewayClient _api;
    private readonly MainWindow? _mainOwner;
    private readonly Func<Task> _notifyStudioRefresh;
    private readonly Action _onManualClose;
    private readonly SduiRenderer _canvasRenderer;

    private readonly Grid _viewportOverlayGrid;
    private readonly ScrollViewer _canvasScroll;
    private readonly Border _layoutRootHost;
    private readonly Canvas _guideOverlayCanvas;

    private readonly TextBlock _titleBadgeText;
    private readonly TextBlock _selectedHudText;
    private readonly TextBlock _statusToastText;
    private readonly Button _modeActionBtn;
    private readonly Button _editModalBtn;
    private readonly ComboBox _snapStepCombo;
    private readonly ToggleSwitch _wireframesToggle;

    private readonly Dictionary<string, SduiDesignerItemSurface> _surfaces = new(StringComparer.OrdinalIgnoreCase);

    private JsonElement? _lastCanvasEnvelope;
    private string _selectedNodeId = string.Empty;
    private string _selectedComponentType = string.Empty;
    private string _activeTabNodeId = string.Empty;
    private bool _activeTabIsFreeform;
    private bool _showWireframes = true;
    private int _snapStep = 8;
    private bool _isTeardownClosing;

    // Active 60fps mouse gesture state
    private SduiDesignerItemSurface? _gestureSurface;
    private Control? _gestureCaptureControl;
    private Canvas? _gestureParentCanvas;
    private DesignerResizeDir _resizeDir = DesignerResizeDir.None;
    private bool _isMoveArmed;
    private bool _isDraggingMove;
    private Point _pressPtInOverlay;
    private Point _pressPtInCanvas;
    private double _origX;
    private double _origY;
    private double _origW;
    private double _origH;
    // [LANDMARK START: SECTION_DESIGNER_GESTURE_STATE_FIELDS]
    private string _flowDropTargetId = string.Empty;
    private string _flowDropZone = string.Empty;
    private Grid? _gestureParentMultiColGrid;
    private string _gestureParentGridNodeId = string.Empty;
    private string _pendingGridColWidthsSpec = string.Empty;
    // [LANDMARK END: SECTION_DESIGNER_GESTURE_STATE_FIELDS]

    public SduiLiveDesignerWindow(
        Window studioOwner,
        MainWindow? mainOwner,
        DaemonGatewayClient api,
        string initialTitle,
        Func<Task> notifyStudioRefresh,
        Action onManualClose)
    {
        _mainOwner = mainOwner;
        _api = api;
        _notifyStudioRefresh = notifyStudioRefresh;
        _onManualClose = onManualClose;

        _canvasRenderer = new SduiRenderer(this, api)
        {
            ActiveDesignerWindow = this
        };

        Title = $"{initialTitle} — Live Layout Designer (Dumb Preview) | Cel-Tech-Serv Pty Ltd";
        Icon = studioOwner.Icon;
        Width = 1440;
        Height = 900;
        MinWidth = 860;
        MinHeight = 580;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Brush.Parse("#0f172a");
        RequestedThemeVariant = ThemeVariant.Dark;

        // --- TOP PUBLISHER RIBBON BAR ---
        _titleBadgeText = new TextBlock
        {
            Text = initialTitle,
            FontSize = 14,
            FontWeight = FontWeight.Bold,
            Foreground = Brush.Parse("#d4af37"),
            VerticalAlignment = VerticalAlignment.Center
        };

        _modeActionBtn = new Button
        {
            Content = "✥ Unlock Freeform Drag (Publisher 2D Canvas)",
            Background = Brush.Parse("#3f5bca"),
            Foreground = Brushes.White,
            FontWeight = FontWeight.Bold,
            FontSize = 12,
            Padding = new Thickness(12, 6)
        };
        ToolTip.SetTip(_modeActionBtn,
            "Measures every element's current live screen X, Y, Width & Height and unlocks full 2D Publisher freeform dragging & 8-handle resizing (or converts back to responsive flow)");
        _modeActionBtn.Click += async (_, _) => await OnToggleFreeformModeClickedAsync();

        _snapStepCombo = new ComboBox
        {
            Width = 115,
            SelectedIndex = 1,
            VerticalAlignment = VerticalAlignment.Center,
            ItemsSource = new[]
            {
                new ComboBoxItem { Content = "Snap: 1px",  Tag = 1 },
                new ComboBoxItem { Content = "Snap: 8px",  Tag = 8 },
                new ComboBoxItem { Content = "Snap: 16px", Tag = 16 }
            }
        };
        _snapStepCombo.SelectionChanged += (_, _) =>
        {
            if (_snapStepCombo.SelectedItem is ComboBoxItem cbi && cbi.Tag is int step)
            {
                _snapStep = step;
            }
        };

        _wireframesToggle = new ToggleSwitch
        {
            Content = "Guides",
            OnContent = "Guides",
            OffContent = "Clean",
            IsChecked = true,
            Foreground = Brush.Parse("#cbd5e1"),
            VerticalAlignment = VerticalAlignment.Center
        };
        _wireframesToggle.IsCheckedChanged += (_, _) =>
        {
            _showWireframes = _wireframesToggle.IsChecked == true;
            if (_lastCanvasEnvelope.HasValue)
            {
                RenderEnvelope(_lastCanvasEnvelope.Value);
            }
        };

        var autoSizeBtn = new Button
        {
            Content = "Auto Fit W/H",
            Background = Brush.Parse("#334155"),
            Foreground = Brushes.White,
            FontSize = 12,
            Padding = new Thickness(10, 6)
        };
        ToolTip.SetTip(autoSizeBtn, "Reset selected widget's dragged Width & Height back to responsive Stretch/Auto");
        autoSizeBtn.Click += async (_, _) => await ResetSelectedWidgetSizeAsync();

        var bringFrontBtn = new Button
        {
            Content = "Front",
            Background = Brush.Parse("#334155"),
            Foreground = Brushes.White,
            FontSize = 12,
            Padding = new Thickness(8, 6)
        };
        bringFrontBtn.Click += async (_, _) => await AdjustZOrderAsync("front");

        var sendBackBtn = new Button
        {
            Content = "Back",
            Background = Brush.Parse("#334155"),
            Foreground = Brushes.White,
            FontSize = 12,
            Padding = new Thickness(8, 6)
        };
        sendBackBtn.Click += async (_, _) => await AdjustZOrderAsync("back");

        _editModalBtn = new Button
        {
            Content = "✎ Edit Modal Form",
            IsVisible = false,
            Background = Brush.Parse("#7c3aed"),
            Foreground = Brushes.White,
            FontWeight = FontWeight.Bold,
            FontSize = 12,
            Padding = new Thickness(10, 6)
        };
        _editModalBtn.Click += async (_, _) => await EnterSelectedModalFormAsync();

        var undoBtn = new Button
        {
            Content = "↶ Undo",
            Background = Brush.Parse("#475569"),
            Foreground = Brushes.White,
            FontWeight = FontWeight.SemiBold,
            FontSize = 12,
            Padding = new Thickness(10, 6)
        };
        undoBtn.Click += async (_, _) => await ExecuteStudioPostAsync("/api/sdui-studio/undo", new { }, "Undid last change.");

        var deleteBtn = new Button
        {
            Content = "✕ Delete",
            Background = Brush.Parse("#b91c1c"),
            Foreground = Brushes.White,
            FontWeight = FontWeight.SemiBold,
            FontSize = 12,
            Padding = new Thickness(10, 6)
        };
        deleteBtn.Click += async (_, _) => await DeleteSelectedWidgetAsync();

        var publishBtn = new Button
        {
            Content = "✓ Publish Live (Ctrl+S)",
            Background = Brush.Parse("#007b5f"),
            Foreground = Brushes.White,
            FontWeight = FontWeight.Bold,
            FontSize = 12,
            Padding = new Thickness(14, 6)
        };
        publishBtn.Click += async (_, _) => await PublishLiveAsync();

        var f12Btn = new Button
        {
            Content = "F12 Logs",
            Background = Brush.Parse("#1e293b"),
            BorderBrush = Brush.Parse("#475569"),
            BorderThickness = new Thickness(1),
            Foreground = Brush.Parse("#10b981"),
            FontSize = 11,
            FontWeight = FontWeight.Bold,
            Padding = new Thickness(8, 5)
        };
        f12Btn.Click += (_, _) => CtsDiagnosticWindow.Toggle(this);

        var row1 = new Grid { ColumnDefinitions = new ColumnDefinitions("*, Auto") };
        var row1Left = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _titleBadgeText, _modeActionBtn, _snapStepCombo, _wireframesToggle, f12Btn }
        };
        var row1Right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _editModalBtn, autoSizeBtn, bringFrontBtn, sendBackBtn, undoBtn, deleteBtn, publishBtn }
        };
        Grid.SetColumn(row1Left, 0);
        Grid.SetColumn(row1Right, 1);
        row1.Children.Add(row1Left);
        row1.Children.Add(row1Right);

        // --- ROW 2: QUICK ADD PALETTE + LIVE COORDINATE / SELECTION HUD ---
        var quickPalette = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center
        };
        quickPalette.Children.Add(new TextBlock
        {
            Text = "+ Quick Drop:",
            FontSize = 11,
            FontWeight = FontWeight.Bold,
            Foreground = Brush.Parse("#94a3b8"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0)
        });

        foreach (var (ptype, lbl) in new[]
        {
            ("Card", "+ Card"),
            ("GridPanel", "+ 2-Col Grid"),
            ("TextBlock", "+ Text"),
            ("AlertBanner", "+ Alert"),
            ("StatCard", "+ StatCard"),
            ("ActionForm", "+ Form"),
            ("DataGrid", "+ DataGrid"),
            ("Button", "+ Button"),
            ("DocumentViewer", "+ DocViewer")
        })
        {
            var addChip = new Button
            {
                Content = lbl,
                Background = Brush.Parse("#1e293b"),
                BorderBrush = Brush.Parse("#334155"),
                BorderThickness = new Thickness(1),
                Foreground = Brush.Parse("#e2e8f0"),
                FontSize = 11,
                Padding = new Thickness(8, 3)
            };
            string capturedType = ptype;
            addChip.Click += async (_, _) => await QuickInsertWidgetAsync(capturedType);
            quickPalette.Children.Add(addChip);
        }

        _selectedHudText = new TextBlock
        {
            Text = "Click any element below to select, drag, or resize",
            FontSize = 11,
            FontFamily = new FontFamily("Consolas, Monospace"),
            Foreground = Brush.Parse("#10b981"),
            VerticalAlignment = VerticalAlignment.Center
        };

        _statusToastText = new TextBlock
        {
            Text = string.Empty,
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brush.Parse("#d4af37"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0)
        };

        var row2 = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto, *, Auto"),
            Margin = new Thickness(0, 8, 0, 0)
        };
        Grid.SetColumn(quickPalette, 0);
        Grid.SetColumn(_statusToastText, 1);
        Grid.SetColumn(_selectedHudText, 2);
        row2.Children.Add(quickPalette);
        row2.Children.Add(_statusToastText);
        row2.Children.Add(_selectedHudText);

        var ribbonBorder = new Border
        {
            Background = Brush.Parse("#090e1a"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(16, 10),
            Child = new StackPanel { Children = { row1, row2 } }
        };

        // --- MAIN LIVE DUMB LAYOUT VIEWPORT + 60FPS SNAP GUIDE OVERLAY ---
        _layoutRootHost = new Border
        {
            Padding = new Thickness(16)
        };

        _canvasScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _layoutRootHost
        };

        _guideOverlayCanvas = new Canvas
        {
            IsHitTestVisible = false,
            ZIndex = 900
        };

        _viewportOverlayGrid = new Grid
        {
            Background = Brush.Parse("#0f172a"),
            Children = { _canvasScroll, _guideOverlayCanvas }
        };

        // Global 60fps pointer tracking across the entire Designer Window
        AddHandler(InputElement.PointerMovedEvent, OnGlobalPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(InputElement.PointerReleasedEvent, OnGlobalPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);

        var rootGrid = new Grid { RowDefinitions = new RowDefinitions("Auto, *") };
        Grid.SetRow(ribbonBorder, 0);
        Grid.SetRow(_viewportOverlayGrid, 1);
        rootGrid.Children.Add(ribbonBorder);
        rootGrid.Children.Add(_viewportOverlayGrid);

        Content = rootGrid;

        KeyDown += OnDesignerKeyDown;

        Closing += (_, _) =>
        {
            _canvasRenderer.ResetRegistry();
            if (!_isTeardownClosing)
            {
                _onManualClose();
            }
        };
    }

    public bool ShowWireframes => _showWireframes;

    public Control WrapNodeForPublisher(
        Control rendered,
        string componentType,
        string nodeId,
        string designLabel,
        bool isSelected,
        bool parentIsFreeformCanvas,
        JsonElement props)
    {
        var surface = new SduiDesignerItemSurface(
            this,
            rendered,
            componentType,
            nodeId,
            designLabel,
            isSelected,
            _showWireframes,
            parentIsFreeformCanvas,
            props);

        _surfaces[nodeId] = surface;
        return surface;
    }

    public async Task CommitSplitViewRatioAsync(string nodeId, double ratio)
    {
        if (string.IsNullOrWhiteSpace(nodeId)) return;
        double clamped = Math.Round(Math.Clamp(ratio, 0.15, 0.85), 3);
        await ExecuteStudioPostAsync(
            "/api/sdui-studio/node/splitter-commit",
            new { node_id = nodeId, master_ratio = clamped },
            $"Saved SplitView ratio ({clamped:P0}).");
    }

    // ==========================================================================
    // [LANDMARK START: SECTION_DESIGNER_FAULT_ISOLATED_RENDER_ENVELOPE]
    // Switches horizontal scroll constraint between Flow (Disabled = 1:1 window
    // stretch) and Freeform 2D Canvas (Auto = pan wide canvases), and catches
    // any malformed layout errors inside an inline diagnostic banner.
    // ==========================================================================
    public void RenderEnvelope(JsonElement envelope)
    {
        _lastCanvasEnvelope = envelope.Clone();
        _surfaces.Clear();

        string title = TryGetStr(envelope, "canvas_target_title", "SDUI Layout");
        _selectedNodeId = TryGetStr(envelope, "selected_node_id", _selectedNodeId);
        string selSummary = TryGetStr(envelope, "selected_summary", _selectedNodeId);
        _activeTabNodeId = TryGetStr(envelope, "active_tab_node_id", _activeTabNodeId);
        _activeTabIsFreeform = TryGetBool(envelope, "active_tab_is_freeform", false);

        _titleBadgeText.Text = title;
        Title = $"{title} — Live Layout Designer (Dumb Preview) | Cel-Tech-Serv Pty Ltd";

        // Flow mode MUST disable horizontal scroll so GridPanel, SplitView & DataGrid
        // star columns stretch to the window width instead of measuring PositiveInfinity.
        _canvasScroll.HorizontalScrollBarVisibility = _activeTabIsFreeform
            ? ScrollBarVisibility.Auto
            : ScrollBarVisibility.Disabled;

        JsonElement layoutNode = envelope.TryGetProperty("layout", out JsonElement inner) && inner.ValueKind == JsonValueKind.Object
            ? inner
            : envelope;

        try
        {
            Control built = _canvasRenderer.RenderComponent(layoutNode);
            if (built is TabItem standaloneTab)
            {
                var hostTabs = new TabControl { Foreground = Brushes.White };
                hostTabs.Items.Add(standaloneTab);
                hostTabs.SelectedIndex = 0;
                built = hostTabs;
            }

            _layoutRootHost.Child = built;
            UpdateModeAndSelectionRibbon(selSummary);
        }
        catch (Exception ex)
        {
            CtsDiagnostics.Error("CTS-SDUI-DESIGNER", $"RenderEnvelope fault on '{title}': {ex}");
            _layoutRootHost.Child = new Border
            {
                Background = Brush.Parse("#1e293b"),
                BorderBrush = Brush.Parse("#ef4444"),
                BorderThickness = new Thickness(2),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(20),
                Child = new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = $"Layout Render Error in '{title}'",
                            FontSize = 16,
                            FontWeight = FontWeight.Bold,
                            Foreground = Brush.Parse("#ef4444")
                        },
                        new TextBlock
                        {
                            Text = ex.Message,
                            FontFamily = new FontFamily("Consolas, Monospace"),
                            FontSize = 12,
                            Foreground = Brushes.White,
                            TextWrapping = TextWrapping.Wrap
                        }
                    }
                }
            };
        }
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_DESIGNER_FAULT_ISOLATED_RENDER_ENVELOPE]
    // ==========================================================================

    private void UpdateModeAndSelectionRibbon(string selSummary)
    {
        if (_activeTabIsFreeform)
        {
            _modeActionBtn.Content = "⊞ Convert Tab Back to Auto-Flow";
            _modeActionBtn.Background = Brush.Parse("#0f766e");
        }
        else
        {
            _modeActionBtn.Content = "✥ Unlock Freeform Drag (Publisher 2D Canvas)";
            _modeActionBtn.Background = Brush.Parse("#3f5bca");
        }

        if (_surfaces.TryGetValue(_selectedNodeId, out SduiDesignerItemSurface? selSurf))
        {
            _selectedComponentType = selSurf.ComponentType;
            _editModalBtn.IsVisible = selSurf.ComponentType == "ModalButton";
            string posTag = selSurf.IsInsideFreeformCanvas
                ? $"X:{(int)SafeDouble(Canvas.GetLeft(selSurf))} Y:{(int)SafeDouble(Canvas.GetTop(selSurf))} • "
                : "Flow • ";
            string wTag = !double.IsNaN(selSurf.Width) ? $"{(int)selSurf.Width}px" : "Auto";
            string hTag = !double.IsNaN(selSurf.Height) ? $"{(int)selSurf.Height}px" : "Auto";
            _selectedHudText.Text = $"{selSummary}  [{posTag}W:{wTag} × H:{hTag}]";
        }
        else
        {
            _selectedComponentType = string.Empty;
            _editModalBtn.IsVisible = false;
            _selectedHudText.Text = string.IsNullOrEmpty(selSummary)
                ? "Click any element to select, drag, or resize"
                : selSummary;
        }
    }

    // ==========================================================================
    // 60FPS MOUSE MOVE, FLOW DROP-ZONES & 8-HANDLE RESIZE ENGINE
    // ==========================================================================
    public void BeginSurfaceMoveGesture(SduiDesignerItemSurface surface, Control captureTarget, PointerPressedEventArgs e)
    {
        _gestureSurface = surface;
        _gestureCaptureControl = captureTarget;
        _resizeDir = DesignerResizeDir.None;
        _isMoveArmed = true;
        _isDraggingMove = false;
        _flowDropTargetId = string.Empty;
        _flowDropZone = string.Empty;

        _pressPtInOverlay = e.GetPosition(_viewportOverlayGrid);
        _gestureParentCanvas = surface.Parent as Canvas;
        _pressPtInCanvas = _gestureParentCanvas != null
            ? e.GetPosition(_gestureParentCanvas)
            : _pressPtInOverlay;

        _origX = SafeDouble(Canvas.GetLeft(surface));
        _origY = SafeDouble(Canvas.GetTop(surface));
        _origW = !double.IsNaN(surface.Width) && surface.Width > 0 ? surface.Width : Math.Max(64, surface.Bounds.Width);
        _origH = !double.IsNaN(surface.Height) && surface.Height > 0 ? surface.Height : Math.Max(32, surface.Bounds.Height);

        e.Pointer.Capture(captureTarget);
    }

    // ==========================================================================
    // [LANDMARK START: SECTION_60FPS_FLOW_GRID_AND_FREEFORM_RESIZE_ENGINE]
    // Supports:
    //  1. Freeform 2D Canvas 8-handle X/Y/W/H resizing
    //  2. Flow Width shrinking (zero dead-zone when dragging left) & right-edge
    //     100% Stretch snap + live DataGrid vertical height unlocking
    //  3. Side-by-side 2-column GridPanel proportional split dragging
    // ==========================================================================
    public void BeginSurfaceResizeGesture(
        SduiDesignerItemSurface surface,
        Control handleControl,
        DesignerResizeDir dir,
        PointerPressedEventArgs e)
    {
        _gestureSurface = surface;
        _gestureCaptureControl = handleControl;
        _resizeDir = dir;
        _isMoveArmed = false;
        _isDraggingMove = false;
        _gestureParentMultiColGrid = null;
        _gestureParentGridNodeId = string.Empty;
        _pendingGridColWidthsSpec = string.Empty;

        _pressPtInOverlay = e.GetPosition(_viewportOverlayGrid);
        _gestureParentCanvas = surface.Parent as Canvas;
        _pressPtInCanvas = _gestureParentCanvas != null
            ? e.GetPosition(_gestureParentCanvas)
            : _pressPtInOverlay;

        if (_gestureParentCanvas == null &&
            dir is DesignerResizeDir.E or DesignerResizeDir.SE &&
            TryResolveEnclosingTwoColumnSplitGrid(surface, out Grid? splitGrid, out string splitGridId))
        {
            _gestureParentMultiColGrid = splitGrid;
            _gestureParentGridNodeId = splitGridId;
        }

        if (dir is DesignerResizeDir.N or DesignerResizeDir.S or DesignerResizeDir.NE or
            DesignerResizeDir.NW or DesignerResizeDir.SE or DesignerResizeDir.SW)
        {
            UnlockInnerVerticalBounds(surface.InnerRenderedControl);
        }

        _origX = SafeDouble(Canvas.GetLeft(surface));
        _origY = SafeDouble(Canvas.GetTop(surface));
        _origW = !double.IsNaN(surface.Width) && surface.Width > 0 ? surface.Width : Math.Max(64, surface.Bounds.Width);
        _origH = !double.IsNaN(surface.Height) && surface.Height > 0 ? surface.Height : Math.Max(32, surface.Bounds.Height);

        e.Pointer.Capture(handleControl);
    }

    private static void UnlockInnerVerticalBounds(Control ctrl)
    {
        if (ctrl is DataGrid dg)
        {
            dg.MinHeight = 80;
            dg.MaxHeight = 4000;
            return;
        }
        if (ctrl is Decorator dec && dec.Child != null)
        {
            UnlockInnerVerticalBounds(dec.Child);
        }
        else if (ctrl is Panel pnl)
        {
            foreach (Control ch in pnl.Children)
            {
                UnlockInnerVerticalBounds(ch);
            }
        }
    }

    private static bool TryResolveEnclosingTwoColumnSplitGrid(
        SduiDesignerItemSurface surface,
        out Grid? parentGrid,
        out string gridNodeId)
    {
        parentGrid = null;
        gridNodeId = string.Empty;

        if (surface.Parent is not Border cellBorder ||
            cellBorder.Parent is not Grid g ||
            g.ColumnDefinitions.Count != 2 ||
            g.Children.Count < 2 ||
            Grid.GetColumn(cellBorder) != 0)
        {
            return false;
        }

        StyledElement? cur = g.Parent;
        while (cur != null)
        {
            if (cur is SduiDesignerItemSurface parentSurf)
            {
                if (parentSurf.ComponentType == "GridPanel")
                {
                    parentGrid = g;
                    gridNodeId = parentSurf.NodeId;
                    return true;
                }
                break;
            }
            cur = cur.Parent;
        }
        return false;
    }

    private double ResolveFlowParentAvailableWidth(SduiDesignerItemSurface surface)
    {
        double viewportCap = Math.Max(360, _viewportOverlayGrid.Bounds.Width - 44);

        // If inside a 1-child multi-column GridPanel, span all columns and measure the full Grid width
        if (surface.Parent is Border singleCell &&
            singleCell.Parent is Grid singleGrid &&
            singleGrid.ColumnDefinitions.Count > 1 &&
            singleGrid.Children.Count == 1 &&
            singleGrid.Bounds.Width > 120)
        {
            Grid.SetColumnSpan(singleCell, singleGrid.ColumnDefinitions.Count);
            return Math.Min(viewportCap, singleGrid.Bounds.Width);
        }

        StyledElement? cur = surface.Parent;
        while (cur != null && !ReferenceEquals(cur, _canvasScroll))
        {
            if (cur is Border multiCell &&
                multiCell.Parent is Grid mg &&
                mg.ColumnDefinitions.Count > 1 &&
                mg.Children.Count > 1 &&
                multiCell.Bounds.Width > 80)
            {
                return Math.Min(viewportCap, multiCell.Bounds.Width);
            }
            if (cur is StackPanel sp && sp.Orientation == Orientation.Vertical && sp.Bounds.Width > 120)
            {
                return Math.Min(viewportCap, sp.Bounds.Width);
            }
            cur = cur.Parent;
        }
        return viewportCap;
    }

    private void OnGlobalPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_gestureSurface == null)
        {
            return;
        }

        int step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 1 : _snapStep;

        // --- PATH 1: 8-HANDLE & FULL-EDGE MOUSE RESIZING (60FPS) ---
        if (_resizeDir != DesignerResizeDir.None)
        {
            Point curPt = _gestureParentCanvas != null
                ? e.GetPosition(_gestureParentCanvas)
                : e.GetPosition(_viewportOverlayGrid);
            double dx = curPt.X - _pressPtInCanvas.X;
            double dy = curPt.Y - _pressPtInCanvas.Y;

            bool affectsWidth = _resizeDir is DesignerResizeDir.E or DesignerResizeDir.W or
                                DesignerResizeDir.NE or DesignerResizeDir.NW or
                                DesignerResizeDir.SE or DesignerResizeDir.SW;
            bool affectsHeight = _resizeDir is DesignerResizeDir.N or DesignerResizeDir.S or
                                 DesignerResizeDir.NE or DesignerResizeDir.NW or
                                 DesignerResizeDir.SE or DesignerResizeDir.SW;

            double newX = _origX;
            double newY = _origY;
            double newW = _origW;
            double newH = _origH;
            const double minW = 80.0;
            const double minH = 36.0;
            bool snapFullStretch = false;
            string hudWidthText = !double.IsNaN(_gestureSurface.Width) ? $"{(int)_gestureSurface.Width}px" : "Auto";

            if (affectsWidth && _gestureParentMultiColGrid != null && _gestureParentMultiColGrid.Bounds.Width > 160)
            {
                double totalGridW = _gestureParentMultiColGrid.Bounds.Width;
                double clampedLeftW = Math.Clamp(_origW + dx, totalGridW * 0.15, totalGridW * 0.85);
                double leftPct = Math.Round((clampedLeftW / totalGridW) * 100.0, 1);
                double rightPct = Math.Round(100.0 - leftPct, 1);

                _gestureParentMultiColGrid.ColumnDefinitions[0].Width = new GridLength(leftPct, GridUnitType.Star);
                _gestureParentMultiColGrid.ColumnDefinitions[1].Width = new GridLength(rightPct, GridUnitType.Star);
                _gestureSurface.ClearValue(WidthProperty);
                _gestureSurface.HorizontalAlignment = HorizontalAlignment.Stretch;

                _pendingGridColWidthsSpec =
                    $"{leftPct.ToString("0.#", CultureInfo.InvariantCulture)}*, {rightPct.ToString("0.#", CultureInfo.InvariantCulture)}*";
                hudWidthText = $"Cols {leftPct:0.#}% / {rightPct:0.#}%";
            }
            else if (affectsWidth)
            {
                if (_resizeDir is DesignerResizeDir.E or DesignerResizeDir.NE or DesignerResizeDir.SE)
                {
                    newW = SnapValue(Math.Max(minW, _origW + dx), step);
                    if (_gestureParentCanvas == null)
                    {
                        double availW = ResolveFlowParentAvailableWidth(_gestureSurface);
                        newW = Math.Min(newW, availW);
                        // Snap to 100% Stretch only when dragging RIGHT into the outer edge;
                        // dragging LEFT shrinks immediately with zero dead-zone.
                        if (dx > 0 && availW > 200 && newW >= availW - 10)
                        {
                            newW = availW;
                            snapFullStretch = true;
                        }
                    }
                }
                else if (_gestureParentCanvas != null &&
                         _resizeDir is DesignerResizeDir.W or DesignerResizeDir.NW or DesignerResizeDir.SW)
                {
                    double candLeft = SnapValue(Math.Max(0, _origX + dx), step);
                    newX = Math.Min(candLeft, _origX + _origW - minW);
                    newW = (_origX + _origW) - newX;
                }

                if (_gestureParentCanvas != null)
                {
                    Canvas.SetLeft(_gestureSurface, newX);
                    _gestureSurface.Width = newW;
                }
                else
                {
                    _gestureSurface.HorizontalAlignment = snapFullStretch
                        ? HorizontalAlignment.Stretch
                        : HorizontalAlignment.Left;
                    if (snapFullStretch)
                    {
                        _gestureSurface.ClearValue(WidthProperty);
                    }
                    else
                    {
                        _gestureSurface.Width = newW;
                    }
                }

                hudWidthText = snapFullStretch ? "100% Stretch" : $"{(int)newW}px";
            }

            if (affectsHeight)
            {
                if (_resizeDir is DesignerResizeDir.S or DesignerResizeDir.SE or DesignerResizeDir.SW)
                {
                    newH = SnapValue(Math.Max(minH, _origH + dy), step);
                }
                else if (_gestureParentCanvas != null &&
                         _resizeDir is DesignerResizeDir.N or DesignerResizeDir.NW or DesignerResizeDir.NE)
                {
                    double candTop = SnapValue(Math.Max(0, _origY + dy), step);
                    newY = Math.Min(candTop, _origY + _origH - minH);
                    newH = (_origY + _origH) - newY;
                    Canvas.SetTop(_gestureSurface, newY);
                }
                _gestureSurface.Height = newH;
            }

            _guideOverlayCanvas.Children.Clear();
            Point ovPt = e.GetPosition(_viewportOverlayGrid);
            string hudHeightText = affectsHeight
                ? $"{(int)newH}px"
                : (!double.IsNaN(_gestureSurface.Height) ? $"{(int)_gestureSurface.Height}px" : "Auto");
            DrawHudChip(ovPt.X + 14, ovPt.Y + 14,
                $"Resize: {hudWidthText} × {hudHeightText}",
                snapFullStretch ? "#10b981" : "#d4af37");
            return;
        }

        if (!_isMoveArmed)
        {
            return;
        }

        Point curInOverlay = e.GetPosition(_viewportOverlayGrid);
        double dist = Math.Sqrt(Math.Pow(curInOverlay.X - _pressPtInOverlay.X, 2) +
                                Math.Pow(curInOverlay.Y - _pressPtInOverlay.Y, 2));

        if (!_isDraggingMove && dist >= 6.0)
        {
            _isDraggingMove = true;
            _gestureSurface.ZIndex = 600;
        }

        if (!_isDraggingMove)
        {
            return;
        }

        // --- PATH 2: PUBLISHER FREEFORM 2D CANVAS DRAG + SMART ALIGNMENT GUIDES ---
        if (_gestureParentCanvas != null && _gestureSurface.IsInsideFreeformCanvas)
        {
            Point curInCanvas = e.GetPosition(_gestureParentCanvas);
            double candX = SnapValue(Math.Max(0, _origX + (curInCanvas.X - _pressPtInCanvas.X)), step);
            double candY = SnapValue(Math.Max(0, _origY + (curInCanvas.Y - _pressPtInCanvas.Y)), step);

            _guideOverlayCanvas.Children.Clear();
            ApplySmartAlignmentGuides(_gestureSurface, _gestureParentCanvas, ref candX, ref candY);

            Canvas.SetLeft(_gestureSurface, candX);
            Canvas.SetTop(_gestureSurface, candY);

            if (candY + _origH + 48 > _gestureParentCanvas.MinHeight)
            {
                _gestureParentCanvas.MinHeight = candY + _origH + 48;
            }

            DrawHudChip(curInOverlay.X + 14, curInOverlay.Y + 14,
                $"X: {(int)candX}  Y: {(int)candY}", "#06b6d4");
            return;
        }

        // --- PATH 3: FLOW / GRID VISUAL DRAG-AND-DROP WITH 5 LIVE DROP ZONES ---
        _guideOverlayCanvas.Children.Clear();
        _flowDropTargetId = string.Empty;
        _flowDropZone = string.Empty;

        SduiDesignerItemSurface? hitTarget = FindFlowDropTarget(_gestureSurface, curInOverlay);
        if (hitTarget != null)
        {
            Point? targetTopLeft = hitTarget.TranslatePoint(new Point(0, 0), _viewportOverlayGrid);
            if (targetTopLeft.HasValue && hitTarget.Bounds.Width > 8 && hitTarget.Bounds.Height > 8)
            {
                Rect r = new(targetTopLeft.Value, hitTarget.Bounds.Size);
                double rx = Math.Clamp((curInOverlay.X - r.X) / r.Width, 0.0, 1.0);
                double ry = Math.Clamp((curInOverlay.Y - r.Y) / r.Height, 0.0, 1.0);

                string zoneLabel;
                string zoneHex;

                if (rx < 0.22)
                {
                    _flowDropZone = "side_left";
                    zoneLabel = $"◧ Place Side-by-Side (Left of {hitTarget.ComponentType})";
                    zoneHex = "#10b981";
                    DrawDropBar(r.X - 3, r.Y, 6, r.Height, zoneHex);
                }
                else if (rx > 0.78)
                {
                    _flowDropZone = "side_right";
                    zoneLabel = $"◨ Place Side-by-Side (Right of {hitTarget.ComponentType})";
                    zoneHex = "#10b981";
                    DrawDropBar(r.Right - 3, r.Y, 6, r.Height, zoneHex);
                }
                else if (hitTarget.IsContainer && rx is > 0.28 and < 0.72 && ry is > 0.28 and < 0.72)
                {
                    _flowDropZone = "inside";
                    zoneLabel = $"⊞ Drop Inside {hitTarget.ComponentType}";
                    zoneHex = "#3b82f6";
                    DrawDropOutline(r, zoneHex);
                }
                else if (ry < 0.50)
                {
                    _flowDropZone = "above";
                    zoneLabel = $"⬆ Move Above {hitTarget.ComponentType}";
                    zoneHex = "#d4af37";
                    DrawDropBar(r.X, r.Y - 3, r.Width, 6, zoneHex);
                }
                else
                {
                    _flowDropZone = "below";
                    zoneLabel = $"⬇ Move Below {hitTarget.ComponentType}";
                    zoneHex = "#d4af37";
                    DrawDropBar(r.X, r.Bottom - 3, r.Width, 6, zoneHex);
                }

                _flowDropTargetId = hitTarget.NodeId;
                DrawHudChip(curInOverlay.X + 16, curInOverlay.Y + 16, zoneLabel, zoneHex);
                return;
            }
        }

        DrawHudChip(curInOverlay.X + 16, curInOverlay.Y + 16,
            $"Moving {_gestureSurface.ComponentType} — hover over target widget", "#94a3b8");
    }

    private async void OnGlobalPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_gestureSurface == null)
        {
            return;
        }

        SduiDesignerItemSurface active = _gestureSurface;
        DesignerResizeDir finishedResize = _resizeDir;
        bool wasMoveDrag = _isDraggingMove;
        bool wasFreeform = _gestureParentCanvas != null && active.IsInsideFreeformCanvas;
        string dropTarget = _flowDropTargetId;
        string dropZone = _flowDropZone;
        string committedGridId = _gestureParentGridNodeId;
        string committedColWidths = _pendingGridColWidthsSpec;

        _gestureSurface = null;
        _resizeDir = DesignerResizeDir.None;
        _isMoveArmed = false;
        _isDraggingMove = false;
        _flowDropTargetId = string.Empty;
        _flowDropZone = string.Empty;
        _gestureParentMultiColGrid = null;
        _gestureParentGridNodeId = string.Empty;
        _pendingGridColWidthsSpec = string.Empty;
        _guideOverlayCanvas.Children.Clear();

        if (_gestureCaptureControl != null)
        {
            e.Pointer.Capture(null);
            _gestureCaptureControl = null;
        }

        // 1. Commit Resize Gesture
        if (finishedResize != DesignerResizeDir.None)
        {
            bool affectsWidth = finishedResize is DesignerResizeDir.E or DesignerResizeDir.W or
                                DesignerResizeDir.NE or DesignerResizeDir.NW or
                                DesignerResizeDir.SE or DesignerResizeDir.SW;
            bool affectsHeight = finishedResize is DesignerResizeDir.N or DesignerResizeDir.S or
                                 DesignerResizeDir.NE or DesignerResizeDir.NW or
                                 DesignerResizeDir.SE or DesignerResizeDir.SW;

            if (!string.IsNullOrEmpty(committedGridId) && !string.IsNullOrEmpty(committedColWidths))
            {
                await ExecuteStudioPostAsync("/api/sdui-studio/node/grid-cols-commit", new
                {
                    node_id = committedGridId,
                    col_widths = committedColWidths
                }, $"Updated 2-column split ({committedColWidths}).");

                if (!affectsHeight)
                {
                    return;
                }
            }

            int finalX = (int)Math.Round(SafeDouble(Canvas.GetLeft(active)));
            int finalY = (int)Math.Round(SafeDouble(Canvas.GetTop(active)));
            bool snappedStretch = affectsWidth && !wasFreeform &&
                                  string.IsNullOrEmpty(committedColWidths) &&
                                  double.IsNaN(active.Width);
            int finalW = (affectsWidth && string.IsNullOrEmpty(committedColWidths) && !double.IsNaN(active.Width))
                ? (int)Math.Round(active.Width)
                : 0;
            int finalH = (affectsHeight && !double.IsNaN(active.Height))
                ? (int)Math.Round(active.Height)
                : 0;

            await ExecuteStudioPostAsync("/api/sdui-studio/node/box-commit", new
            {
                node_id = active.NodeId,
                has_position = wasFreeform,
                x = finalX,
                y = finalY,
                has_size = true,
                auto_stretch_width = snappedStretch,
                width = finalW,
                height = finalH,
                clear_size = false
            }, snappedStretch
                ? $"Snapped {active.ComponentType} to 100% responsive full width."
                : $"Resized {active.ComponentType} ({(finalW > 0 ? finalW + "px" : "Auto")}×{(finalH > 0 ? finalH + "px" : "Auto")}).");
            return;
        }

        // 2. Commit Freeform 2D Canvas Move
        if (wasMoveDrag && wasFreeform)
        {
            int finalX = (int)Math.Round(SafeDouble(Canvas.GetLeft(active)));
            int finalY = (int)Math.Round(SafeDouble(Canvas.GetTop(active)));
            await ExecuteStudioPostAsync("/api/sdui-studio/node/box-commit", new
            {
                node_id = active.NodeId,
                has_position = true,
                x = finalX,
                y = finalY,
                has_size = false,
                width = 0,
                height = 0,
                clear_size = false
            }, $"Moved {active.ComponentType} to X:{finalX}, Y:{finalY}.");
            return;
        }

        // 3. Commit Flow / Grid Drag-and-Drop Re-Order / Side-by-Side Split
        if (wasMoveDrag && !string.IsNullOrEmpty(dropTarget) && !string.IsNullOrEmpty(dropZone))
        {
            await ExecuteStudioPostAsync("/api/sdui-studio/node/drag-drop", new
            {
                source_node_id = active.NodeId,
                target_node_id = dropTarget,
                drop_zone = dropZone
            }, $"Moved {active.ComponentType} ({dropZone}).");
            return;
        }

        // 4. Plain Click -> Select Widget & Sync Studio Property Inspector
        if (string.Equals(active.NodeId, _selectedNodeId, StringComparison.OrdinalIgnoreCase))
        {
            CtsDiagnostics.Trace("CTS-SDUI-DESIGNER",
                $"Skipped redundant /select POST for already-selected node '{active.NodeId}'.");
            return;
        }

        await ExecuteStudioPostAsync("/api/sdui-studio/select", new
        {
            node_id = active.NodeId,
            component_type = active.ComponentType
        }, string.Empty);
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_60FPS_FLOW_GRID_AND_FREEFORM_RESIZE_ENGINE]
    // ==========================================================================

    // ==========================================================================
    // 1-CLICK LIVE SCREEN MEASURE -> FREEFORM PUBLISHER 2D CANVAS CONVERTER
    // Reads the live rendered (X, Y, Width, Height) of every card/widget on the
    // currently visible tab so unlocking freeform mode preserves exact layout!
    // ==========================================================================
    private async Task OnToggleFreeformModeClickedAsync()
    {
        string targetTabId = ResolveCurrentlyVisibleTabNodeId();

        if (_activeTabIsFreeform)
        {
            await ExecuteStudioPostAsync(
                "/api/sdui-studio/canvas/reset-flow",
                new { tab_node_id = targetTabId },
                "Converted tab back to responsive flow/grid rows.");
            return;
        }

        Control? originCtrl = ResolveActiveTabBodyOrigin(out string resolvedTabNodeId);
        if (!string.IsNullOrEmpty(resolvedTabNodeId))
        {
            targetTabId = resolvedTabNodeId;
        }
        originCtrl ??= _layoutRootHost;

        var placements = new List<object>();
        double maxBottom = 640.0;

        foreach (var (nid, surf) in _surfaces)
        {
            if (nid == targetTabId || !surf.IsVisible || surf.Bounds.Width < 12 || surf.Bounds.Height < 12)
            {
                continue;
            }

            // Skip pure invisible layout scaffolding (StackPanel / GridPanel / SplitView / TabControl)
            // while keeping Cards, Accordions, and all visual leaf widgets intact!
            if (surf.ComponentType is "StackPanel" or "GridPanel" or "SplitView" or "TabControl" or "TabPanel")
            {
                continue;
            }

            // If this widget sits inside a Card or AccordionSection, keep it inside its parent Card
            // rather than ripping inner form fields out of their Card!
            if (HasAncestorCardOrAccordion(surf, originCtrl))
            {
                continue;
            }

            Point? pt = surf.TranslatePoint(new Point(0, 0), originCtrl);
            if (!pt.HasValue)
            {
                continue;
            }

            int sx = (int)SnapValue(Math.Max(8, pt.Value.X), _snapStep);
            int sy = (int)SnapValue(Math.Max(8, pt.Value.Y), _snapStep);
            int sw = (int)SnapValue(Math.Max(80, surf.Bounds.Width), _snapStep);
            int sh = (int)SnapValue(Math.Max(36, surf.Bounds.Height), _snapStep);

            maxBottom = Math.Max(maxBottom, sy + sh + 80);
            placements.Add(new
            {
                node_id = nid,
                x = sx,
                y = sy,
                width = sw,
                height = sh
            });
        }

        if (placements.Count == 0)
        {
            _statusToastText.Text = "No measurable visual blocks found on active tab.";
            return;
        }

        await ExecuteStudioPostAsync(
            "/api/sdui-studio/canvas/convert-freeform",
            new
            {
                tab_node_id = targetTabId,
                canvas_min_height = (int)Math.Ceiling(maxBottom),
                placements
            },
            $"Unlocked {placements.Count} elements onto Publisher 2D Canvas — click & drag freely!");
    }

    private string ResolveCurrentlyVisibleTabNodeId()
    {
        if (_layoutRootHost.Child is TabControl tc &&
            tc.SelectedItem is TabItem ti &&
            ti.Tag is string tabNid &&
            !string.IsNullOrWhiteSpace(tabNid))
        {
            return tabNid;
        }
        return _activeTabNodeId;
    }

    private Control? ResolveActiveTabBodyOrigin(out string tabNodeId)
    {
        tabNodeId = _activeTabNodeId;
        if (_layoutRootHost.Child is TabControl tc && tc.SelectedItem is TabItem ti)
        {
            if (ti.Tag is string taggedId && !string.IsNullOrWhiteSpace(taggedId))
            {
                tabNodeId = taggedId;
            }
            if (ti.Content is Border frame && frame.Child is ScrollViewer sv && sv.Content is Control inner)
            {
                return inner;
            }
            if (ti.Content is ScrollViewer sv2 && sv2.Content is Control inner2)
            {
                return inner2;
            }
            if (ti.Content is Control c)
            {
                return c;
            }
        }
        return _layoutRootHost.Child;
    }

    // ==========================================================================
    // [LANDMARK START: SECTION_DESIGNER_TREE_ANCESTRY_HELPERS]
    // Walks Avalonia's StyledElement.Parent hierarchy to keep inner Card/Accordion
    // children grouped and prevent dropping a container inside its own child.
    // ==========================================================================
    private static bool HasAncestorCardOrAccordion(Control start, Control stopAt)
    {
        // StyledElement.Parent traverses Panel.Children, Border.Child, and ContentControl.Content
        StyledElement? cur = start.Parent;
        while (cur != null && !ReferenceEquals(cur, stopAt))
        {
            if (cur is SduiDesignerItemSurface parentSurf &&
                parentSurf.ComponentType is "Card" or "Accordion" or "AccordionSection")
            {
                return true;
            }
            cur = cur.Parent;
        }
        return false;
    }

    private SduiDesignerItemSurface? FindFlowDropTarget(SduiDesignerItemSurface dragged, Point ptInOverlay)
    {
        SduiDesignerItemSurface? best = null;
        double smallestArea = double.MaxValue;

        foreach (SduiDesignerItemSurface cand in _surfaces.Values)
        {
            if (ReferenceEquals(cand, dragged) || !cand.IsVisible ||
                cand.ComponentType is "TabControl" or "TabPanel" ||
                IsDescendantOf(cand, dragged))
            {
                continue;
            }

            Point? tl = cand.TranslatePoint(new Point(0, 0), _viewportOverlayGrid);
            if (!tl.HasValue) continue;

            Rect rect = new(tl.Value, cand.Bounds.Size);
            if (!rect.Contains(ptInOverlay)) continue;

            double area = rect.Width * rect.Height;
            if (area < smallestArea)
            {
                smallestArea = area;
                best = cand;
            }
        }
        return best;
    }

    private static bool IsDescendantOf(StyledElement candidate, StyledElement ancestor)
    {
        StyledElement? cur = candidate.Parent;
        while (cur != null)
        {
            if (ReferenceEquals(cur, ancestor)) return true;
            cur = cur.Parent;
        }
        return false;
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_DESIGNER_TREE_ANCESTRY_HELPERS]
    // ==========================================================================

    private void ApplySmartAlignmentGuides(
        SduiDesignerItemSurface moving,
        Canvas parentCanvas,
        ref double candX,
        ref double candY)
    {
        const double threshold = 6.0;
        double w = _origW;
        double h = _origH;
        bool snappedX = false;
        bool snappedY = false;

        foreach (Control sib in parentCanvas.Children)
        {
            if (ReferenceEquals(sib, moving) || sib is not SduiDesignerItemSurface sibSurf || !sibSurf.IsVisible)
            {
                continue;
            }

            double sx = SafeDouble(Canvas.GetLeft(sibSurf));
            double sy = SafeDouble(Canvas.GetTop(sibSurf));
            double sw = sibSurf.Bounds.Width > 0 ? sibSurf.Bounds.Width : SafeDouble(sibSurf.Width);
            double sh = sibSurf.Bounds.Height > 0 ? sibSurf.Bounds.Height : SafeDouble(sibSurf.Height);

            if (!snappedX)
            {
                (double myEdge, double sibEdge)[] xPairs =
                {
                    (candX, sx),
                    (candX + w, sx + sw),
                    (candX, sx + sw),
                    (candX + w, sx),
                    (candX + w / 2.0, sx + sw / 2.0)
                };
                foreach (var (mEdge, sEdge) in xPairs)
                {
                    if (Math.Abs(mEdge - sEdge) <= threshold)
                    {
                        candX += (sEdge - mEdge);
                        snappedX = true;
                        Point? ov = parentCanvas.TranslatePoint(new Point(sEdge, 0), _viewportOverlayGrid);
                        if (ov.HasValue)
                        {
                            DrawAlignmentLine(ov.Value.X, 0, ov.Value.X, _viewportOverlayGrid.Bounds.Height);
                        }
                        break;
                    }
                }
            }

            if (!snappedY)
            {
                (double myEdge, double sibEdge)[] yPairs =
                {
                    (candY, sy),
                    (candY + h, sy + sh),
                    (candY, sy + sh),
                    (candY + h, sy),
                    (candY + h / 2.0, sy + sh / 2.0)
                };
                foreach (var (mEdge, sEdge) in yPairs)
                {
                    if (Math.Abs(mEdge - sEdge) <= threshold)
                    {
                        candY += (sEdge - mEdge);
                        snappedY = true;
                        Point? ov = parentCanvas.TranslatePoint(new Point(0, sEdge), _viewportOverlayGrid);
                        if (ov.HasValue)
                        {
                            DrawAlignmentLine(0, ov.Value.Y, _viewportOverlayGrid.Bounds.Width, ov.Value.Y);
                        }
                        break;
                    }
                }
            }
        }
    }

    private void DrawAlignmentLine(double x1, double y1, double x2, double y2)
    {
        _guideOverlayCanvas.Children.Add(new Line
        {
            StartPoint = new Point(x1, y1),
            EndPoint = new Point(x2, y2),
            Stroke = Brush.Parse("#06b6d4"),
            StrokeThickness = 1.5,
            StrokeDashArray = new AvaloniaList<double> { 5, 3 },
            IsHitTestVisible = false
        });
    }

    private void DrawDropBar(double x, double y, double w, double h, string hex)
    {
        var bar = new Border
        {
            Width = Math.Max(6, w),
            Height = Math.Max(6, h),
            Background = Brush.Parse(hex),
            CornerRadius = new CornerRadius(3),
            IsHitTestVisible = false
        };
        Canvas.SetLeft(bar, x);
        Canvas.SetTop(bar, y);
        _guideOverlayCanvas.Children.Add(bar);
    }

    private void DrawDropOutline(Rect r, string hex)
    {
        var rect = new Rectangle
        {
            Width = r.Width,
            Height = r.Height,
            Stroke = Brush.Parse(hex),
            Fill = Brush.Parse("#183b82f6"),
            StrokeThickness = 2.5,
            StrokeDashArray = new AvaloniaList<double> { 6, 3 },
            RadiusX = 6,
            RadiusY = 6,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(rect, r.X);
        Canvas.SetTop(rect, r.Y);
        _guideOverlayCanvas.Children.Add(rect);
    }

    private void DrawHudChip(double x, double y, string text, string borderHex)
    {
        var chip = new Border
        {
            Background = Brush.Parse("#EB090e1a"),
            BorderBrush = Brush.Parse(borderHex),
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(8, 4),
            IsHitTestVisible = false,
            Child = new TextBlock
            {
                Text = text,
                FontSize = 11,
                FontWeight = FontWeight.Bold,
                FontFamily = new FontFamily("Consolas, Monospace"),
                Foreground = Brushes.White
            }
        };
        Canvas.SetLeft(chip, Math.Max(8, x));
        Canvas.SetTop(chip, Math.Max(8, y));
        _guideOverlayCanvas.Children.Add(chip);
    }

    // ==========================================================================
    // TOOLBAR ACTIONS & KEYBOARD SHORTCUTS (NUDGE, UNDO, DELETE, PUBLISH)
    // ==========================================================================
    private async Task ResetSelectedWidgetSizeAsync()
    {
        if (string.IsNullOrEmpty(_selectedNodeId)) return;
        await ExecuteStudioPostAsync("/api/sdui-studio/node/box-commit", new
        {
            node_id = _selectedNodeId,
            has_position = false,
            x = 0,
            y = 0,
            has_size = false,
            width = 0,
            height = 0,
            clear_size = true
        }, "Reset widget Width/Height to responsive Auto/Stretch.");
    }

    private async Task AdjustZOrderAsync(string dir)
    {
        if (string.IsNullOrEmpty(_selectedNodeId)) return;
        await ExecuteStudioPostAsync("/api/sdui-studio/node/z-order", new
        {
            node_id = _selectedNodeId,
            direction = dir
        }, $"Adjusted layer Z-order ({dir}).");
    }

    private async Task EnterSelectedModalFormAsync()
    {
        if (string.IsNullOrEmpty(_selectedNodeId)) return;
        await ExecuteStudioPostAsync("/api/sdui-studio/select-modal-child", new
        {
            node_id = _selectedNodeId
        }, "Focused ModalButton inner form.");
    }

    private async Task QuickInsertWidgetAsync(string primitiveType)
    {
        string tabId = ResolveCurrentlyVisibleTabNodeId();
        await ExecuteStudioPostAsync("/api/sdui-studio/node/quick-insert", new
        {
            primitive_type = primitiveType,
            tab_node_id = tabId,
            x = 32,
            y = 32
        }, $"Inserted new {primitiveType}.");
    }

    private async Task DeleteSelectedWidgetAsync()
    {
        if (string.IsNullOrEmpty(_selectedNodeId)) return;
        GatewayApiResult res = await _api.SendRawJsonAsync("DELETE", "/api/sdui-studio/node/selected", "{}");
        if (res.IsSuccess)
        {
            _statusToastText.Text = "Deleted selected widget (Ctrl+Z to Undo).";
            await _notifyStudioRefresh();
        }
        else
        {
            _statusToastText.Text = DaemonGatewayClient.ExtractJsonField(res.BodyText, "error") ?? "Delete rejected.";
        }
    }

    private async Task PublishLiveAsync()
    {
        _statusToastText.Text = "Validating & publishing live SDUI layout...";
        GatewayApiResult res = await _api.PostJsonAsync("/api/sdui-studio/publish", new { });
        if (res.IsSuccess)
        {
            _statusToastText.Text = "Published live! Syncing open workspace...";
            await _notifyStudioRefresh();
            if (_mainOwner != null)
            {
                await _mainOwner.NotifyExternalLayoutPublishedAsync();
            }
        }
        else
        {
            _statusToastText.Text = DaemonGatewayClient.ExtractJsonField(res.BodyText, "error") ?? "Publish failed.";
        }
    }

    private async Task ExecuteStudioPostAsync(string endpoint, object payload, string toastMsg)
    {
        GatewayApiResult res = await _api.PostJsonAsync(endpoint, payload);
        if (res.IsSuccess)
        {
            if (!string.IsNullOrEmpty(toastMsg))
            {
                _statusToastText.Text = toastMsg;
            }
            await _notifyStudioRefresh();
        }
        else
        {
            _statusToastText.Text = DaemonGatewayClient.ExtractJsonField(res.BodyText, "error")
                                    ?? $"HTTP {res.StatusCode}";
        }
    }

    private async void OnDesignerKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F12)
        {
            e.Handled = true;
            CtsDiagnosticWindow.Toggle(this);
            return;
        }

        if (e.Source is TextBox)
        {
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.Z)
        {
            e.Handled = true;
            await ExecuteStudioPostAsync("/api/sdui-studio/undo", new { }, "Undid last edit.");
            return;
        }
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.S)
        {
            e.Handled = true;
            await PublishLiveAsync();
            return;
        }
        if (e.Key == Key.Delete && !string.IsNullOrEmpty(_selectedNodeId))
        {
            e.Handled = true;
            await DeleteSelectedWidgetAsync();
            return;
        }

        if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down &&
            _surfaces.TryGetValue(_selectedNodeId, out SduiDesignerItemSurface? surf))
        {
            e.Handled = true;
            int step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 1 : _snapStep;
            if (surf.IsInsideFreeformCanvas)
            {
                int nx = (int)SafeDouble(Canvas.GetLeft(surf)) + (e.Key == Key.Left ? -step : (e.Key == Key.Right ? step : 0));
                int ny = (int)SafeDouble(Canvas.GetTop(surf)) + (e.Key == Key.Up ? -step : (e.Key == Key.Down ? step : 0));
                await ExecuteStudioPostAsync("/api/sdui-studio/node/box-commit", new
                {
                    node_id = surf.NodeId,
                    has_position = true,
                    x = Math.Max(0, nx),
                    y = Math.Max(0, ny),
                    has_size = false,
                    width = 0,
                    height = 0,
                    clear_size = false
                }, $"Nudged to X:{Math.Max(0, nx)}, Y:{Math.Max(0, ny)}");
            }
            else
            {
                string ep = e.Key is Key.Up or Key.Left ? "/api/sdui-studio/node/move-up" : "/api/sdui-studio/node/move-down";
                await ExecuteStudioPostAsync(ep, new { }, "Reordered widget.");
            }
        }
    }

    public void CloseForTeardown()
    {
        if (_isTeardownClosing) return;
        _isTeardownClosing = true;
        _canvasRenderer.ResetRegistry();
        Close();
    }

    private static double SnapValue(double val, int step) =>
        step <= 1 ? Math.Round(val) : Math.Round(val / step) * step;

    private static double SafeDouble(double v) => double.IsNaN(v) || double.IsInfinity(v) ? 0.0 : v;

    private static string TryGetStr(JsonElement obj, string key, string fallback = "") =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out JsonElement p) && p.ValueKind == JsonValueKind.String
            ? p.GetString() ?? fallback
            : fallback;

    private static bool TryGetBool(JsonElement obj, string key, bool fallback = false) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out JsonElement p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? p.GetBoolean()
            : fallback;
}
// [LANDMARK END: SECTION_PUBLISHER_LIVE_DUMB_DESIGNER_WINDOW]
