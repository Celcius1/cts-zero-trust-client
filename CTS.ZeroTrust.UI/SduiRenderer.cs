// ==============================================================================
// CTS ZERO TRUST ENGINE - UNIVERSAL 24-PRIMITIVE MASTER SDUI RENDERER
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
// [LANDMARK START: SECTION_SDUI_RENDERER_HEADER_AND_STATE]
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using CTS.ZeroTrust.Core;
using QRCoder;

namespace CTS.ZeroTrust.UI;

public sealed class SduiRenderer
{
    private sealed class FloatingTabRegistration
    {
        public string AppId { get; init; } = string.Empty;
        public string AppTitle { get; init; } = string.Empty;
        public string TabKey { get; init; } = string.Empty;
        public string TabTitle { get; init; } = string.Empty;
        public int TabIndex { get; init; }
        public TabControl ParentTabControl { get; init; } = null!;
        public TabItem TabItem { get; init; } = null!;
        public Border DockedContentHost { get; init; } = null!;
        public Control LiveBodyControl { get; init; } = null!;
        public Action RefreshDockedVisibilityState { get; init; } = null!;
        public SduiFloatingTabWindow? FloatingWindow { get; set; }
    }

    private readonly Window _ownerWindow;
    private readonly DaemonGatewayClient _api;
    private readonly WorkspaceWindowLayoutStore _layoutStore = new();
    private readonly List<FloatingTabRegistration> _floatingTabs = new();
    private readonly Dictionary<string, SduiLiveDesignerWindow> _liveDesignerWindows = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, Func<string?, Task>> _refreshTargets = new(StringComparer.OrdinalIgnoreCase);

    private string _activeAppId = "workspace_module";
    private string _activeAppTitle = "Workspace Module";
    private bool _isWorkspaceRootTabPass;

    private int _designModeDepth;
    private int _freeformCanvasParentDepth;
    private string _activeDesignSelectEndpoint = string.Empty;
    private bool IsInDesignMode => _designModeDepth > 0;

    // Set when this renderer instance lives inside SduiLiveDesignerWindow
    public SduiLiveDesignerWindow? ActiveDesignerWindow { get; set; }

    public event Action<string, Bitmap>? OnOperatorAvatarUpdated;

    public SduiRenderer(Window ownerWindow, DaemonGatewayClient api)
    {
        _ownerWindow = ownerWindow;
        _api = api;
    }

    public void SetActiveApplicationContext(string appId, string appTitle)
    {
        _activeAppId = string.IsNullOrWhiteSpace(appId) ? "workspace_module" : appId.Trim();
        _activeAppTitle = string.IsNullOrWhiteSpace(appTitle) ? _activeAppId : appTitle.Trim();
        _isWorkspaceRootTabPass = true;
    }

    public void CloseAllFloatingWindowsForTeardown()
    {
        foreach (FloatingTabRegistration reg in _floatingTabs.ToList())
        {
            reg.FloatingWindow?.CloseForWorkspaceTeardown();
            reg.FloatingWindow = null;
        }
        foreach (SduiLiveDesignerWindow win in _liveDesignerWindows.Values.ToList())
        {
            win.CloseForTeardown();
        }
        _liveDesignerWindows.Clear();
    }

    public void RestoreSavedFloatingTabsForActiveApp()
    {
        foreach (FloatingTabRegistration reg in _floatingTabs.ToList())
        {
            if (reg.FloatingWindow != null) continue;
            if (_layoutStore.TryResolveAutoRestorePlacement(_ownerWindow, reg.AppId, reg.TabKey, out SavedTabWindowPlacement saved))
            {
                UndockTabIntoFloatingWindow(reg, saved);
            }
        }
    }

    public void ResetRegistry()
    {
        _refreshTargets.Clear();
        _floatingTabs.Clear();
        _liveDesignerWindows.Clear();
        _isWorkspaceRootTabPass = false;
        _designModeDepth = 0;
        _freeformCanvasParentDepth = 0;
        _activeDesignSelectEndpoint = string.Empty;
    }

    // ==========================================================================
    // [LANDMARK START: SECTION_SDUI_COALESCED_PARALLEL_REFRESH_ENGINE]
    // Batches overlapping RefreshAllComponentsAsync() triggers into a single
    // parallel wave and defers detached background tabs until AttachedToVisualTree.
    // ==========================================================================
    private readonly object _refreshWaveLock = new();
    private Task? _activeRefreshWaveTask;
    private bool _trailingRefreshRequested;

    private void RegisterRefreshTarget(
        string id,
        Control anchorControl,
        Func<string?, Task> rawRefreshFn,
        bool refreshWhenDetached = false)
    {
        if (IsInDesignMode || string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        int staleWhileDetached = 0;
        bool hasAttachedOnce = TopLevel.GetTopLevel(anchorControl) != null;

        anchorControl.AttachedToVisualTree += async (_, _) =>
        {
            if (!hasAttachedOnce)
            {
                // Initial attach runs the control's own Loaded handler; clear any pre-attach stale flag
                hasAttachedOnce = true;
                Interlocked.Exchange(ref staleWhileDetached, 0);
                return;
            }

            if (Interlocked.Exchange(ref staleWhileDetached, 0) == 1)
            {
                CtsDiagnostics.Trace("CTS-SDUI-REFRESH", $"Flushing deferred refresh for re-selected tab widget '{id}'.");
                try
                {
                    await rawRefreshFn(null);
                }
                catch (Exception ex)
                {
                    CtsDiagnostics.Warn("CTS-SDUI-REFRESH", $"Deferred attach refresh warning ('{id}'): {ex.Message}");
                }
            }
        };

        _refreshTargets[id] = async filterArg =>
        {
            if (filterArg == null && !refreshWhenDetached && TopLevel.GetTopLevel(anchorControl) == null)
            {
                Volatile.Write(ref staleWhileDetached, 1);
                CtsDiagnostics.Trace("CTS-SDUI-REFRESH", $"Skipped background GET for detached tab widget '{id}'.");
                return;
            }

            Interlocked.Exchange(ref staleWhileDetached, 0);
            await rawRefreshFn(filterArg);
        };
    }

    public Task RefreshAllComponentsAsync()
    {
        lock (_refreshWaveLock)
        {
            if (_activeRefreshWaveTask != null)
            {
                _trailingRefreshRequested = true;
                CtsDiagnostics.Trace("CTS-SDUI-REFRESH", "Merged overlapping RefreshAllComponentsAsync() into active wave.");
                return _activeRefreshWaveTask;
            }

            _trailingRefreshRequested = false;
            _activeRefreshWaveTask = RunCoalescedRefreshWaveAsync();
            return _activeRefreshWaveTask;
        }
    }

    private async Task RunCoalescedRefreshWaveAsync()
    {
        try
        {
            while (true)
            {
                // 50ms batching window merges rapid consecutive triggers & enables single-flight GET sharing
                await Task.Delay(50);

                lock (_refreshWaveLock)
                {
                    _trailingRefreshRequested = false;
                }

                List<Func<string?, Task>> snapshot = await Dispatcher.UIThread.InvokeAsync(
                    () => _refreshTargets.Values.ToList());

                if (snapshot.Count > 0)
                {
                    CtsDiagnostics.Trace("CTS-SDUI-REFRESH",
                        $"Running parallel SDUI refresh wave ({snapshot.Count} registered target(s))...");
                    var tasks = new List<Task>(snapshot.Count);
                    foreach (Func<string?, Task> refreshFn in snapshot)
                    {
                        tasks.Add(InvokeRefreshTargetSafeAsync(refreshFn));
                    }
                    await Task.WhenAll(tasks);
                }

                lock (_refreshWaveLock)
                {
                    if (!_trailingRefreshRequested)
                    {
                        _activeRefreshWaveTask = null;
                        return;
                    }
                    _trailingRefreshRequested = false;
                }
            }
        }
        finally
        {
            lock (_refreshWaveLock)
            {
                _activeRefreshWaveTask = null;
                _trailingRefreshRequested = false;
            }
        }
    }

    private static async Task InvokeRefreshTargetSafeAsync(Func<string?, Task> refreshFn)
    {
        try
        {
            await refreshFn(null);
        }
        catch (Exception ex)
        {
            CtsDiagnostics.Warn("CTS-SDUI-REFRESH", $"Refresh target warning: {ex.Message}");
        }
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_SDUI_COALESCED_PARALLEL_REFRESH_ENGINE]
    // ==========================================================================

    private Window ResolveHostWindow(Control? sourceControl) =>
        (sourceControl != null ? TopLevel.GetTopLevel(sourceControl) as Window : null) ?? _ownerWindow;

    private MainWindow? ResolveMainOwnerWindow() =>
        _ownerWindow as MainWindow ?? (_ownerWindow is SduiStandaloneAppWindow sw ? sw.MainOwner : null);
    // [LANDMARK END: SECTION_SDUI_RENDERER_HEADER_AND_STATE]

    // ==========================================================================
    // RECURSIVE MASTER DISPATCHER (24 PRIMITIVES + PUBLISHER FREEFORM CANVAS)
    // ==========================================================================
    public Control RenderComponent(JsonElement node)
    {
        if (node.ValueKind != JsonValueKind.Object)
        {
            return new Panel();
        }

        string type = GetStr(node, "type");
        JsonElement props = node.TryGetProperty("properties", out JsonElement p) && p.ValueKind == JsonValueKind.Object
            ? p
            : default;

        bool wasInDesignMode = IsInDesignMode;
        bool nodeEnablesDesign = GetBool(node, "design_mode", false);
        bool parentIsFreeform = _freeformCanvasParentDepth > 0;
        string prevSelectEndpoint = _activeDesignSelectEndpoint;
        string nodeSelectEndpoint = GetStr(node, "design_select_action", GetStr(props, "design_select_action"));

        if (nodeEnablesDesign) _designModeDepth++;
        if (!string.IsNullOrWhiteSpace(nodeSelectEndpoint)) _activeDesignSelectEndpoint = nodeSelectEndpoint.Trim();

        // Child widgets inside a Freeform Canvas container do not inherit parentIsFreeform into THEIR inner children
        int savedFreeformDepth = _freeformCanvasParentDepth;
        _freeformCanvasParentDepth = 0;

        HashSet<string>? preDesignRefreshKeys = (!wasInDesignMode && IsInDesignMode)
            ? new HashSet<string>(_refreshTargets.Keys, StringComparer.OrdinalIgnoreCase)
            : null;

        try
        {
            Control rendered = type switch
            {
                "StackPanel"       => BuildStackPanel(node, props),
                "GridPanel"        => BuildGridPanel(node, props),
                "SplitView"        => BuildSplitView(node, props),
                "Card"             => BuildCard(node, props),
                "TabControl"       => BuildTabControl(node),
                "TabPanel"         => BuildTabPanel(node, props),
                "Accordion"        => BuildAccordion(node),
                "AccordionSection" => BuildAccordionSection(node, props),

                "TextBlock"        => BuildTextBlock(props),
                "AlertBanner"      => BuildAlertBanner(props),
                "StatCard"         => BuildStatCard(props),
                "DataGrid"         => BuildDataGrid(props),
                "KeyValueList"     => BuildKeyValueList(props),
                "TreeView"         => BuildTreeView(props),
                "TimelineFeed"     => BuildTimelineFeed(props),
                "ChartWidget"      => BuildChartWidget(props),

                "ActionForm"       => BuildActionForm(props, parentModal: null),
                "Button"           => BuildButton(props),
                "ModalButton"      => BuildModalButton(props),
                "ConfirmButton"    => BuildConfirmButton(props),
                "SearchFilterBar"  => BuildSearchFilterBar(props),

                "MediaStreamTile"  => BuildMediaStreamTile(props),
                "DocumentViewer"   => BuildDocumentViewer(props),
                "TerminalSession"  => BuildTerminalSession(props),
                "QrCodeDisplay"    => BuildQrCodeDisplay(props),

                _ => new Border
                {
                    Background = Brush.Parse("#1e293b"),
                    BorderBrush = Brush.Parse("#f59e0b"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(12),
                    Child = new TextBlock
                    {
                        Text = $"Unrecognised SDUI component type: '{type}'",
                        Foreground = Brush.Parse("#f59e0b")
                    }
                }
            };

            if (rendered is not TabItem)
            {
                rendered = ApplyUniversalLayoutBox(rendered, props, applyCanvasCoords: !IsInDesignMode && parentIsFreeform);
            }

            if (!IsInDesignMode)
            {
                return rendered;
            }

            string nodeId = GetStr(node, "node_id", GetStr(props, "id"));
            if (string.IsNullOrWhiteSpace(nodeId))
            {
                return rendered;
            }

            bool isSelected = GetBool(node, "design_selected", false);
            string designLabel = GetStr(node, "design_label", $"{type} • {nodeId}");

            if (rendered is TabItem tabItem)
            {
                tabItem.Tag = nodeId;
                DecorateTabItemForDesignMode(tabItem, nodeId, designLabel, isSelected, _activeDesignSelectEndpoint);
                return tabItem;
            }

            // [LANDMARK START: SECTION_DESIGNER_SKIP_ROOT_TABCONTROL_WRAP]
            if (ActiveDesignerWindow != null)
            {
                // Keep TabControl tab bars and synthetic freeform canvas roots unwrapped
                // so tab-switching clicks and empty-canvas clicks are never intercepted.
                if (type.Equals("TabControl", StringComparison.OrdinalIgnoreCase) ||
                    GetStr(props, "layout_mode").Equals("canvas", StringComparison.OrdinalIgnoreCase))
                {
                    return rendered;
                }
                return ActiveDesignerWindow.WrapNodeForPublisher(
                    rendered, type, nodeId, designLabel, isSelected, parentIsFreeform, props);
            }
            // [LANDMARK END: SECTION_DESIGNER_SKIP_ROOT_TABCONTROL_WRAP]

            return rendered;
        }
        finally
        {
            _freeformCanvasParentDepth = savedFreeformDepth;
            if (preDesignRefreshKeys != null)
            {
                foreach (string key in _refreshTargets.Keys.Where(k => !preDesignRefreshKeys.Contains(k)).ToList())
                {
                    _refreshTargets.Remove(key);
                }
            }
            if (nodeEnablesDesign) _designModeDepth = Math.Max(0, _designModeDepth - 1);
            _activeDesignSelectEndpoint = prevSelectEndpoint;
        }
    }

    private static Control ApplyUniversalLayoutBox(Control ctrl, JsonElement props, bool applyCanvasCoords)
    {
        if (props.ValueKind != JsonValueKind.Object)
        {
            return ctrl;
        }

        string hAlign = GetStr(props, "layout_h_align");
        if (!string.IsNullOrWhiteSpace(hAlign))
        {
            ctrl.HorizontalAlignment = hAlign.Trim().ToLowerInvariant() switch
            {
                "left"   => HorizontalAlignment.Left,
                "center" => HorizontalAlignment.Center,
                "centre" => HorizontalAlignment.Center,
                "right"  => HorizontalAlignment.Right,
                _        => HorizontalAlignment.Stretch
            };
        }

        string vAlign = GetStr(props, "layout_v_align");
        if (!string.IsNullOrWhiteSpace(vAlign))
        {
            ctrl.VerticalAlignment = vAlign.Trim().ToLowerInvariant() switch
            {
                "top"    => VerticalAlignment.Top,
                "center" => VerticalAlignment.Center,
                "centre" => VerticalAlignment.Center,
                "bottom" => VerticalAlignment.Bottom,
                _        => VerticalAlignment.Stretch
            };
        }

        int w = GetInt(props, "layout_width", 0);
        if (w > 0)
        {
            ctrl.Width = w;
            if (!applyCanvasCoords && string.IsNullOrWhiteSpace(hAlign))
            {
                 ctrl.HorizontalAlignment = HorizontalAlignment.Left;
            }
        }
        int minW = GetInt(props, "layout_min_width", 0);
        if (minW > 0) ctrl.MinWidth = minW;
        int maxW = GetInt(props, "layout_max_width", 0);
        if (maxW > 0) ctrl.MaxWidth = maxW;

        int h = GetInt(props, "layout_height", 0);
        if (h > 0) ctrl.Height = h;
        int minH = GetInt(props, "layout_min_height", 0);
        if (minH > 0) ctrl.MinHeight = minH;
        int maxH = GetInt(props, "layout_max_height", 0);
        if (maxH > 0) ctrl.MaxHeight = maxH;

        string marginRaw = GetStr(props, "layout_margin");
        if (TryParseThickness(marginRaw, out Thickness parsedMargin))
        {
            ctrl.Margin = parsedMargin;
        }

        string paddingRaw = GetStr(props, "layout_padding");
        if (TryParseThickness(paddingRaw, out Thickness parsedPadding))
        {
            if (ctrl is Border b) b.Padding = parsedPadding;
            else if (ctrl is Decorator dec) dec.Padding = parsedPadding;
            else if (ctrl is TemplatedControl tc) tc.Padding = parsedPadding;
            else
            {
                ctrl = new Border
                {
                    Padding = parsedPadding,
                    HorizontalAlignment = ctrl.HorizontalAlignment,
                    VerticalAlignment = ctrl.VerticalAlignment,
                    Child = ctrl
                };
            }
        }

        if (applyCanvasCoords)
        {
            Canvas.SetLeft(ctrl, Math.Max(0, GetInt(props, "layout_x", 16)));
            Canvas.SetTop(ctrl, Math.Max(0, GetInt(props, "layout_y", 16)));
            ctrl.ZIndex = Math.Clamp(GetInt(props, "layout_z", 1), 1, 400);
        }

        return ctrl;
    }

    private static bool TryParseThickness(string raw, out Thickness thickness)
    {
        thickness = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string[] parts = raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double u) &&
            u is >= -200 and <= 400)
        {
            thickness = new Thickness(u);
            return true;
        }
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double hv) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double vv))
        {
            thickness = new Thickness(hv, vv);
            return true;
        }
        if (parts.Length == 4 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double l) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double t) &&
            double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double r) &&
            double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double b))
        {
            thickness = new Thickness(l, t, r, b);
            return true;
        }
        return false;
    }

    // ==========================================================================
    // [LANDMARK START: SECTION_SAFE_TABITEM_DESIGN_DECORATOR]
    // Detaches hdrCtrl from TabItem BEFORE reparenting into Border so Avalonia 11
    // never throws InvalidOperationException ("already has a visual/logical parent").
    // ==========================================================================
    private void DecorateTabItemForDesignMode(
        TabItem tabItem,
        string nodeId,
        string designLabel,
        bool isSelected,
        string selectEndpoint)
    {
        if (tabItem.Header is Control hdrCtrl)
        {
            // CRITICAL: Clear logical parent on TabItem before assigning hdrCtrl to Border.Child
            tabItem.Header = null;

            var hdrHitBox = new Border
            {
                Background = Brushes.Transparent,
                BorderBrush = isSelected ? Brush.Parse("#d4af37") : Brushes.Transparent,
                BorderThickness = new Thickness(0, 0, 0, isSelected ? 2 : 0),
                Padding = new Thickness(4, 2),
                Child = hdrCtrl
            };
            ToolTip.SetTip(hdrHitBox, $"Switch & edit tab: {designLabel}");

            hdrHitBox.AddHandler(
                InputElement.PointerPressedEvent,
                async (_, e) =>
                {
                    try
                    {
                        if (!isSelected &&
                            e.GetCurrentPoint(hdrHitBox).Properties.IsLeftButtonPressed &&
                            !string.IsNullOrWhiteSpace(selectEndpoint))
                        {
                            await _api.PostJsonAsync(selectEndpoint, new { node_id = nodeId, component_type = "TabPanel" });
                            await RefreshAllComponentsAsync();
                        }
                    }
                    catch (Exception ex)
                    {
                        CtsDiagnostics.Warn("CTS-SDUI-TAB", $"Tab selection sync warning: {ex.Message}");
                    }
                },
                RoutingStrategies.Bubble,
                handledEventsToo: true);

            tabItem.Header = hdrHitBox;
        }
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_SAFE_TABITEM_DESIGN_DECORATOR]
    // ==========================================================================

    // --------------------------------------------------------------------------
    // DYNAMIC SDUI SLOT + STANDALONE PUBLISHER LIVE DESIGNER WINDOW LAUNCHER
    // --------------------------------------------------------------------------
    private void AttachDynamicSduiSlotIfPresent(
        JsonElement props,
        Panel targetContainer,
        Orientation slotOrientation = Orientation.Vertical,
        int slotSpacing = 10)
    {
        string sourceEndpoint = GetStr(props, "source_endpoint");
        if (string.IsNullOrWhiteSpace(sourceEndpoint))
        {
            return;
        }

        string slotId = GetStr(props, "id", Guid.NewGuid().ToString("N"));
        bool silent = GetStr(props, "behaviour") == "api_call_silent";
        bool launchPublisherWindow = GetBool(props, "popout_window", false);

        var dynamicSlot = new StackPanel
        {
            Orientation = slotOrientation,
            Spacing = slotSpacing
        };
        targetContainer.Children.Add(dynamicSlot);

        JsonElement? latestEnvelope = null;

        // [LANDMARK START: SECTION_SAFE_OPEN_PUBLISHER_WINDOW]
        void OpenOrUpdatePublisherWindow(JsonElement envelope)
        {
            try
            {
                string title = GetStr(envelope, "canvas_target_title", "Selected Layout");
                if (!_liveDesignerWindows.TryGetValue(slotId, out SduiLiveDesignerWindow? designerWin))
                {
                    designerWin = new SduiLiveDesignerWindow(
                        _ownerWindow,
                        ResolveMainOwnerWindow(),
                        _api,
                        title,
                        RefreshAllComponentsAsync,
                        () => _liveDesignerWindows.Remove(slotId));

                    _liveDesignerWindows[slotId] = designerWin;
                }

                designerWin.RenderEnvelope(envelope);
                if (!designerWin.IsVisible)
                {
                    designerWin.Show();
                }
            }
            catch (Exception ex)
            {
                CtsDiagnostics.Error("CTS-SDUI-DESIGNER", $"Failed opening Live Designer Window: {ex.Message}");
            }
        }
        // [LANDMARK END: SECTION_SAFE_OPEN_PUBLISHER_WINDOW]

        Border BuildStudioLauncherBanner(string loadedTitle, bool hasDoc)
        {
            var openWinBtn = new Button
            {
                Content = hasDoc
                    ? $"⧉ Focus / Re-Open Live Designer Window ({loadedTitle})"
                    : "1. Click 'Open Layout...' Above to Launch Live Designer Window",
                IsEnabled = hasDoc,
                Background = Brush.Parse(hasDoc ? "#007b5f" : "#334155"),
                Foreground = Brushes.White,
                FontWeight = FontWeight.Bold,
                Padding = new Thickness(16, 10),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            openWinBtn.Click += (_, _) =>
            {
                if (latestEnvelope.HasValue)
                {
                    OpenOrUpdatePublisherWindow(latestEnvelope.Value);
                    if (_liveDesignerWindows.TryGetValue(slotId, out SduiLiveDesignerWindow? w))
                    {
                        w.Activate();
                    }
                }
            };

            return new Border
            {
                Background = Brush.Parse("#0f172a"),
                BorderBrush = Brush.Parse(hasDoc ? "#d4af37" : "#334155"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(20),
                Child = new StackPanel
                {
                    Spacing = 10,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = hasDoc
                                ? $"Editing in Separate Live Window: {loadedTitle}"
                                : "No Layout Currently Loaded",
                            FontSize = 15,
                            FontWeight = FontWeight.Bold,
                            Foreground = Brush.Parse("#d4af37"),
                            TextAlignment = TextAlignment.Center
                        },
                        new TextBlock
                        {
                            Text = "Drag, drop, and resize elements with your mouse directly inside the Live Layout Designer Window. Use the Property Inspector on the right to edit text labels, endpoints, or form/grid schemas.",
                            FontSize = 12,
                            Foreground = Brush.Parse("#94a3b8"),
                            TextAlignment = TextAlignment.Center,
                            TextWrapping = TextWrapping.Wrap
                        },
                        openWinBtn
                    }
                }
            };
        }

        async Task ReloadSlotAsync(string? _)
        {
            GatewayApiResult res = await _api.GetAsync(sourceEndpoint, silent);
            if (!res.IsSuccess || string.IsNullOrWhiteSpace(res.BodyText))
            {
                return;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(res.BodyText);
                JsonElement clonedEnvelope = doc.RootElement.Clone();

                if (launchPublisherWindow)
                {
                    bool hasDoc = GetBool(clonedEnvelope, "has_document", false) ||
                                  (clonedEnvelope.TryGetProperty("layout", out JsonElement lEl) && GetBool(lEl, "design_mode", false));
                    string title = GetStr(clonedEnvelope, "canvas_target_title", "SDUI Layout");

                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        latestEnvelope = clonedEnvelope;
                        dynamicSlot.Children.Clear();
                        dynamicSlot.Children.Add(BuildStudioLauncherBanner(title, hasDoc));

                        if (hasDoc)
                        {
                            OpenOrUpdatePublisherWindow(clonedEnvelope);
                        }
                    });
                    return;
                }

                JsonElement root = clonedEnvelope;
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("layout", out JsonElement innerLayout) &&
                    innerLayout.ValueKind == JsonValueKind.Object)
                {
                    root = innerLayout;
                }

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    dynamicSlot.Children.Clear();
                    if (root.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item in root.EnumerateArray())
                        {
                            dynamicSlot.Children.Add(RenderComponent(item));
                        }
                    }
                    else if (root.ValueKind == JsonValueKind.Object)
                    {
                        dynamicSlot.Children.Add(RenderComponent(root));
                    }
                });
            }
            catch (Exception ex)
            {
                CtsDiagnostics.Warn("CTS-SDUI-SLOT", $"Failed rendering dynamic SDUI slot '{slotId}': {ex.Message}");
            }
        }

        RegisterRefreshTarget(slotId, dynamicSlot, ReloadSlotAsync, refreshWhenDetached: launchPublisherWindow);

        bool initialLoadDone = false;
        dynamicSlot.Loaded += async (_, _) =>
        {
            if (initialLoadDone) return;
            initialLoadDone = true;
            await ReloadSlotAsync(null);
        };
    }

    // --------------------------------------------------------------------------
    // PUBLISHER 2D FREEFORM CANVAS CONTAINER (PRODUCTION + LIVE DESIGNER)
    // Renders children at exact (layout_x, layout_y, layout_width, layout_height)
    // --------------------------------------------------------------------------
    private Control BuildFreeformCanvasContainer(JsonElement node, JsonElement props)
    {
        int minHeight = Math.Clamp(GetInt(props, "canvas_min_height", 820), 240, 6000);
        int minWidth = Math.Clamp(GetInt(props, "canvas_min_width", 1180), 480, 4000);

        var canvas = new Canvas
        {
            MinHeight = minHeight,
            MinWidth = minWidth,
            Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        // Subtle Publisher snap-grid background dots ONLY inside the Live Designer Window
        if (IsInDesignMode && ActiveDesignerWindow is { ShowWireframes: true })
        {
            for (int gx = 0; gx <= 1600; gx += 32)
            {
                canvas.Children.Add(new Line
                {
                    StartPoint = new Point(gx, 0),
                    EndPoint = new Point(gx, minHeight),
                    Stroke = Brush.Parse("#16334155"),
                    StrokeThickness = 1,
                    IsHitTestVisible = false
                });
            }
            for (int gy = 0; gy <= minHeight; gy += 32)
            {
                canvas.Children.Add(new Line
                {
                    StartPoint = new Point(0, gy),
                    EndPoint = new Point(1600, gy),
                    Stroke = Brush.Parse("#16334155"),
                    StrokeThickness = 1,
                    IsHitTestVisible = false
                });
            }
        }

        double maxBottom = minHeight;
        foreach (JsonElement child in EnumerateChildren(node))
        {
            _freeformCanvasParentDepth++;
            Control builtChild;
            try
            {
                builtChild = RenderComponent(child);
            }
            finally
            {
                _freeformCanvasParentDepth = Math.Max(0, _freeformCanvasParentDepth - 1);
            }

            double cy = Canvas.GetTop(builtChild);
            double ch = !double.IsNaN(builtChild.Height) ? builtChild.Height : 120;
            if (!double.IsNaN(cy) && cy + ch + 32 > maxBottom)
            {
                maxBottom = cy + ch + 32;
            }
            canvas.Children.Add(builtChild);
        }

        canvas.MinHeight = maxBottom;
        return canvas;
    }

    // ==========================================================================
    // GROUP 1: LAYOUT & PROPORTIONAL SPATIAL CONTAINERS
    // ==========================================================================
    private Control BuildStackPanel(JsonElement node, JsonElement props)
    {
        if (GetStr(props, "layout_mode").Equals("canvas", StringComparison.OrdinalIgnoreCase))
        {
            return BuildFreeformCanvasContainer(node, props);
        }

        string orientationStr = GetStr(props, "orientation", "vertical");
        Orientation orient = orientationStr.Equals("horizontal", StringComparison.OrdinalIgnoreCase)
            ? Orientation.Horizontal
            : Orientation.Vertical;
        int spacing = GetInt(props, "spacing", 12);

        var stack = new StackPanel
        {
            Orientation = orient,
            Spacing = spacing
        };

        foreach (JsonElement child in EnumerateChildren(node))
        {
            stack.Children.Add(RenderComponent(child));
        }

        AttachDynamicSduiSlotIfPresent(props, stack, orient, spacing);
        return stack;
    }

    private Control BuildGridPanel(JsonElement node, JsonElement props)
    {
        int cols = Math.Clamp(GetInt(props, "columns", 2), 1, 12);
        int gap = Math.Clamp(GetInt(props, "gap", 12), 0, 64);
        double halfGap = gap / 2.0;
        string colWidthsSpec = GetStr(props, "col_widths");

        var grid = new Grid { Margin = new Thickness(-halfGap) };

        string[] colTokens = string.IsNullOrWhiteSpace(colWidthsSpec)
            ? Array.Empty<string>()
            : colWidthsSpec.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        for (int c = 0; c < cols; c++)
        {
            grid.ColumnDefinitions.Add(c < colTokens.Length
                ? ParseGridColumnSpec(colTokens[c])
                : new ColumnDefinition(1, GridUnitType.Star));
        }

        List<JsonElement> children = EnumerateChildren(node).ToList();
        var placements = new List<(Control Cell, int Row, int Col, int RowSpan, int ColSpan)>();
        var occupied = new HashSet<(int R, int C)>();
        int autoRow = 0;
        int autoCol = 0;
        int maxRowIndex = 0;

        foreach (JsonElement child in children)
        {
            JsonElement cProps = child.TryGetProperty("properties", out JsonElement cp) && cp.ValueKind == JsonValueKind.Object
                ? cp
                : default;

            int colSpan = Math.Clamp(GetInt(cProps, "layout_col_span", 1), 1, cols);
            int rowSpan = Math.Clamp(GetInt(cProps, "layout_row_span", 1), 1, 12);
            int explicitCol = GetInt(cProps, "layout_grid_col", -1);
            int explicitRow = GetInt(cProps, "layout_grid_row", -1);

            int targetRow;
            int targetCol;

            if (explicitCol >= 0 && explicitRow >= 0)
            {
                targetCol = Math.Clamp(explicitCol, 0, cols - 1);
                colSpan = Math.Min(colSpan, cols - targetCol);
                targetRow = Math.Max(0, explicitRow);
            }
            else
            {
                while (true)
                {
                    if (autoCol + colSpan > cols)
                    {
                        autoRow++;
                        autoCol = 0;
                    }
                    bool collision = false;
                    for (int dc = 0; dc < colSpan; dc++)
                    {
                        if (occupied.Contains((autoRow, autoCol + dc)))
                        {
                            collision = true;
                            break;
                        }
                    }
                    if (!collision)
                    {
                        targetRow = autoRow;
                        targetCol = autoCol;
                        autoCol += colSpan;
                        if (autoCol >= cols)
                        {
                            autoRow++;
                            autoCol = 0;
                        }
                        break;
                    }
                    autoCol++;
                }
            }

            for (int dr = 0; dr < rowSpan; dr++)
                for (int dc = 0; dc < colSpan; dc++)
                    occupied.Add((targetRow + dr, targetCol + dc));

            maxRowIndex = Math.Max(maxRowIndex, targetRow + rowSpan - 1);
            placements.Add((new Border { Margin = new Thickness(halfGap), Child = RenderComponent(child) },
                targetRow, targetCol, rowSpan, colSpan));
        }

        for (int r = 0; r <= maxRowIndex; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        }

        foreach (var (cell, r, c, rs, cs) in placements)
        {
            Grid.SetRow(cell, r);
            Grid.SetColumn(cell, c);
            if (rs > 1) Grid.SetRowSpan(cell, rs);
            if (cs > 1) Grid.SetColumnSpan(cell, cs);
            grid.Children.Add(cell);
        }

        return grid;
    }

    private static ColumnDefinition ParseGridColumnSpec(string spec)
    {
        string s = spec.Trim().ToLowerInvariant();
        if (s == "auto") return new ColumnDefinition(GridLength.Auto);
        if (s == "*") return new ColumnDefinition(1.0, GridUnitType.Star);
        if (s.EndsWith('*'))
        {
            string factorStr = s[..^1].Trim();
            return double.TryParse(factorStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double star) && star is > 0.05 and <= 20.0
                ? new ColumnDefinition(star, GridUnitType.Star)
                : new ColumnDefinition(1.0, GridUnitType.Star);
        }
        if (s.EndsWith("px", StringComparison.Ordinal)) s = s[..^2].Trim();
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double px) && px is >= 24.0 and <= 3000.0
            ? new ColumnDefinition(px, GridUnitType.Pixel)
            : new ColumnDefinition(1.0, GridUnitType.Star);
    }

    private Control BuildSplitView(JsonElement node, JsonElement props)
    {
        double ratio = Math.Clamp(GetDouble(props, "master_ratio", 0.35), 0.15, 0.85);
        string splitNodeId = GetStr(node, "node_id");

        List<JsonElement> kids = EnumerateChildren(node).ToList();
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition(ratio, GridUnitType.Star));
        grid.ColumnDefinitions.Add(new ColumnDefinition(8, GridUnitType.Pixel));
        grid.ColumnDefinitions.Add(new ColumnDefinition(1.0 - ratio, GridUnitType.Star));

        if (kids.Count >= 1)
        {
            Control left = RenderComponent(kids[0]);
            Grid.SetColumn(left, 0);
            grid.Children.Add(left);
        }

        var splitter = new GridSplitter
        {
             Background = Brush.Parse(IsInDesignMode ? "#06b6d4" : "#334155"),
             ResizeDirection = GridResizeDirection.Columns,
             HorizontalAlignment = HorizontalAlignment.Stretch
        };
        Grid.SetColumn(splitter, 1);
        grid.Children.Add(splitter);

        if (IsInDesignMode && ActiveDesignerWindow != null && !string.IsNullOrEmpty(splitNodeId))
        {
            SduiLiveDesignerWindow capturedDesigner = ActiveDesignerWindow;
            splitter.AddHandler(
                InputElement.PointerReleasedEvent,
                async (_, _) =>
                {
                    double total = grid.Bounds.Width - 8.0;
                    if (total > 80.0)
                    {
                        double newRatio = grid.ColumnDefinitions[0].ActualWidth / total;
                        await capturedDesigner.CommitSplitViewRatioAsync(splitNodeId, newRatio);
                    }
                },
                RoutingStrategies.Bubble,
                handledEventsToo: true);
        }

        if (kids.Count >= 2)
        {
            Control right = RenderComponent(kids[1]);
            Grid.SetColumn(right, 2);
            grid.Children.Add(right);
        }

        return grid;
    }

    private Control BuildCard(JsonElement node, JsonElement props)
    {
        string title = GetStr(props, "title");
        string subtitle = GetStr(props, "subtitle");

        var inner = new StackPanel { Spacing = 10 };
        if (!string.IsNullOrWhiteSpace(title))
        {
            inner.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 16,
                FontWeight = FontWeight.Bold,
                Foreground = Brush.Parse("#d4af37")
            });
        }
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            inner.Children.Add(new TextBlock
            {
                Text = subtitle,
                FontSize = 12,
                Foreground = Brush.Parse("#94a3b8"),
                TextWrapping = TextWrapping.Wrap
            });
        }

        if (GetStr(props, "layout_mode").Equals("canvas", StringComparison.OrdinalIgnoreCase))
        {
            inner.Children.Add(BuildFreeformCanvasContainer(node, props));
        }
        else
        {
            foreach (JsonElement child in EnumerateChildren(node))
            {
                inner.Children.Add(RenderComponent(child));
            }
        }

        AttachDynamicSduiSlotIfPresent(props, inner);

        return new Border
        {
            Background = Brush.Parse("#1e293b"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(18),
            Margin = new Thickness(0, 0, 0, 12),
            Child = inner
        };
    }

    // ==========================================================================
    // [LANDMARK START: SECTION_TEAROFF_MULTIMON_TABS]
    // Drag-to-tear-off & 1-click undock TabControl with saved secondary-monitor restore
    // ==========================================================================
    private Control BuildTabControl(JsonElement node)
    {
        // Only enable multi-monitor auto-restore on workspace tabs (not nested modal tabs)
        bool allowTearOff = _isWorkspaceRootTabPass;
        _isWorkspaceRootTabPass = false;

        var tabs = new TabControl
        {
            Margin = new Thickness(0, 6),
            Foreground = Brushes.White
        };

        if (!allowTearOff)
        {
            Control? activeDesignTab = null;
            foreach (JsonElement child in EnumerateChildren(node))
            {
                Control tabCtrl = RenderComponent(child);
                tabs.Items.Add(tabCtrl);
                if (GetBool(child, "design_active_tab", false) || GetBool(child, "design_selected", false))
                {
                    activeDesignTab = tabCtrl;
                }
            }
            if (activeDesignTab != null)
            {
                tabs.SelectedItem = activeDesignTab;
            }
            else if (tabs.Items.Count > 0)
            {
                tabs.SelectedIndex = 0;
            }
            return tabs;
        }

        var localTabRegs = new List<FloatingTabRegistration>();
        var allUndockedBanner = new Border
        {
            IsVisible = false,
            Background = Brush.Parse("#1e293b"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(28),
            Margin = new Thickness(0, 12)
        };

        var redockAllBtn = new Button
        {
            Content = "↙ Re-Dock All Tabs to Main Window",
            Background = Brush.Parse("#3f5bca"),
            Foreground = Brushes.White,
            FontWeight = FontWeight.Bold,
            Padding = new Thickness(16, 10),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        redockAllBtn.Click += (_, _) =>
        {
            foreach (FloatingTabRegistration reg in localTabRegs)
            {
                reg.FloatingWindow?.Close(); // Manual close re-docks & updates layout store
            }
        };

        allUndockedBanner.Child = new StackPanel
        {
            Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = "All workspace tabs for this module are currently open on external monitors.",
                    FontSize = 15,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = Brush.Parse("#cbd5e1"),
                    TextAlignment = TextAlignment.Center
                },
                redockAllBtn
            }
        };

        void SyncVisibleDockedTabs()
        {
            List<TabItem> visibleItems = localTabRegs
                .Where(r => r.TabItem.IsVisible)
                .Select(r => r.TabItem)
                .ToList();

            if (visibleItems.Count == 0)
            {
                tabs.IsVisible = false;
                allUndockedBanner.IsVisible = true;
            }
            else
            {
                allUndockedBanner.IsVisible = false;
                tabs.IsVisible = true;
                if (tabs.SelectedItem is not TabItem sel || !sel.IsVisible)
                {
                    tabs.SelectedItem = visibleItems[0];
                }
            }
        }

        int idx = 0;
        foreach (JsonElement child in EnumerateChildren(node))
        {
            string childType = GetStr(child, "type");
            if (!childType.Equals("TabPanel", StringComparison.OrdinalIgnoreCase))
            {
                tabs.Items.Add(RenderComponent(child));
                idx++;
                continue;
            }

            JsonElement childProps = child.TryGetProperty("properties", out JsonElement cp) && cp.ValueKind == JsonValueKind.Object
                ? cp
                : default;

            TabItem tabItem = BuildTearOffTabPanel(child, childProps, tabs, idx, SyncVisibleDockedTabs, out FloatingTabRegistration reg);
            localTabRegs.Add(reg);
            _floatingTabs.Add(reg);
            tabs.Items.Add(tabItem);
            idx++;
        }

        var host = new Grid();
        host.Children.Add(tabs);
        host.Children.Add(allUndockedBanner);
        return host;
    }

    private Control BuildTabPanel(JsonElement node, JsonElement props)
    {
        string title = GetStr(props, "title", "Workspace Tab");
        var stack = new StackPanel { Spacing = 12, Margin = new Thickness(4, 12, 4, 12) };

        foreach (JsonElement child in EnumerateChildren(node))
        {
            stack.Children.Add(RenderComponent(child));
        }

        return new TabItem
        {
            Header = new TextBlock
            {
                Text = title,
                FontSize = 14,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brush.Parse("#f8fafc")
            },
            Content = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = stack
            }
        };
    }

    private TabItem BuildTearOffTabPanel(
        JsonElement node,
        JsonElement props,
        TabControl parentTabControl,
        int tabIndex,
        Action refreshVisibilityCallback,
        out FloatingTabRegistration registration)
    {
        string title = GetStr(props, "title", $"Tab {tabIndex + 1}");
        string tabKey = GetStr(props, "id", title);

        var stack = new StackPanel { Spacing = 12, Margin = new Thickness(4, 12, 4, 12) };
        foreach (JsonElement child in EnumerateChildren(node))
        {
            stack.Children.Add(RenderComponent(child));
        }

        var liveScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = stack
        };

        var dockedHost = new Border
        {
            Child = liveScroll
        };

        var titleText = new TextBlock
        {
            Text = title,
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brush.Parse("#f8fafc"),
            VerticalAlignment = VerticalAlignment.Center
        };

        var popoutBtn = new Button
        {
            Content = "⧉",
            FontSize = 11,
            Padding = new Thickness(5, 1),
            Margin = new Thickness(6, 0, 0, 0),
            Background = Brushes.Transparent,
            Foreground = Brush.Parse("#94a3b8"),
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTip.SetTip(popoutBtn, "Pop out tab to separate window (or drag tab header to another monitor)");

        var headerRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = "⠿",
                    FontSize = 12,
                    Foreground = Brush.Parse("#64748b"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 2, 0)
                },
                titleText,
                popoutBtn
            }
        };

        var headerGrip = new Border
        {
            Background = Brushes.Transparent,
            Padding = new Thickness(2, 2),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = headerRow
        };
        ToolTip.SetTip(headerGrip, "Drag tab onto another monitor to undock");

        var tabItem = new TabItem
        {
            Header = headerGrip,
            Content = dockedHost
        };

        var reg = new FloatingTabRegistration
        {
            AppId = _activeAppId,
            AppTitle = _activeAppTitle,
            TabKey = tabKey,
            TabTitle = title,
            TabIndex = tabIndex,
            ParentTabControl = parentTabControl,
            TabItem = tabItem,
            DockedContentHost = dockedHost,
            LiveBodyControl = liveScroll,
            RefreshDockedVisibilityState = refreshVisibilityCallback
        };

        bool suppressDragForButton = false;
        popoutBtn.AddHandler(
            InputElement.PointerPressedEvent,
            (_, _) => suppressDragForButton = true,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);

        popoutBtn.Click += (_, _) =>
        {
            suppressDragForButton = false;
            if (reg.FloatingWindow != null)
            {
                reg.FloatingWindow.Activate();
                return;
            }
            SavedTabWindowPlacement placement = _layoutStore.ComputeTearOffPlacement(
                _ownerWindow, reg.AppId, reg.TabKey, cursorDropScreenPoint: null, reg.TabIndex);
            Dispatcher.UIThread.Post(() =>
            {
                if (reg.FloatingWindow == null)
                {
                    UndockTabIntoFloatingWindow(reg, placement);
                }
            });
        };

        // Cross-monitor drag-to-tear-off state machine
        bool dragArmed = false;
        bool tearOffThresholdCrossed = false;
        Point pressPosInOwner = default;

        headerGrip.AddHandler(
            InputElement.PointerPressedEvent,
            (_, e) =>
            {
                if (suppressDragForButton)
                {
                    suppressDragForButton = false;
                    return;
                }
                if (reg.FloatingWindow != null || !e.GetCurrentPoint(_ownerWindow).Properties.IsLeftButtonPressed)
                {
                    return;
                }

                dragArmed = true;
                tearOffThresholdCrossed = false;
                pressPosInOwner = e.GetPosition(_ownerWindow);
                e.Pointer.Capture(headerGrip);
            },
            RoutingStrategies.Bubble,
            handledEventsToo: true);

        headerGrip.PointerMoved += (_, e) =>
        {
            if (!dragArmed)
            {
                return;
            }

            Point curInOwner = e.GetPosition(_ownerWindow);
            double dy = Math.Abs(curInOwner.Y - pressPosInOwner.Y);
            bool outsideOwner = curInOwner.X < 0 || curInOwner.Y < 0 ||
                                curInOwner.X > _ownerWindow.Bounds.Width ||
                                curInOwner.Y > _ownerWindow.Bounds.Height;

            if (!tearOffThresholdCrossed && (dy >= 28.0 || outsideOwner))
            {
                tearOffThresholdCrossed = true;
                headerGrip.Cursor = new Cursor(StandardCursorType.DragMove);
                headerGrip.Opacity = 0.55;
            }
        };

        headerGrip.PointerReleased += (_, e) =>
        {
            if (!dragArmed)
            {
                return;
            }

            Point releaseInOwner = e.GetPosition(_ownerWindow);
            PixelPoint dropScreenPt = _ownerWindow.PointToScreen(releaseInOwner);
            bool shouldUndock = tearOffThresholdCrossed &&
                                (Math.Abs(releaseInOwner.Y - pressPosInOwner.Y) >= 28.0 ||
                                 releaseInOwner.X < 0 || releaseInOwner.Y < 0 ||
                                 releaseInOwner.X > _ownerWindow.Bounds.Width ||
                                 releaseInOwner.Y > _ownerWindow.Bounds.Height);

            dragArmed = false;
            tearOffThresholdCrossed = false;
            e.Pointer.Capture(null);
            headerGrip.Cursor = new Cursor(StandardCursorType.Hand);
            headerGrip.Opacity = 1.0;

            if (shouldUndock && reg.FloatingWindow == null)
            {
                CtsDiagnostics.Info("CTS-UI-MULTIMON",
                    $"Tearing off tab '{reg.TabTitle}' to screen coordinates ({dropScreenPt.X},{dropScreenPt.Y}).");

                SavedTabWindowPlacement placement = _layoutStore.ComputeTearOffPlacement(
                    _ownerWindow, reg.AppId, reg.TabKey, dropScreenPt, reg.TabIndex);
                Dispatcher.UIThread.Post(() =>
                {
                    if (reg.FloatingWindow == null)
                    {
                        UndockTabIntoFloatingWindow(reg, placement);
                    }
                });
            }
        };

        headerGrip.PointerCaptureLost += (_, _) =>
        {
            dragArmed = false;
            tearOffThresholdCrossed = false;
            headerGrip.Cursor = new Cursor(StandardCursorType.Hand);
            headerGrip.Opacity = 1.0;
        };

        registration = reg;
        return tabItem;
    }

    private void UndockTabIntoFloatingWindow(FloatingTabRegistration reg, SavedTabWindowPlacement placement)
    {
        if (reg.FloatingWindow != null)
        {
            reg.FloatingWindow.Activate();
            return;
        }

        CtsDiagnostics.Trace("CTS-UI-MULTIMON",
            $"Undocking tab '{reg.TabTitle}' ({reg.AppId}::{reg.TabKey}) to X:{placement.X} Y:{placement.Y} ({(int)placement.Width}x{(int)placement.Height})...");

        // 1. Detach live content from TabItem BEFORE attaching to floating window
        reg.DockedContentHost.Child = null;
        reg.TabItem.IsVisible = false;
        reg.RefreshDockedVisibilityState();

        try
        {
            Action<KeyEventArgs>? keyForwarder = _ownerWindow is MainWindow mw
                ? ke => mw.OnWindowKeyDown(reg.FloatingWindow, ke)
                : null;

            var floatWin = new SduiFloatingTabWindow(
                _ownerWindow,
                _layoutStore,
                reg.AppId,
                reg.AppTitle,
                reg.TabKey,
                reg.TabTitle,
                placement,
                reg.LiveBodyControl,
                detachedControl =>
                {
                    reg.FloatingWindow = null;
                    reg.DockedContentHost.Child = detachedControl ?? reg.LiveBodyControl;
                    reg.TabItem.IsVisible = true;
                    reg.RefreshDockedVisibilityState();
                    reg.ParentTabControl.SelectedItem = reg.TabItem;
                    CtsDiagnostics.Info("CTS-UI-MULTIMON", $"Re-docked tab '{reg.TabTitle}' into MainWindow.");
                },
                keyForwarder);

            reg.FloatingWindow = floatWin;
            floatWin.Show();
        }
        catch (Exception ex)
        {
            CtsDiagnostics.Error("CTS-UI-MULTIMON", $"Failed opening floating tab window '{reg.TabTitle}': {ex}");
            reg.FloatingWindow = null;
            reg.DockedContentHost.Child = reg.LiveBodyControl;
            reg.TabItem.IsVisible = true;
            reg.RefreshDockedVisibilityState();
            reg.ParentTabControl.SelectedItem = reg.TabItem;
        }
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_TEAROFF_MULTIMON_TABS]
    // ==========================================================================

    private Control BuildAccordion(JsonElement node)
    {
        var stack = new StackPanel { Spacing = 8 };
        foreach (JsonElement sec in EnumerateChildren(node))
        {
            stack.Children.Add(RenderComponent(sec));
        }
        return stack;
    }

    private Control BuildAccordionSection(JsonElement node, JsonElement props)
    {
        string header = GetStr(props, "header", "Details");
        bool expanded = GetBool(props, "expanded", false);

        var body = new StackPanel { Spacing = 10 };
        foreach (JsonElement ch in EnumerateChildren(node))
        {
            body.Children.Add(RenderComponent(ch));
        }

        return new Expander
        {
            Header = header,
            IsExpanded = expanded,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = Brush.Parse("#1e293b"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12),
            Content = body
        };
    }

    // ==========================================================================
    // GROUP 2: DATA DISPLAY & TELEMETRY PRIMITIVES
    // ==========================================================================
    private static Control BuildTextBlock(JsonElement props)
    {
        string text = GetStr(props, "text");
        string variant = GetStr(props, "variant", "body");

        var tb = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#f8fafc")
        };

        switch (variant)
        {
            case "h1":
                tb.FontSize = 24;
                tb.FontWeight = FontWeight.Bold;
                tb.Foreground = Brush.Parse("#d4af37");
                break;
            case "h2":
                tb.FontSize = 19;
                tb.FontWeight = FontWeight.Bold;
                break;
            case "h3":
                tb.FontSize = 15;
                tb.FontWeight = FontWeight.SemiBold;
                break;
            case "caption":
                tb.FontSize = 12;
                tb.Foreground = Brush.Parse("#94a3b8");
                break;
            case "mono":
                tb.FontSize = 13;
                tb.FontFamily = new FontFamily("Consolas, Monospace");
                tb.Foreground = Brush.Parse("#10b981");
                break;
            default:
                tb.FontSize = 14;
                break;
        }
        return tb;
    }

    private static Control BuildAlertBanner(JsonElement props)
    {
        string severity = GetStr(props, "severity", "info");
        string title = GetStr(props, "title", "System Notice");
        string message = GetStr(props, "message");

        string accent = severity switch
        {
            "success" => "#10b981",
            "warning" => "#f59e0b",
            "danger"  => "#ef4444",
            _         => "#3b82f6"
        };

        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontWeight = FontWeight.Bold,
            FontSize = 14,
            Foreground = Brush.Parse(accent)
        });
        stack.Children.Add(new TextBlock
        {
            Text = message,
            FontSize = 13,
            Foreground = Brush.Parse("#cbd5e1"),
            TextWrapping = TextWrapping.Wrap
        });

        return new Border
        {
            Background = Brush.Parse("#172033"),
            BorderBrush = Brush.Parse(accent),
            BorderThickness = new Thickness(4, 1, 1, 1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 12),
            Margin = new Thickness(0, 0, 0, 10),
            Child = stack
        };
    }

    private Control BuildStatCard(JsonElement props)
    {
        string id = GetStr(props, "id", Guid.NewGuid().ToString("N"));
        string label = GetStr(props, "label", "Metric");
        string action = GetStr(props, "action");
        string valKey = GetStr(props, "value_key", "value");
        string trendKey = GetStr(props, "trend_key");
        bool silent = GetStr(props, "behaviour") == "api_call_silent" || IsInDesignMode;
        bool inDesignCanvas = IsInDesignMode;

        var valText = new TextBlock
        {
            Text = "—",
            FontSize = 26,
            FontWeight = FontWeight.Black,
            Foreground = Brush.Parse("#f8fafc")
        };
        var trendText = new TextBlock
        {
            FontSize = 12,
            Foreground = Brush.Parse("#10b981"),
            IsVisible = false
        };

        async Task LoadStatAsync(string? _)
        {
            if (string.IsNullOrWhiteSpace(action)) return;
            GatewayApiResult res = await _api.GetAsync(action, silent);
            if (!res.IsSuccess) return;

            try
            {
                using JsonDocument doc = JsonDocument.Parse(res.BodyText);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    string v = doc.RootElement.TryGetProperty(valKey, out JsonElement vp) ? FormatJsonScalar(vp, "text") : "—";
                    string tr = (!string.IsNullOrEmpty(trendKey) && doc.RootElement.TryGetProperty(trendKey, out JsonElement tp))
                        ? FormatJsonScalar(tp, "text")
                        : string.Empty;

                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        valText.Text = v;
                        trendText.Text = tr;
                        trendText.IsVisible = !string.IsNullOrEmpty(tr);
                    });
                }
            }
            catch { }
        }

        if (!inDesignCanvas)
        {
            RegisterRefreshTarget(id, valText, LoadStatAsync);
        }

        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(new TextBlock
        {
            Text = label.ToUpperInvariant(),
            FontSize = 11,
            FontWeight = FontWeight.Bold,
            Foreground = Brush.Parse("#94a3b8")
        });
        stack.Children.Add(valText);
        stack.Children.Add(trendText);

        var border = new Border
        {
            Background = Brush.Parse("#1e293b"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16),
            Child = stack
        };
        border.Loaded += async (_, _) => await LoadStatAsync(null);
        return border;
    }

    private static DataGridLength ParseDataGridColumnWidth(string widthSpec)
    {
        if (string.IsNullOrWhiteSpace(widthSpec)) return DataGridLength.Auto;
        string s = widthSpec.Trim().ToLowerInvariant();
        if (s is "auto" or "*") return new DataGridLength(1.0, DataGridLengthUnitType.Star);
        if (s == "fit") return DataGridLength.Auto;
        if (s.EndsWith('*'))
        {
            string starPart = s[..^1].Trim();
            return double.TryParse(starPart, NumberStyles.Float, CultureInfo.InvariantCulture, out double star) && star is > 0.05 and <= 20.0
                ? new DataGridLength(star, DataGridLengthUnitType.Star)
                : new DataGridLength(1.0, DataGridLengthUnitType.Star);
        }
        if (s.EndsWith("px", StringComparison.Ordinal)) s = s[..^2].Trim();
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double px) && px is >= 32.0 and <= 2400.0
            ? new DataGridLength(px, DataGridLengthUnitType.Pixel)
            : DataGridLength.Auto;
    }

    private Control BuildDataGrid(JsonElement props)
    {
        string gridId = GetStr(props, "id", Guid.NewGuid().ToString("N"));
        string actionUrl = GetStr(props, "action");
        string rowKey = GetStr(props, "row_key", "id");
        bool inDesignCanvas = IsInDesignMode;
        bool silent = GetStr(props, "behaviour") == "api_call_silent" || inDesignCanvas;
        bool searchable = GetBool(props, "searchable", true);

        int explicitH = GetInt(props, "layout_height", 0);
        int customMinH = GetInt(props, "layout_min_height", explicitH > 0 ? 80 : 240);
        int customMaxH = GetInt(props, "layout_max_height", explicitH > 0 ? 4000 : 540);

        var wrapper = new DockPanel { LastChildFill = true };

        var toolbar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*, Auto"),
            Margin = new Thickness(0, 0, 0, 8)
        };
        var filterBox = new TextBox
        {
            PlaceholderText = "Filter rows...",
            IsVisible = searchable,
            MaxWidth = 340,
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = Brush.Parse("#0f172a"),
            BorderBrush = Brush.Parse("#334155"),
            Foreground = Brushes.White
        };
        var refreshBtn = new Button
        {
            Content = "Refresh",
            Background = Brush.Parse("#334155"),
            Foreground = Brushes.White,
            Padding = new Thickness(12, 6)
        };
        Grid.SetColumn(filterBox, 0);
        Grid.SetColumn(refreshBtn, 1);
        toolbar.Children.Add(filterBox);
        toolbar.Children.Add(refreshBtn);
        DockPanel.SetDock(toolbar, Dock.Top);
        wrapper.Children.Add(toolbar);

        var grid = new DataGrid
        {
            AutoGenerateColumns = false,
            IsReadOnly = true,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            MinHeight = Math.Max(80, customMinH),
            MaxHeight = Math.Max(140, customMaxH),
            Background = Brush.Parse("#1e293b"),
            Foreground = Brushes.White,
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(1),
            GridLinesVisibility = DataGridGridLinesVisibility.Horizontal
        };

        var colDefs = new List<(string Key, string Header, string Format, string WidthSpec)>();
        if (props.ValueKind == JsonValueKind.Object &&
            props.TryGetProperty("columns", out JsonElement cols) &&
            cols.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement col in cols.EnumerateArray())
            {
                if (col.ValueKind == JsonValueKind.String)
                {
                    string h = col.GetString() ?? "Column";
                    colDefs.Add((h, h, "text", "fit"));
                }
                else if (col.ValueKind == JsonValueKind.Object)
                {
                    string k = GetStr(col, "key", "id");
                    string h = GetStr(col, "header", k);
                    string fmt = GetStr(col, "format", "text");
                    string wSpec = GetStr(col, "width", "fit");
                    colDefs.Add((k, h, fmt, wSpec));
                }
            }
        }

        foreach (var (key, header, _, widthSpec) in colDefs)
     {
         DataGridLength colLen = ParseDataGridColumnWidth(widthSpec);
         grid.Columns.Add(new DataGridTextColumn
         {
             Header = header,
             Width = colLen,
             MinWidth = colLen.IsStar ? 110 : 52,
             Binding = new Binding($"[{key}]")
         });
     }

        var rowActions = new List<JsonElement>();
        if (props.ValueKind == JsonValueKind.Object &&
            props.TryGetProperty("row_actions", out JsonElement acts) &&
            acts.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement a in acts.EnumerateArray()) rowActions.Add(a.Clone());
        }

        bool isIamUserGrid = gridId.Equals("iam_users_grid", StringComparison.OrdinalIgnoreCase);

        if (rowActions.Count > 0 || isIamUserGrid)
        {
            grid.Columns.Add(new DataGridTemplateColumn
            {
                Header = "Actions",
                Width = DataGridLength.Auto,
                CellTemplate = new FuncDataTemplate<Dictionary<string, string>>((row, _) =>
                {
                    if (row == null) return new Panel();
                    var btnBar = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 6,
                        Margin = new Thickness(6, 2)
                    };

                    // [LANDMARK START: SECTION_DATAGRID_ROW_ACTION_DISPATCH]
                    bool canInspectOperators =
                        _api.CurrentRole.Equals("Administrator", StringComparison.OrdinalIgnoreCase) ||
                        _api.CurrentRole.Equals("TenantAdmin", StringComparison.OrdinalIgnoreCase);

                    if (isIamUserGrid && canInspectOperators)
                    {
                        var inspectBtn = new Button
                        {
                            Content = "Inspect / RBAC",
                            Background = Brush.Parse("#3f5bca"),
                            Foreground = Brushes.White,
                            FontSize = 12,
                            Padding = new Thickness(8, 4)
                        };
                        if (!inDesignCanvas)
                        {
                            inspectBtn.Click += async (_, _) => await OpenOperatorInspectorModalAsync(row, ResolveHostWindow(inspectBtn));
                        }
                        btnBar.Children.Add(inspectBtn);
                    }

                    // [LANDMARK START: SECTION_DATAGRID_ROW_ACTION_MODAL_AND_DISPATCH]
                    foreach (JsonElement act in rowActions)
                    {
                        string lbl = GetStr(act, "label", "Action");
                        string tmpl = GetStr(act, "action");
                        string method = GetStr(act, "method", "POST");
                        string style = GetStr(act, "styleClass", "secondary");
                        bool confirm = GetBool(act, "requires_confirm", false);
                        bool hasRowModal = act.TryGetProperty("form", out JsonElement rowForm) &&
                                           rowForm.ValueKind == JsonValueKind.Object;
                        JsonElement clonedAct = hasRowModal ? act.Clone() : default;

                        var actBtn = new Button
                        {
                            Content = lbl,
                            Background = ResolveButtonBrush(style),
                            Foreground = Brushes.White,
                            FontSize = 12,
                            Padding = new Thickness(8, 4)
                        };

                        if (!inDesignCanvas)
                        {
                            actBtn.Click += async (_, _) =>
                            {
                                Window hostWin = ResolveHostWindow(actBtn);
                                if (hasRowModal)
                                {
                                    await OpenInterpolatedRowFormModalAsync(clonedAct, row, rowKey, hostWin);
                                    return;
                                }

                                string resolvedUrl = InterpolateRowTemplate(tmpl, row, rowKey);
                                if (confirm)
                                {
                                    bool ok = await ShowConfirmDialogAsync(lbl, $"Confirm '{lbl}' on selected record?", hostWin);
                                    if (!ok) return;
                                }
                                await _api.SendRawJsonAsync(method, resolvedUrl, "{}");
                                await RefreshAllComponentsAsync();
                            };
                        }
                        btnBar.Children.Add(actBtn);
                    }
                    // [LANDMARK END: SECTION_DATAGRID_ROW_ACTION_MODAL_AND_DISPATCH]
                    // [LANDMARK END: SECTION_DATAGRID_ROW_ACTION_DISPATCH]

                    return btnBar;
                })
            });
        }

        List<Dictionary<string, string>> allRows = new();

        void ApplyFilter(string? filterQuery)
        {
            string q = (filterQuery ?? filterBox.Text ?? string.Empty).Trim();
            grid.ItemsSource = string.IsNullOrEmpty(q)
                ? allRows.ToList()
                : allRows.Where(r => r.Values.Any(v => v.Contains(q, StringComparison.OrdinalIgnoreCase))).ToList();
        }

        async Task FetchGridDataAsync(string? externalFilter)
        {
            if (string.IsNullOrWhiteSpace(actionUrl)) return;
            GatewayApiResult res = await _api.GetAsync(actionUrl, silent);
            if (!res.IsSuccess) return;

            var parsedRows = new List<Dictionary<string, string>>();
            try
            {
                using JsonDocument doc = JsonDocument.Parse(res.BodyText);
                JsonElement arr = doc.RootElement;
                if (arr.ValueKind == JsonValueKind.Object && arr.TryGetProperty("rows", out JsonElement innerRows))
                {
                    arr = innerRows;
                }

                if (arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in arr.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                        foreach (JsonProperty jp in item.EnumerateObject())
                        {
                            dict[jp.Name] = FormatJsonScalar(jp.Value, "text");
                        }

                        foreach (var (colKey, _, fmt, _) in colDefs)
                        {
                            string snake = colKey.ToLowerInvariant().Replace(' ', '_');
                            if (item.TryGetProperty(colKey, out JsonElement exactVal))
                                dict[colKey] = FormatJsonScalar(exactVal, fmt);
                            else if (item.TryGetProperty(snake, out JsonElement snakeVal))
                                dict[colKey] = FormatJsonScalar(snakeVal, fmt);
                            else if (!dict.ContainsKey(colKey))
                                dict[colKey] = string.Empty;
                        }

                        parsedRows.Add(dict);
                    }
                }
            }
            catch (Exception ex)
            {
                CtsDiagnostics.Warn("CTS-SDUI-GRID", $"Failed parsing DataGrid '{gridId}' JSON: {ex.Message}");
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                allRows = parsedRows;
                if (externalFilter != null) filterBox.Text = externalFilter;
                ApplyFilter(externalFilter);
            });
        }

        if (!inDesignCanvas)
        {
            filterBox.TextChanged += (_, _) => ApplyFilter(filterBox.Text);
            refreshBtn.Click += async (_, _) => await FetchGridDataAsync(null);
            RegisterRefreshTarget(gridId, grid, FetchGridDataAsync);
        }

        JsonElement? defaultClickAction = rowActions
            .Cast<JsonElement?>()
            .FirstOrDefault(a => a.HasValue && GetBool(a.Value, "is_default_row_click", false));

        if (!inDesignCanvas && defaultClickAction.HasValue)
        {
            JsonElement capturedDefaultAct = defaultClickAction.Value.Clone();
            grid.DoubleTapped += async (_, _) =>
            {
                if (grid.SelectedItem is Dictionary<string, string> selRow &&
                    capturedDefaultAct.TryGetProperty("form", out _))
                {
                    await OpenInterpolatedRowFormModalAsync(capturedDefaultAct, selRow, rowKey, ResolveHostWindow(grid));
                }
            };
        }

        grid.Loaded += async (_, _) => await FetchGridDataAsync(null);
        wrapper.Children.Add(grid);
        return wrapper;
    }

    private Control BuildKeyValueList(JsonElement props)
    {
        string id = GetStr(props, "id", Guid.NewGuid().ToString("N"));
        string action = GetStr(props, "action");
        bool silent = GetStr(props, "behaviour") == "api_call_silent";

        var fieldSpecs = new List<(string Key, string Label)>();
        if (props.ValueKind == JsonValueKind.Object &&
            props.TryGetProperty("fields", out JsonElement fArr) &&
            fArr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement f in fArr.EnumerateArray())
            {
                string k = GetStr(f, "key");
                string l = GetStr(f, "label", k);
                if (!string.IsNullOrEmpty(k)) fieldSpecs.Add((k, l));
            }
        }

        var rowsStack = new StackPanel { Spacing = 8 };

        async Task LoadKvAsync(string? _)
        {
            if (string.IsNullOrWhiteSpace(action)) return;
            GatewayApiResult res = await _api.GetAsync(action, silent);
            if (!res.IsSuccess) return;

            try
            {
                using JsonDocument doc = JsonDocument.Parse(res.BodyText);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return;

                var entries = new List<(string Label, string Val)>();
                if (fieldSpecs.Count > 0)
                {
                    foreach (var (k, lbl) in fieldSpecs)
                    {
                        string v = doc.RootElement.TryGetProperty(k, out JsonElement vp) ? FormatJsonScalar(vp, "text") : "—";
                        entries.Add((lbl, v));
                    }
                }
                else
                {
                    foreach (JsonProperty jp in doc.RootElement.EnumerateObject())
                    {
                        entries.Add((jp.Name, FormatJsonScalar(jp.Value, "text")));
                    }
                }

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    rowsStack.Children.Clear();
                    foreach (var (lbl, v) in entries)
                    {
                        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("180, *") };
                        g.Children.Add(new TextBlock { Text = lbl, Foreground = Brush.Parse("#94a3b8"), FontWeight = FontWeight.SemiBold });
                        var valTb = new TextBlock { Text = v, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap };
                        Grid.SetColumn(valTb, 1);
                        g.Children.Add(valTb);
                        rowsStack.Children.Add(g);
                    }
                });
            }
            catch { }
        }

        RegisterRefreshTarget(id, rowsStack, LoadKvAsync);
        var card = new Border
        {
            Background = Brush.Parse("#1e293b"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16),
            Child = rowsStack
        };
        card.Loaded += async (_, _) => await LoadKvAsync(null);
        return card;
    }

    private Control BuildTreeView(JsonElement props)
    {
        string id = GetStr(props, "id", Guid.NewGuid().ToString("N"));
        string action = GetStr(props, "action");
        string selectAction = GetStr(props, "select_action");
        bool silent = GetStr(props, "behaviour") == "api_call_silent";
        bool inDesignCanvas = IsInDesignMode;

        var tree = new TreeView
        {
            MinHeight = 220,
            Background = Brush.Parse("#1e293b"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10)
        };

        if (inDesignCanvas)
        {
            tree.Items.Add(new TreeViewItem { Header = $"TreeView ({action})", Foreground = Brush.Parse("#94a3b8") });
            return tree;
        }

        bool suppressSelectionCallback = false;
        TreeViewItem? selectedTargetItem = null;

        TreeViewItem BuildTreeNode(JsonElement el)
        {
            string nodeId = GetStr(el, "id");
            string label = GetStr(el, "label", GetStr(el, "name", nodeId));
            bool isNodeSelected = GetBool(el, "selected", false);

            var item = new TreeViewItem
            {
                Header = label,
                Tag = nodeId,
                Foreground = isNodeSelected ? Brush.Parse("#d4af37") : Brushes.White,
                FontWeight = isNodeSelected ? FontWeight.Bold : FontWeight.Normal,
                IsExpanded = true
            };
            if (isNodeSelected)
            {
                selectedTargetItem = item;
            }
            if (el.TryGetProperty("children", out JsonElement kids) && kids.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement k in kids.EnumerateArray())
                {
                    item.Items.Add(BuildTreeNode(k));
                }
            }
            return item;
        }

        tree.SelectionChanged += async (_, _) =>
        {
            if (suppressSelectionCallback)
            {
                return;
            }
            if (!string.IsNullOrWhiteSpace(selectAction) && tree.SelectedItem is TreeViewItem tvi && tvi.Tag is string nid)
            {
                string target = selectAction.Replace("{id}", Uri.EscapeDataString(nid), StringComparison.OrdinalIgnoreCase);
                await _api.GetAsync(target, false);
                await RefreshAllComponentsAsync();
            }
        };

        async Task LoadTreeAsync(string? _)
        {
            if (string.IsNullOrWhiteSpace(action)) return;
            GatewayApiResult res = await _api.GetAsync(action, silent);
            if (!res.IsSuccess) return;

            try
            {
                using JsonDocument doc = JsonDocument.Parse(res.BodyText);
                selectedTargetItem = null;
                var nodes = new List<TreeViewItem>();
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement n in doc.RootElement.EnumerateArray()) nodes.Add(BuildTreeNode(n));
                }
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    suppressSelectionCallback = true;
                    try
                    {
                        tree.Items.Clear();
                        foreach (TreeViewItem n in nodes) tree.Items.Add(n);
                        if (selectedTargetItem != null)
                        {
                            tree.SelectedItem = selectedTargetItem;
                        }
                    }
                    finally
                    {
                        suppressSelectionCallback = false;
                    }
                });
            }
            catch { }
        }

        RegisterRefreshTarget(id, tree, LoadTreeAsync);
        tree.Loaded += async (_, _) => await LoadTreeAsync(null);
        return tree;
    }

    private Control BuildTimelineFeed(JsonElement props)
    {
        string id = GetStr(props, "id", Guid.NewGuid().ToString("N"));
        string action = GetStr(props, "action");
        int maxItems = Math.Clamp(GetInt(props, "max_items", 50), 1, 500);
        bool silent = GetStr(props, "behaviour") == "api_call_silent";

        var listStack = new StackPanel { Spacing = 8 };

        async Task LoadFeedAsync(string? filter)
        {
            if (string.IsNullOrWhiteSpace(action)) return;
            GatewayApiResult res = await _api.GetAsync(action, silent);
            if (!res.IsSuccess) return;

            try
            {
                using JsonDocument doc = JsonDocument.Parse(res.BodyText);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) return;

                var cards = new List<Control>();
                int count = 0;
                foreach (JsonElement item in doc.RootElement.EnumerateArray())
                {
                    if (count >= maxItems) break;
                    string rawText = item.ToString();
                    if (!string.IsNullOrWhiteSpace(filter) &&
                        !rawText.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string ts = GetStr(item, "event_time", GetStr(item, "timestamp", ""));
                    string cat = GetStr(item, "event_category", GetStr(item, "title", "EVENT"));
                    string detail = GetStr(item, "detail", GetStr(item, "message", rawText));

                    var row = new StackPanel { Spacing = 3 };
                    row.Children.Add(new TextBlock
                    {
                        Text = string.IsNullOrEmpty(ts) ? cat : $"{ts}  •  {cat}",
                        FontSize = 11,
                        FontFamily = new FontFamily("Consolas, Monospace"),
                        Foreground = Brush.Parse("#d4af37")
                    });
                    row.Children.Add(new TextBlock
                    {
                        Text = detail,
                        FontSize = 13,
                        Foreground = Brushes.White,
                        TextWrapping = TextWrapping.Wrap
                    });

                    cards.Add(new Border
                    {
                        Background = Brush.Parse("#0f172a"),
                        BorderBrush = Brush.Parse("#334155"),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(6),
                        Padding = new Thickness(12, 8),
                        Child = row
                    });
                    count++;
                }

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    listStack.Children.Clear();
                    foreach (Control c in cards) listStack.Children.Add(c);
                });
            }
            catch { }
        }

        RegisterRefreshTarget(id, listStack, LoadFeedAsync);
        var scroll = new ScrollViewer
        {
            MaxHeight = 420,
            Content = listStack
        };
        scroll.Loaded += async (_, _) => await LoadFeedAsync(null);
        return scroll;
    }

    private Control BuildChartWidget(JsonElement props)
    {
        string id = GetStr(props, "id", Guid.NewGuid().ToString("N"));
        string chartType = GetStr(props, "chart_type", "bar");
        string title = GetStr(props, "title", "Analytics");
        string action = GetStr(props, "action");
        string xKey = GetStr(props, "x_key", "label");
        bool silent = GetStr(props, "behaviour") == "api_call_silent";

        var yKeys = new List<string>();
        if (props.ValueKind == JsonValueKind.Object &&
            props.TryGetProperty("y_keys", out JsonElement yArr) &&
            yArr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement y in yArr.EnumerateArray())
            {
                string? yk = y.GetString();
                if (!string.IsNullOrEmpty(yk)) yKeys.Add(yk);
            }
        }
        if (yKeys.Count == 0) yKeys.Add("value");

        var chartArea = new StackPanel { Spacing = 8, MinHeight = 180 };

        async Task LoadChartAsync(string? _)
        {
            if (string.IsNullOrWhiteSpace(action)) return;
            GatewayApiResult res = await _api.GetAsync(action, silent);
            if (!res.IsSuccess) return;

            try
            {
                using JsonDocument doc = JsonDocument.Parse(res.BodyText);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) return;

                var points = new List<(string Label, double Value)>();
                string primaryY = yKeys[0];
                foreach (JsonElement el in doc.RootElement.EnumerateArray())
                {
                    string lbl = GetStr(el, xKey, "•");
                    double val = GetDouble(el, primaryY, 0.0);
                    points.Add((lbl, val));
                }

                double maxVal = points.Count > 0 ? Math.Max(1.0, points.Max(p => Math.Abs(p.Value))) : 1.0;

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    chartArea.Children.Clear();
                    if (chartType.Equals("line", StringComparison.OrdinalIgnoreCase) && points.Count > 1)
                    {
                        var canvas = new Canvas { Height = 160, Width = 480, HorizontalAlignment = HorizontalAlignment.Left };
                        var poly = new Avalonia.Controls.Shapes.Polyline
                        {
                            Stroke = Brush.Parse("#3b82f6"),
                            StrokeThickness = 2.5
                        };
                        var pts = new Points();
                        for (int i = 0; i < points.Count; i++)
                        {
                            double px = (460.0 * i) / (points.Count - 1);
                            double py = 145.0 - (Math.Clamp(points[i].Value / maxVal, 0.0, 1.0) * 130.0);
                            pts.Add(new Point(px, py));
                        }
                        poly.Points = pts;
                        canvas.Children.Add(poly);
                        chartArea.Children.Add(canvas);
                    }
                    else
                    {
                        // Proportional vector bar / distribution visualiser
                        foreach (var (lbl, val) in points)
                        {
                            double pct = Math.Clamp(Math.Abs(val) / maxVal, 0.02, 1.0);
                            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("130, *, 90"), Margin = new Thickness(0, 2) };
                            row.Children.Add(new TextBlock { Text = lbl, FontSize = 12, Foreground = Brush.Parse("#cbd5e1") });
                            var bar = new ProgressBar
                            {
                                Minimum = 0,
                                Maximum = 1,
                                Value = pct,
                                Height = 14,
                                Foreground = chartType == "doughnut" ? Brush.Parse("#d4af37") : Brush.Parse("#007b5f"),
                                Margin = new Thickness(8, 0)
                            };
                            Grid.SetColumn(bar, 1);
                            var valTb = new TextBlock
                            {
                                Text = val.ToString("N2", CultureInfo.InvariantCulture),
                                FontSize = 12,
                                FontFamily = new FontFamily("Consolas, Monospace"),
                                Foreground = Brushes.White,
                                HorizontalAlignment = HorizontalAlignment.Right
                            };
                            Grid.SetColumn(valTb, 2);
                            row.Children.Add(bar);
                            row.Children.Add(valTb);
                            chartArea.Children.Add(row);
                        }
                    }
                });
            }
            catch { }
        }

        RegisterRefreshTarget(id, chartArea, LoadChartAsync);
        var container = new StackPanel { Spacing = 10 };
        container.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.Bold, FontSize = 15, Foreground = Brush.Parse("#d4af37") });
        container.Children.Add(chartArea);

        var border = new Border
        {
            Background = Brush.Parse("#1e293b"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16),
            Child = container
        };
        border.Loaded += async (_, _) => await LoadChartAsync(null);
        return border;
    }

    // ==========================================================================
    // GROUP 3: INPUTS, 14-TYPE ACTION FORM & ACTION TRIGGERS
    // ==========================================================================
    private Control BuildActionForm(JsonElement props, Window? parentModal)
    {
        string title = GetStr(props, "title");
        string targetUrl = GetStr(props, "target");
        string httpMethod = GetStr(props, "method", "POST");
        string submitText = GetStr(props, "submit_text", "Submit");

        var formStack = new StackPanel { Spacing = 10 };
        if (!string.IsNullOrWhiteSpace(title))
        {
            formStack.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 16,
                FontWeight = FontWeight.Bold,
                Foreground = Brush.Parse("#d4af37"),
                Margin = new Thickness(0, 0, 0, 4)
            });
        }

        var extractors = new List<(string Name, string Type, bool Required, Func<object?> Getter)>();

        if (props.ValueKind == JsonValueKind.Object &&
            props.TryGetProperty("fields", out JsonElement fields) &&
            fields.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement field in fields.EnumerateArray())
            {
                string name = GetStr(field, "name");
                if (string.IsNullOrEmpty(name)) continue;

                string label = GetStr(field, "label", name);
                string fieldType = GetStr(field, "type", "text").ToLowerInvariant();
                string placeholder = GetStr(field, "placeholder");
                bool required = GetBool(field, "required", true);
                string defaultVal = GetStr(field, "default_value", GetStr(field, "value"));

                if (fieldType is not ("checkbox" or "toggle"))
                {
                    formStack.Children.Add(new TextBlock
                    {
                        Text = required ? $"{label} *" : label,
                        FontSize = 12,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = Brush.Parse("#94a3b8")
                    });
                }

                switch (fieldType)
                {
                    case "date":
                    {
                        var dp = new CalendarDatePicker
                        {
                            PlaceholderText = placeholder,
                            SelectedDateFormat = CalendarDatePickerFormat.Custom,
                            CustomDateFormatString = "yyyy-MM-dd",
                            HorizontalAlignment = HorizontalAlignment.Stretch
                        };
                        if (DateTime.TryParse(defaultVal, out DateTime dt)) dp.SelectedDate = dt;
                        formStack.Children.Add(dp);
                        extractors.Add((name, fieldType, required, () => dp.SelectedDate?.ToString("yyyy-MM-dd") ?? string.Empty));
                        break;
                    }
                    case "select":
                    case "dropdown":
                    {
                        var cb = new ComboBox
                        {
                            PlaceholderText = placeholder,
                            HorizontalAlignment = HorizontalAlignment.Stretch
                        };
                        var items = new List<ComboBoxItem>();
                        if (field.TryGetProperty("options", out JsonElement opts) && opts.ValueKind == JsonValueKind.Array)
                        {
                            foreach (JsonElement o in opts.EnumerateArray())
                            {
                                if (o.ValueKind == JsonValueKind.String)
                                {
                                    string s = o.GetString() ?? string.Empty;
                                    items.Add(new ComboBoxItem { Content = s, Tag = s });
                                }
                                else if (o.ValueKind == JsonValueKind.Object)
                                {
                                    string val = GetStr(o, "value");
                                    string lbl = GetStr(o, "label", val);
                                    items.Add(new ComboBoxItem { Content = lbl, Tag = val });
                                }
                            }
                        }
                        cb.ItemsSource = items;
                        SelectMatchingComboItem(cb, items, defaultVal);

                        string dynEndpoint = GetStr(field, "options_endpoint");
                        if (!string.IsNullOrEmpty(dynEndpoint))
                        {
                            cb.Loaded += async (_, _) =>
                            {
                                GatewayApiResult r = await _api.GetAsync(dynEndpoint, true);
                                if (!r.IsSuccess) return;
                                try
                                {
                                    using JsonDocument doc = JsonDocument.Parse(r.BodyText);
                                    if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
                                    var dynItems = new List<ComboBoxItem>();
                                    foreach (JsonElement o in doc.RootElement.EnumerateArray())
                                    {
                                        string val = GetStr(o, "value", GetStr(o, "id"));
                                        string lbl = GetStr(o, "label", GetStr(o, "name", val));
                                        dynItems.Add(new ComboBoxItem { Content = lbl, Tag = val });
                                    }
                                    await Dispatcher.UIThread.InvokeAsync(() =>
                                    {
                                        cb.ItemsSource = dynItems;
                                        SelectMatchingComboItem(cb, dynItems, defaultVal);
                                    });
                                }
                                catch { }
                            };
                        }

                        formStack.Children.Add(cb);
                        extractors.Add((name, fieldType, required, () => (cb.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? string.Empty));
                        break;
                    }
                    case "checkbox":
                    {
                        var chk = new CheckBox
                        {
                            Content = label,
                            IsChecked = defaultVal.Equals("true", StringComparison.OrdinalIgnoreCase),
                            Foreground = Brushes.White
                        };
                        formStack.Children.Add(chk);
                        extractors.Add((name, fieldType, false, () => chk.IsChecked == true));
                        break;
                    }
                    case "toggle":
                    {
                        var tog = new ToggleSwitch
                        {
                            Content = label,
                            IsChecked = defaultVal.Equals("true", StringComparison.OrdinalIgnoreCase),
                            Foreground = Brushes.White
                        };
                        formStack.Children.Add(tog);
                        extractors.Add((name, fieldType, false, () => tog.IsChecked == true));
                        break;
                    }
                    // [LANDMARK START: SECTION_ACTIONFORM_FILE_UPLOAD]
                    case "file_upload":
                    {
                        int maxBytes = GetInt(field, "max_bytes", 5 * 1024 * 1024);
                        string? encodedFileB64 = null;
                        var fileBtn = new Button
                        {
                            Content = string.IsNullOrEmpty(placeholder) ? "Choose File..." : placeholder,
                            Background = Brush.Parse("#334155"),
                            Foreground = Brushes.White
                        };
                        fileBtn.Click += async (_, _) =>
                        {
                            IStorageProvider? sp = TopLevel.GetTopLevel(fileBtn)?.StorageProvider;
                            if (sp == null) return;
                            var picked = await sp.OpenFilePickerAsync(new FilePickerOpenOptions { Title = label, AllowMultiple = false });
                            if (picked.Count == 1)
                            {
                                await using Stream s = await picked[0].OpenReadAsync();
                                using var ms = new MemoryStream();
                                await s.CopyToAsync(ms);
                                if (ms.Length <= maxBytes)
                                {
                                    encodedFileB64 = Convert.ToBase64String(ms.ToArray());
                                    fileBtn.Content = $"Selected: {picked[0].Name} ({ms.Length / 1024.0:F1} KiB)";
                                }
                                else
                                {
                                    encodedFileB64 = null;
                                    fileBtn.Content = $"Rejected: {picked[0].Name} exceeds {maxBytes / (1024 * 1024.0):F1} MiB";
                                }
                            }
                        };
                        formStack.Children.Add(fileBtn);
                        extractors.Add((name, fieldType, required, () => encodedFileB64 ?? string.Empty));
                        break;
                    }
                    // [LANDMARK END: SECTION_ACTIONFORM_FILE_UPLOAD]
                    default:
                    {
                        // Covers: text, password, email, number, currency, datetime, time, textarea, readonly
                        var tb = new TextBox
                        {
                            Text = defaultVal,
                            PlaceholderText = placeholder,
                            IsReadOnly = fieldType == "readonly",
                            AcceptsReturn = fieldType == "textarea",
                            MinHeight = fieldType == "textarea" ? 84 : 36,
                            Background = Brush.Parse("#0f172a"),
                            BorderBrush = Brush.Parse("#334155"),
                            Foreground = fieldType == "readonly" ? Brush.Parse("#94a3b8") : Brushes.White
                        };
                        if (fieldType == "password")
                        {
                            tb.PasswordChar = '•';
                        }
                        formStack.Children.Add(tb);
                        extractors.Add((name, fieldType, required, () => tb.Text?.Trim() ?? string.Empty));
                        break;
                    }
                }
            }
        }

        var statusBlock = new TextBlock
        {
            IsVisible = false,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };

        var submitBtn = new Button
        {
            Content = submitText,
            Background = Brush.Parse("#007b5f"),
            Foreground = Brushes.White,
            FontWeight = FontWeight.Bold,
            Padding = new Thickness(16, 12),
            Margin = new Thickness(0, 8, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };

        submitBtn.Click += async (_, _) =>
        {
            var payload = new Dictionary<string, object?>();
            foreach (var (fName, fType, isReq, getter) in extractors)
            {
                object? val = getter();
                string asStr = val?.ToString() ?? string.Empty;
                if (isReq && string.IsNullOrWhiteSpace(asStr))
                {
                    statusBlock.Text = $"Required field '{fName}' cannot be empty.";
                    statusBlock.Foreground = Brush.Parse("#ef4444");
                    statusBlock.IsVisible = true;
                    return;
                }

                if (fType == "number" && int.TryParse(asStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedInt))
                {
                    payload[fName] = parsedInt;
                }
                else
                {
                    payload[fName] = val;
                }
            }

            submitBtn.IsEnabled = false;
            statusBlock.Text = "Transmitting over mTLS 1.3...";
            statusBlock.Foreground = Brush.Parse("#94a3b8");
            statusBlock.IsVisible = true;

            try
            {
                string json = JsonSerializer.Serialize(payload);
                GatewayApiResult res = await _api.SendRawJsonAsync(httpMethod, targetUrl, json);
                if (res.IsSuccess)
                {
                    statusBlock.Text = "Committed cleanly.";
                    statusBlock.Foreground = Brush.Parse("#10b981");
                    await RefreshAllComponentsAsync();

                    // Close modal automatically except when displaying freshly minted 2-QR codes inside the modal
                    if (parentModal != null && !targetUrl.Contains("mobile-web/enrol", StringComparison.OrdinalIgnoreCase))
                    {
                        await Task.Delay(500);
                        parentModal.Close();
                    }
                }
                else
                {
                    string err = DaemonGatewayClient.ExtractJsonField(res.BodyText, "error")
                                 ?? res.TransportError
                                 ?? $"HTTP {res.StatusCode}";
                    statusBlock.Text = $"Rejected: {err}";
                    statusBlock.Foreground = Brush.Parse("#ef4444");
                }
            }
            finally
            {
                submitBtn.IsEnabled = true;
            }
        };

        formStack.Children.Add(submitBtn);
        formStack.Children.Add(statusBlock);

        return new Border
        {
            Background = Brush.Parse("#1e293b"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(18),
            Child = formStack
        };
    }

    // [LANDMARK START: SECTION_BUTTON_AND_MODAL_TRIGGERS]
    private Control BuildButton(JsonElement props)
    {
        string label = GetStr(props, "label", "Execute");
        string action = GetStr(props, "action");
        string method = GetStr(props, "method", "POST");
        string behaviour = GetStr(props, "behaviour", "api_call_active");
        string style = GetStr(props, "styleClass", "primary");

        var btn = new Button
        {
            Content = label,
            Background = ResolveButtonBrush(style),
            Foreground = Brushes.White,
            FontWeight = FontWeight.Bold,
            Padding = new Thickness(14, 10)
        };

        btn.Click += async (_, _) =>
        {
            btn.IsEnabled = false;
            try
            {
                if (behaviour == "download_stream")
                {
                    IStorageProvider? sp = TopLevel.GetTopLevel(btn)?.StorageProvider;
                    if (sp != null)
                    {
                        IStorageFile? outFile = await sp.SaveFilePickerAsync(new FilePickerSaveOptions { Title = label });
                        if (outFile != null)
                        {
                            await using Stream outStream = await outFile.OpenWriteAsync();
                            await _api.DownloadLargeStreamToAsync("GET", action, null, outStream);
                        }
                    }
                }
                else
                {
                    await _api.SendRawJsonAsync(method, action, "{}");
                    await RefreshAllComponentsAsync();
                }
            }
            finally
            {
                btn.IsEnabled = true;
            }
        };
        return btn;
    }

    private Control BuildModalButton(JsonElement props)
    {
        string text = GetStr(props, "text", "Open");
        string modalTitle = GetStr(props, "modal_title", text);
        string style = GetStr(props, "styleClass", "primary");
        bool hasForm = props.ValueKind == JsonValueKind.Object && props.TryGetProperty("form", out _);
        JsonElement clonedProps = hasForm ? props.Clone() : default;

        var btn = new Button
        {
            Content = text,
            Background = ResolveButtonBrush(style),
            Foreground = Brushes.White,
            FontWeight = FontWeight.Bold,
            Padding = new Thickness(14, 10),
            Margin = new Thickness(0, 0, 0, 8)
        };

        btn.Click += async (_, _) =>
        {
            Window hostWin = ResolveHostWindow(btn);
            var modal = new Window
            {
                Title = $"{modalTitle} | Cel-Tech-Serv Pty Ltd",
                Icon = _ownerWindow.Icon,
                Width = 640,
                MaxHeight = 780,
                SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = Brush.Parse("#0f172a"),
                RequestedThemeVariant = ThemeVariant.Dark
            };

            Control modalContent = new Panel();
            if (hasForm && clonedProps.TryGetProperty("form", out JsonElement formNode))
            {
                modalContent = GetStr(formNode, "type") == "ActionForm" &&
                               formNode.TryGetProperty("properties", out JsonElement fp)
                    ? BuildActionForm(fp, modal)
                    : RenderComponent(formNode);
            }

            modal.Content = new ScrollViewer
            {
                Margin = new Thickness(20),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = modalContent
            };

            await modal.ShowDialog(hostWin);
            await RefreshAllComponentsAsync();
        };

        return btn;
    }

    private Control BuildConfirmButton(JsonElement props)
    {
        string label = GetStr(props, "label", "Delete");
        string confirmTitle = GetStr(props, "confirm_title", "Confirm Action");
        string confirmMsg = GetStr(props, "confirm_message", "Are you sure you want to proceed?");
        string action = GetStr(props, "action");
        string method = GetStr(props, "method", "DELETE");
        string style = GetStr(props, "styleClass", "danger");

        var btn = new Button
        {
            Content = label,
            Background = ResolveButtonBrush(style),
            Foreground = Brushes.White,
            FontWeight = FontWeight.Bold,
            Padding = new Thickness(14, 10)
        };

        btn.Click += async (_, _) =>
        {
            if (!await ShowConfirmDialogAsync(confirmTitle, confirmMsg, ResolveHostWindow(btn))) return;
            await _api.SendRawJsonAsync(method, action, "{}");
            await RefreshAllComponentsAsync();
        };
        return btn;
    }
    // [LANDMARK END: SECTION_BUTTON_AND_MODAL_TRIGGERS]

    private Control BuildSearchFilterBar(JsonElement props)
    {
        string targetId = GetStr(props, "target_component_id");
        string placeholder = GetStr(props, "placeholder", "Search records...");

        var tb = new TextBox
        {
            PlaceholderText = placeholder,
            Background = Brush.Parse("#0f172a"),
            BorderBrush = Brush.Parse("#334155"),
            Foreground = Brushes.White,
            Margin = new Thickness(0, 0, 0, 8)
        };

        tb.TextChanged += async (_, _) =>
        {
            if (!string.IsNullOrEmpty(targetId) && _refreshTargets.TryGetValue(targetId, out Func<string?, Task>? fn))
            {
                await fn(tb.Text);
            }
        };
        return tb;
    }

    // ==========================================================================
    // [LANDMARK START: SECTION_SDUI_MEDIA_STREAM_TILE_DISPATCHER]
    // Agnostic MediaStreamTile dispatcher supporting single mTLS stream/snapshot
    // tiles, Multi-Endpoint Live Stream Matrix walls, and Gapless 24-Hour Archive
    // Scrubbers across OSVMS, Open Source Secure Central (OSSC), and ZTE modules.
    // ==========================================================================
    private static string DeriveModuleApiPrefix(string endpointHint, string activeAppId)
    {
        if (!string.IsNullOrWhiteSpace(endpointHint))
        {
            string trimmed = endpointHint.Trim();
            int qIdx = trimmed.IndexOf('?');
            if (qIdx >= 0)
            {
                trimmed = trimmed[..qIdx];
            }

            if (trimmed.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
            {
                int thirdSlash = trimmed.IndexOf('/', 5);
                return thirdSlash > 5 ? trimmed[..thirdSlash] : trimmed.TrimEnd('/');
            }
        }

        string cleanApp = string.IsNullOrWhiteSpace(activeAppId)
            ? "stream"
            : activeAppId.Trim().ToLowerInvariant();
        return $"/api/{cleanApp}";
    }

    private Control BuildMediaStreamTile(JsonElement props)
    {
        string id = GetStr(props, "id", Guid.NewGuid().ToString("N"));
        string title = GetStr(props, "title", "Media Stream");
        string protocol = GetStr(props, "protocol", "fmp4_live").Trim().ToLowerInvariant();
        string streamUrl = GetStr(props, "stream_endpoint");
        string rawSnapProp = GetStr(props, "snapshot_endpoint");
        string snapUrl = string.IsNullOrWhiteSpace(rawSnapProp) ? streamUrl : rawSnapProp;
        string ctrlPrefix = GetStr(props, "control_action_prefix", GetStr(props, "ptz_action_prefix"));

        // Mute live LibVLC sockets inside the SDUI Studio Dumb Preview Designer
        if (IsInDesignMode)
        {
            return new Border
            {
                Background = Brush.Parse("#141d2e"),
                BorderBrush = Brush.Parse("#3f5bca"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(24),
                MinHeight = protocol.Contains("matrix", StringComparison.Ordinal) ? 420 : 240,
                Child = new StackPanel
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Spacing = 6,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = $"🎬 {title}  [{protocol}]",
                            FontSize = 15,
                            FontWeight = FontWeight.Bold,
                            Foreground = Brush.Parse("#d4af37"),
                            TextAlignment = TextAlignment.Center
                        },
                        new TextBlock
                        {
                            Text = $"Stream: {(string.IsNullOrEmpty(streamUrl) ? "—" : streamUrl)}  •  Snapshot: {(string.IsNullOrEmpty(snapUrl) ? "—" : snapUrl)}",
                            FontSize = 11,
                            FontFamily = new FontFamily("Consolas, Monospace"),
                            Foreground = Brush.Parse("#94a3b8"),
                            TextAlignment = TextAlignment.Center
                        }
                    }
                }
            };
        }

        // Mode 1: Agnostic Multi-Source Live Stream / Endpoint Overwatch Matrix Wall
        if (protocol is "live_matrix" or "sdui_live_matrix" or "osvms_live_matrix" or "snapshot_matrix")
        {
            string modPfx = DeriveModuleApiPrefix(streamUrl, _activeAppId);
            string defaultInv = protocol == "osvms_live_matrix" ? $"{modPfx}/cameras" : $"{modPfx}/sources";
            string invEp = GetStr(
                props,
                "inventory_endpoint",
                GetStr(props, "cameras_endpoint", string.IsNullOrWhiteSpace(streamUrl) ? defaultInv : streamUrl));
            string livePref = GetStr(props, "live_stream_prefix", $"{modPfx}/streams/live");
            string snapPref = GetStr(props, "snapshot_prefix", string.IsNullOrWhiteSpace(rawSnapProp) ? invEp : rawSnapProp);
            bool snapOnly = protocol == "snapshot_matrix" || GetBool(props, "prefer_snapshot_only", false);

            var liveMatrix = new SduiLiveStreamMatrixControl(_api, invEp, livePref, snapPref, title, snapOnly);
            RegisterRefreshTarget(id, liveMatrix, _ => liveMatrix.ReloadStreamInventoryAsync());
            return liveMatrix;
        }

        // Mode 2: Agnostic Multi-Sync 24-Hour Zoomable Gapless Archive Matrix & MP4 Exporter
        if (protocol is "archive_matrix" or "sdui_archive_matrix" or "osvms_archive_matrix")
        {
            string modPfx = DeriveModuleApiPrefix(streamUrl, _activeAppId);
            string defaultInv = protocol == "osvms_archive_matrix" ? $"{modPfx}/cameras" : $"{modPfx}/sources";
            string fallbackInv = !string.IsNullOrWhiteSpace(rawSnapProp) &&
                                 !rawSnapProp.Equals(streamUrl, StringComparison.OrdinalIgnoreCase)
                ? rawSnapProp
                : defaultInv;
            string invEp = GetStr(
                props,
                "inventory_endpoint",
                GetStr(props, "cameras_endpoint", fallbackInv));
            string archPref = GetStr(
                props,
                "archive_prefix",
                string.IsNullOrWhiteSpace(streamUrl) ? $"{modPfx}/archive" : streamUrl);
            string exportPrefix = string.IsNullOrWhiteSpace(_activeAppId)
                ? "CTS"
                : _activeAppId.Trim().ToUpperInvariant();

            return new SduiArchiveMatrixControl(_api, invEp, archPref, exportPrefix);
        }

        // Mode 3: Single Stream Tile (BYO-LibVLC Live Video with Snapshot Fallback & Control Bar)
        bool snapshotOnly = protocol is "snapshot" or "snapshot_poll" || string.IsNullOrWhiteSpace(streamUrl);
        var singleTile = new CtsStreamTileControl(
            _api,
            id,
            title,
            subtitle: snapshotOnly ? "SNAPSHOT" : "LIVE mTLS",
            streamEndpoint: streamUrl,
            snapshotEndpoint: snapUrl,
            isRecording: false,
            renderWidth: 960,
            renderHeight: 540,
            cachingMs: 400,
            preferSnapshotOnly: snapshotOnly,
            controlActionPrefix: ctrlPrefix)
        {
            MinHeight = 260
        };

        RegisterRefreshTarget(id, singleTile, _ => singleTile.ConnectOrRefreshAsync());
        return singleTile;
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_SDUI_MEDIA_STREAM_TILE_DISPATCHER]
    // ==========================================================================

    private Control BuildDocumentViewer(JsonElement props)
    {
        string title = GetStr(props, "title", "Document");
        string sourceUrl = GetStr(props, "source_endpoint");
        string docType = GetStr(props, "doc_type", "pdf");

        var imgPreview = new Image { MaxHeight = 420, Stretch = Stretch.Uniform, IsVisible = false };
        var dlBtn = new Button
        {
            Content = $"Save / Export {title} ({docType.ToUpperInvariant()})",
            Background = Brush.Parse("#3f5bca"),
            Foreground = Brushes.White,
            FontWeight = FontWeight.Bold
        };

        dlBtn.Click += async (_, _) =>
        {
            GatewayApiResult res = await _api.GetAsync(sourceUrl, false);
            if (!res.IsSuccess || res.RawBytes.Length == 0) return;

            IStorageProvider? sp = TopLevel.GetTopLevel(dlBtn)?.StorageProvider;
            if (sp == null) return;
            IStorageFile? f = await sp.SaveFilePickerAsync(new FilePickerSaveOptions { Title = title });
            if (f != null)
            {
                await using Stream s = await f.OpenWriteAsync();
                await s.WriteAsync(res.RawBytes);
            }
        };

        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.Bold, Foreground = Brush.Parse("#d4af37") });
        stack.Children.Add(imgPreview);
        stack.Children.Add(dlBtn);

        var border = new Border
        {
            Background = Brush.Parse("#1e293b"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16),
            Child = stack
        };

        if (docType.Equals("image", StringComparison.OrdinalIgnoreCase))
        {
            border.Loaded += async (_, _) =>
            {
                GatewayApiResult res = await _api.GetAsync(sourceUrl, true);
                if (res.IsSuccess && res.RawBytes.Length > 0)
                {
                    using var ms = new MemoryStream(res.RawBytes);
                    var bmp = new Bitmap(ms);
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        imgPreview.Source = bmp;
                        imgPreview.IsVisible = true;
                    });
                }
            };
        }
        return border;
    }

    private Control BuildTerminalSession(JsonElement props)
    {
        string id = GetStr(props, "id", Guid.NewGuid().ToString("N"));
        string title = GetStr(props, "title", "Proxied Zero-Trust Shell");
        string sessionUrl = GetStr(props, "session_endpoint");
        string protocol = GetStr(props, "protocol");
        bool readOnly = GetBool(props, "read_only", false);

        if (!IsInDesignMode &&
            (protocol.Equals("zte_pty", StringComparison.OrdinalIgnoreCase) ||
             sessionUrl.StartsWith("/api/v1/endpoints", StringComparison.OrdinalIgnoreCase)))
        {
            var ptyWidget = new SduiInteractiveTerminalControl(_api, title, sessionUrl, readOnly);
            RegisterRefreshTarget(id, ptyWidget, _ => ptyWidget.ReloadEndpointsAsync());
            return ptyWidget;
        }

        var outputBox = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            Height = 280,
            FontFamily = new FontFamily("Consolas, Monospace"),
            FontSize = 13,
            Background = Brush.Parse("#050811"),
            Foreground = Brush.Parse("#10b981"),
            Text = $"[Cel-Tech-Serv ZTE mTLS Console] Bound to {sessionUrl}\n"
        };

        var cmdInput = new TextBox
        {
            PlaceholderText = "Enter diagnostic command...",
            IsVisible = !readOnly,
            FontFamily = new FontFamily("Consolas, Monospace"),
            Background = Brush.Parse("#0f172a"),
            Foreground = Brushes.White
        };

        var sendBtn = new Button
        {
            Content = "Run",
            IsVisible = !readOnly,
            Background = Brush.Parse("#007b5f"),
            Foreground = Brushes.White,
            FontWeight = FontWeight.Bold
        };

        sendBtn.Click += async (_, _) =>
        {
            string cmd = cmdInput.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(cmd)) return;
            cmdInput.Text = string.Empty;
            outputBox.Text += $"\n$ {cmd}\n";

            GatewayApiResult res = await _api.PostJsonAsync(sessionUrl, new { command = cmd });
            string stdout = DaemonGatewayClient.ExtractJsonField(res.BodyText, "output") ?? res.BodyText;
            outputBox.Text += stdout + "\n";
            outputBox.CaretIndex = outputBox.Text.Length;
        };

        var inputGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*, Auto"), ColumnSpacing = 8 };
        Grid.SetColumn(cmdInput, 0);
        Grid.SetColumn(sendBtn, 1);
        inputGrid.Children.Add(cmdInput);
        inputGrid.Children.Add(sendBtn);

        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.Bold, Foreground = Brush.Parse("#d4af37") });
        stack.Children.Add(outputBox);
        stack.Children.Add(inputGrid);

        return new Border
        {
            Background = Brush.Parse("#1e293b"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14),
            Child = stack
        };
    }

    private Control BuildQrCodeDisplay(JsonElement props)
    {
        string id = GetStr(props, "id", Guid.NewGuid().ToString("N"));
        string title = GetStr(props, "title", "Cryptographic Pairing QR");
        string sourceUrl = GetStr(props, "source_endpoint");
        string caption = GetStr(props, "caption");

        var contentHost = new StackPanel { Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center };
        contentHost.Children.Add(new TextBlock
        {
            Text = "Submit the form above to mint a 5-minute single-use 2-QR pairing session.",
            FontSize = 12,
            Foreground = Brush.Parse("#94a3b8"),
            TextAlignment = TextAlignment.Center
        });

        async Task RefreshQrAsync(string? _)
        {
            if (string.IsNullOrWhiteSpace(sourceUrl)) return;
            GatewayApiResult res = await _api.GetAsync(sourceUrl, true);
            if (!res.IsSuccess) return;

            try
            {
                using JsonDocument doc = JsonDocument.Parse(res.BodyText);
                JsonElement root = doc.RootElement;

                string qr1Wg = GetStr(root, "qr1_wireguard_config");
                string qr2Url = GetStr(root, "qr2_keychain_url");
                string pin8 = GetStr(root, "keychain_unlock_pin");
                string portalUrl = GetStr(root, "portal_bookmark_url");
                string genericQr = GetStr(root, "qr_payload");

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    contentHost.Children.Clear();
                    if (!string.IsNullOrEmpty(qr1Wg) && !string.IsNullOrEmpty(qr2Url))
                    {
                        // Full Two-QR Mobile / Tablet Keychain Ceremony Layout
                        var qrRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 24, HorizontalAlignment = HorizontalAlignment.Center };

                        qrRow.Children.Add(BuildSingleQrTile("1. Official WireGuard App", RenderQrBitmap(qr1Wg)));
                        qrRow.Children.Add(BuildSingleQrTile("2. Phone Camera (mTLS Keychain)", RenderQrBitmap(qr2Url)));
                        contentHost.Children.Add(qrRow);

                        contentHost.Children.Add(new Border
                        {
                            Background = Brush.Parse("#0f172a"),
                            BorderBrush = Brush.Parse("#d4af37"),
                            BorderThickness = new Thickness(1),
                            CornerRadius = new CornerRadius(6),
                            Padding = new Thickness(16, 10),
                            Child = new StackPanel
                            {
                                Spacing = 4,
                                Children =
                                {
                                    new TextBlock { Text = $"PKCS#12 KEYCHAIN UNLOCK PIN:  {pin8}", FontSize = 18, FontWeight = FontWeight.Black, FontFamily = new FontFamily("Consolas, Monospace"), Foreground = Brush.Parse("#d4af37"), TextAlignment = TextAlignment.Center },
                                    new TextBlock { Text = $"Portal Bookmark (over VPN):  {portalUrl}", FontSize = 12, FontFamily = new FontFamily("Consolas, Monospace"), Foreground = Brush.Parse("#cbd5e1"), TextAlignment = TextAlignment.Center }
                                }
                            }
                        });
                    }
                    else if (!string.IsNullOrEmpty(genericQr))
                    {
                        contentHost.Children.Add(BuildSingleQrTile(title, RenderQrBitmap(genericQr)));
                    }
                });
            }
            catch { }
        }

        RegisterRefreshTarget(id, contentHost, RefreshQrAsync);

        var outer = new StackPanel { Spacing = 8 };
        outer.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.Bold, Foreground = Brush.Parse("#d4af37"), TextAlignment = TextAlignment.Center });
        outer.Children.Add(contentHost);
        if (!string.IsNullOrEmpty(caption))
        {
            outer.Children.Add(new TextBlock { Text = caption, FontSize = 11, Foreground = Brush.Parse("#94a3b8"), TextAlignment = TextAlignment.Center });
        }

        var border = new Border
        {
            Background = Brush.Parse("#1e293b"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16),
            Child = outer
        };
        border.Loaded += async (_, _) => await RefreshQrAsync(null);
        return border;
    }

    // ==========================================================================
    // [LANDMARK START: SECTION_OPERATOR_INSPECTOR_AND_CONFIRM_MODAL]
    // Scoped IAM Operator Inspector + Collapsible Per-Application RBAC Sub-Menus
    // Copyright (C) 2026 Cel-Tech-Serv Pty Ltd - License: AGPL-3.0-or-later
    // ==========================================================================
    private static void InferEntitlementGrouping(
        JsonElement item,
        string appId,
        out string appGroupTitle,
        out string categoryTitle)
    {
        string explicitGroup = GetStr(item, "app_group");
        string explicitCat = GetStr(item, "category");
        if (!string.IsNullOrWhiteSpace(explicitGroup) && !string.IsNullOrWhiteSpace(explicitCat))
        {
            appGroupTitle = explicitGroup;
            categoryTitle = explicitCat;
            return;
        }

        if (appId.StartsWith("osl_", StringComparison.OrdinalIgnoreCase))
        {
            appGroupTitle = !string.IsNullOrWhiteSpace(explicitGroup)
                ? explicitGroup
                : "OSL: Sovereign Accounting Suite";

            if (!string.IsNullOrWhiteSpace(explicitCat))
            {
                categoryTitle = explicitCat;
            }
            else if (appId.StartsWith("osl_role_", StringComparison.OrdinalIgnoreCase))
            {
                categoryTitle = "2. Sovereign Role Clearances";
            }
            else if (appId.StartsWith("osl_book_", StringComparison.OrdinalIgnoreCase) ||
                     appId.StartsWith("osl_grant_", StringComparison.OrdinalIgnoreCase))
            {
                categoryTitle = "3. Tenancy Books & Cross-Tenancy Access";
            }
            else
            {
                categoryTitle = "1. Application Workspaces";
            }
            return;
        }

        int underscore = appId.IndexOf('_');
        string prefix = underscore > 0 ? appId[..underscore].ToUpperInvariant() : appId.ToUpperInvariant();
        appGroupTitle = !string.IsNullOrWhiteSpace(explicitGroup) ? explicitGroup : $"{prefix} Sovereign Module";
        categoryTitle = !string.IsNullOrWhiteSpace(explicitCat) ? explicitCat : "Module Capabilities & Access";
    }

    private async Task OpenOperatorInspectorModalAsync(Dictionary<string, string> row, Window? hostWindow = null)
    {
        string userId = row.TryGetValue("user_id", out string? uid) ? uid : string.Empty;
        string username = row.TryGetValue("username", out string? un) ? un : string.Empty;
        string fullName = row.TryGetValue("full_name", out string? fn) && !string.IsNullOrWhiteSpace(fn) ? fn : username;
        string role = row.TryGetValue("role", out string? rl) ? rl : "User";
        string operatorTenancy = row.TryGetValue("tenancy_id", out string? tid) && !string.IsNullOrWhiteSpace(tid)
            ? tid
            : _api.CurrentTenancyId;
        bool isActive = row.TryGetValue("is_active", out string? act) &&
                        (act.Equals("Yes", StringComparison.OrdinalIgnoreCase) || act.Equals("true", StringComparison.OrdinalIgnoreCase));

        if (!CtsValidate.IsValidUuid(userId)) return;

        CtsDiagnostics.Trace("CTS-SDUI-RBAC",
            $"Opening Operator & RBAC Sub-Menu Inspector for @{username} (tenancy={operatorTenancy})");

        Window dialogOwner = hostWindow ?? _ownerWindow;
        var modal = new Window
        {
            Title = $"Operator & App RBAC — @{username} [{operatorTenancy}] | Cel-Tech-Serv Pty Ltd",
            Icon = _ownerWindow.Icon,
            Width = 720,
            MaxHeight = 840,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brush.Parse("#0f172a"),
            RequestedThemeVariant = ThemeVariant.Dark
        };

        var root = new StackPanel { Spacing = 14 };

        // 1. Avatar Preview + Normalised CWE-20 Upload + Tenancy Badge
        var avatarInitials = new TextBlock
        {
            Text = AvatarImageHelper.BuildInitials(fullName),
            FontSize = 22,
            FontWeight = FontWeight.Black,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var avatarImg = new Image
        {
            Width = 72,
            Height = 72,
            Stretch = Stretch.UniformToFill,
            IsVisible = false
        };
        var uploadBtn = new Button
        {
            Content = "Upload Avatar (.png / .jpg)",
            Background = Brush.Parse("#3f5bca"),
            Foreground = Brushes.White,
            FontWeight = FontWeight.SemiBold
        };
        var avatarStatusText = new TextBlock
        {
            IsVisible = false,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };

        async Task ReloadAvatarAsync()
        {
            GatewayApiResult avRes = await _api.GetAsync($"/api/v1/users/{Uri.EscapeDataString(userId)}/avatar", true);
            if (!avRes.IsSuccess || avRes.RawBytes.Length == 0)
            {
                return;
            }

            try
            {
                using var ms = new MemoryStream(avRes.RawBytes);
                var bmp = new Bitmap(ms);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    avatarImg.Source = bmp;
                    avatarImg.IsVisible = true;
                    avatarInitials.IsVisible = false;
                });
                OnOperatorAvatarUpdated?.Invoke(userId, bmp);
            }
            catch (Exception ex)
            {
                CtsDiagnostics.Warn("CTS-UI-AVATAR", $"Failed decoding fetched avatar for {userId}: {ex.Message}");
            }
        }

        uploadBtn.Click += async (_, _) =>
        {
            IStorageProvider? sp = TopLevel.GetTopLevel(uploadBtn)?.StorageProvider
                                   ?? modal.StorageProvider;
            if (sp == null)
            {
                avatarStatusText.Text = "File picker unavailable on current window surface.";
                avatarStatusText.Foreground = Brush.Parse("#ef4444");
                avatarStatusText.IsVisible = true;
                return;
            }

            var picked = await sp.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = $"Select Avatar for @{username}",
                AllowMultiple = false,
                FileTypeFilter = new[] { AvatarImageHelper.AvatarFilePickerFilter, FilePickerFileTypes.ImageAll }
            });

            if (picked.Count != 1)
            {
                return;
            }

            uploadBtn.IsEnabled = false;
            avatarStatusText.Text = "Normalising & uploading over mTLS 1.3...";
            avatarStatusText.Foreground = Brush.Parse("#94a3b8");
            avatarStatusText.IsVisible = true;

            try
            {
                NormalisedAvatarPayload norm = await AvatarImageHelper.LoadAndNormaliseAvatarAsync(picked[0]);
                if (!norm.Success || norm.Bytes.Length == 0)
                {
                    avatarStatusText.Text = norm.ErrorMessage ?? "Invalid image file.";
                    avatarStatusText.Foreground = Brush.Parse("#ef4444");
                    return;
                }

                GatewayApiResult up = await _api.PostBinaryAsync(
                    $"/api/v1/users/{Uri.EscapeDataString(userId)}/avatar",
                    norm.Bytes,
                    norm.ContentType);

                if (up.IsSuccess)
                {
                    if (norm.PreviewBitmap != null)
                    {
                        avatarImg.Source = norm.PreviewBitmap;
                        avatarImg.IsVisible = true;
                        avatarInitials.IsVisible = false;
                        OnOperatorAvatarUpdated?.Invoke(userId, norm.PreviewBitmap);
                    }
                    else
                    {
                        await ReloadAvatarAsync();
                    }

                    avatarStatusText.Text = $"Avatar saved ({norm.Bytes.Length / 1024.0:F1} KiB {norm.ContentType}).";
                    avatarStatusText.Foreground = Brush.Parse("#10b981");
                    await RefreshAllComponentsAsync();
                }
                else
                {
                    string err = DaemonGatewayClient.ExtractJsonField(up.BodyText, "error")
                                 ?? up.TransportError
                                 ?? $"HTTP {up.StatusCode}";
                    avatarStatusText.Text = $"Upload rejected: {err}";
                    avatarStatusText.Foreground = Brush.Parse("#ef4444");
                }
            }
            finally
            {
                uploadBtn.IsEnabled = true;
            }
        };

        var avatarCircle = new Border
        {
            Width = 72,
            Height = 72,
            CornerRadius = new CornerRadius(36),
            Background = Brush.Parse("#3f5bca"),
            ClipToBounds = true,
            Child = new Panel
            {
                Children = { avatarInitials, avatarImg }
            }
        };

        var avatarBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
        avatarBar.Children.Add(avatarCircle);
        avatarBar.Children.Add(new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 6,
            MaxWidth = 540,
            Children =
            {
                new TextBlock
                {
                    Text = $"@{username}  •  Tenancy: {operatorTenancy}",
                    FontWeight = FontWeight.Bold,
                    FontSize = 16,
                    Foreground = Brush.Parse("#d4af37")
                },
                uploadBtn,
                avatarStatusText
            }
        });
        root.Children.Add(avatarBar);

        // 2. Full Name, Dynamic Assignable Zero-Trust Role & Active Toggle
        var nameInput = new TextBox { Text = fullName, PlaceholderText = "Full Name" };
        var roleCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };

        var roleOptions = new List<(string Value, string Label)>();
        GatewayApiResult roleOptRes = await _api.GetAsync("/api/v1/roles/assignable", true);
        if (roleOptRes.IsSuccess)
        {
            try
            {
                using JsonDocument rDoc = JsonDocument.Parse(roleOptRes.BodyText);
                if (rDoc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement rEl in rDoc.RootElement.EnumerateArray())
                    {
                        string rv = GetStr(rEl, "value");
                        string rlLbl = GetStr(rEl, "label", rv);
                        if (!string.IsNullOrEmpty(rv))
                        {
                            roleOptions.Add((rv, rlLbl));
                        }
                    }
                }
            }
            catch { }
        }

        if (roleOptions.Count == 0)
        {
            roleOptions.Add(("User", "Standard User / Client"));
            roleOptions.Add(("Operator", "Technical / Practice Operator"));
            roleOptions.Add(("Auditor", "Read-Only Auditor"));
            roleOptions.Add(("TenantAdmin", "Tenancy / Firm Owner (Scoped Admin)"));
            if (_api.CurrentRole.Equals("Administrator", StringComparison.OrdinalIgnoreCase))
            {
                roleOptions.Add(("Administrator", "Root System Administrator"));
            }
        }

        if (!roleOptions.Any(r => r.Value.Equals(role, StringComparison.OrdinalIgnoreCase)))
        {
            roleOptions.Add((role, role));
        }

        var roleComboItems = roleOptions
            .Select(r => new ComboBoxItem { Content = r.Label, Tag = r.Value })
            .ToList();
        roleCombo.ItemsSource = roleComboItems;
        roleCombo.SelectedIndex = Math.Max(
            0,
            roleOptions.FindIndex(r => r.Value.Equals(role, StringComparison.OrdinalIgnoreCase)));

        var profileStatusText = new TextBlock { IsVisible = false, FontSize = 12, FontWeight = FontWeight.SemiBold };
        var saveProfileBtn = new Button { Content = "Save Main Engine Role", Background = Brush.Parse("#007b5f"), Foreground = Brushes.White, FontWeight = FontWeight.Bold };
        var toggleActiveBtn = new Button
        {
            Content = isActive ? "Suspend Operator" : "Activate Operator",
            Background = Brush.Parse(isActive ? "#b91c1c" : "#007b5f"),
            Foreground = Brushes.White,
            FontWeight = FontWeight.Bold
        };

        saveProfileBtn.Click += async (_, _) =>
        {
            string selectedRole = (roleCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? role;
            GatewayApiResult sr = await _api.PutJsonAsync($"/api/v1/users/{userId}", new { full_name = nameInput.Text?.Trim() ?? fullName, role = selectedRole });
            profileStatusText.Text = sr.IsSuccess
                ? $"Saved engine profile & role ('{selectedRole}')."
                : (DaemonGatewayClient.ExtractJsonField(sr.BodyText, "error") ?? $"Rejected (HTTP {sr.StatusCode})");
            profileStatusText.Foreground = Brush.Parse(sr.IsSuccess ? "#10b981" : "#ef4444");
            profileStatusText.IsVisible = true;
            await RefreshAllComponentsAsync();
        };

        toggleActiveBtn.Click += async (_, _) =>
        {
            bool nextState = !isActive;
            GatewayApiResult tr = await _api.PutJsonAsync($"/api/v1/users/{userId}/status", new { is_active = nextState });
            if (tr.IsSuccess)
            {
                isActive = nextState;
                toggleActiveBtn.Content = isActive ? "Suspend Operator" : "Activate Operator";
                toggleActiveBtn.Background = Brush.Parse(isActive ? "#b91c1c" : "#007b5f");
                await RefreshAllComponentsAsync();
            }
            else
            {
                profileStatusText.Text = DaemonGatewayClient.ExtractJsonField(tr.BodyText, "error") ?? "Status change rejected.";
                profileStatusText.Foreground = Brush.Parse("#ef4444");
                profileStatusText.IsVisible = true;
            }
        };

        root.Children.Add(new TextBlock { Text = "Full Name", FontSize = 12, Foreground = Brush.Parse("#94a3b8") });
        root.Children.Add(nameInput);
        root.Children.Add(new TextBlock { Text = "Main Zero-Trust Engine Role", FontSize = 12, Foreground = Brush.Parse("#94a3b8") });
        root.Children.Add(roleCombo);
        root.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { saveProfileBtn, toggleActiveBtn } });
        root.Children.Add(profileStatusText);

        // 3. Collapsible Plugged-In Application RBAC Sub-Menus
        var entOriginal = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var entChecks = new Dictionary<string, CheckBox>(StringComparer.OrdinalIgnoreCase);
        var groupedMenus = new Dictionary<string, Dictionary<string, List<(CheckBox Box, string Description)>>>(StringComparer.OrdinalIgnoreCase);
        var extensionsHost = new ContentControl();

        async Task ReloadExtensionsAsync()
        {
            GatewayApiResult extRes = await _api.GetAsync($"/api/v1/users/{userId}/extensions", true);
            if (extRes.IsSuccess)
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(extRes.BodyText);
                    Control extCtrl = RenderComponent(doc.RootElement);
                    await Dispatcher.UIThread.InvokeAsync(() => extensionsHost.Content = extCtrl);
                }
                catch { }
            }
        }

        GatewayApiResult entRes = await _api.GetAsync($"/api/v1/users/{Uri.EscapeDataString(username)}/entitlements", true);
        if (entRes.IsSuccess)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(entRes.BodyText);
                if (doc.RootElement.TryGetProperty("entitlements", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in arr.EnumerateArray())
                    {
                        string appId = GetStr(item, "id");
                        string appName = GetStr(item, "name", appId);
                        string desc = GetStr(item, "description");
                        bool granted = GetBool(item, "has_access", false);
                        bool locked = GetBool(item, "read_only", false);
                        if (string.IsNullOrEmpty(appId)) continue;

                        InferEntitlementGrouping(item, appId, out string appGroup, out string catTitle);

                        entOriginal[appId] = granted;
                        var cb = new CheckBox
                        {
                            Content = appName,
                            IsChecked = granted,
                            IsEnabled = !locked,
                            Foreground = Brushes.White,
                            FontWeight = FontWeight.SemiBold
                        };
                        entChecks[appId] = cb;

                        if (!groupedMenus.TryGetValue(appGroup, out var catDict))
                        {
                            catDict = new Dictionary<string, List<(CheckBox, string)>>(StringComparer.OrdinalIgnoreCase);
                            groupedMenus[appGroup] = catDict;
                        }
                        if (!catDict.TryGetValue(catTitle, out var itemList))
                        {
                            itemList = new List<(CheckBox, string)>();
                            catDict[catTitle] = itemList;
                        }
                        itemList.Add((cb, desc));
                    }
                }
            }
            catch (Exception ex)
            {
                CtsDiagnostics.Warn("CTS-SDUI-RBAC", $"Failed parsing federated entitlements: {ex.Message}");
            }
        }

        if (entChecks.Count > 0)
        {
            root.Children.Add(new TextBlock
            {
                Text = "Plugged-In Application RBAC Sub-Menus",
                FontSize = 15,
                FontWeight = FontWeight.Bold,
                Foreground = Brush.Parse("#d4af37"),
                Margin = new Thickness(0, 10, 0, 2)
            });

            foreach (var (appGroup, categories) in groupedMenus.OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                var appSubStack = new StackPanel { Spacing = 10 };

                foreach (var (catName, items) in categories.OrderBy(c => c.Key, StringComparer.OrdinalIgnoreCase))
                {
                    var catCard = new StackPanel { Spacing = 6, Margin = new Thickness(0, 2, 0, 4) };
                    catCard.Children.Add(new TextBlock
                    {
                        Text = catName.ToUpperInvariant(),
                        FontSize = 11,
                        FontWeight = FontWeight.Bold,
                        Foreground = Brush.Parse("#94a3b8")
                    });

                    foreach (var (cb, desc) in items)
                    {
                        catCard.Children.Add(cb);
                        if (!string.IsNullOrWhiteSpace(desc))
                        {
                            catCard.Children.Add(new TextBlock
                            {
                                Text = desc,
                                FontSize = 11,
                                Foreground = Brush.Parse("#64748b"),
                                Margin = new Thickness(26, -4, 0, 4),
                                TextWrapping = TextWrapping.Wrap
                            });
                        }
                    }

                    appSubStack.Children.Add(new Border
                    {
                        Background = Brush.Parse("#0f172a"),
                        BorderBrush = Brush.Parse("#334155"),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(6),
                        Padding = new Thickness(12, 10),
                        Child = catCard
                    });
                }

                root.Children.Add(new Expander
                {
                    Header = new TextBlock
                    {
                        Text = $"{appGroup}  ({categories.Sum(c => c.Value.Count)} options)",
                        FontWeight = FontWeight.Bold,
                        Foreground = Brush.Parse("#f8fafc")
                    },
                    IsExpanded = true,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Background = Brush.Parse("#1e293b"),
                    BorderBrush = Brush.Parse("#334155"),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(12),
                    Content = appSubStack
                });
            }

            var entStatusText = new TextBlock { IsVisible = false, FontSize = 12, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
            var saveEntBtn = new Button
            {
                Content = "Save Application RBAC Entitlements",
                Background = Brush.Parse("#3f5bca"),
                Foreground = Brushes.White,
                FontWeight = FontWeight.Bold,
                Padding = new Thickness(16, 10)
            };

            saveEntBtn.Click += async (_, _) =>
            {
                saveEntBtn.IsEnabled = false;
                int updatedCount = 0;
                string? firstError = null;

                try
                {
                    foreach (var (appId, cb) in entChecks)
                    {
                        bool nowChecked = cb.IsChecked == true;
                        if (!entOriginal.TryGetValue(appId, out bool prev) || prev != nowChecked)
                        {
                            GatewayApiResult r = await _api.PutJsonAsync(
                                $"/api/v1/users/{Uri.EscapeDataString(username)}/entitlements/{Uri.EscapeDataString(appId)}",
                                new { user_id = userId, app_id = appId, has_access = nowChecked });
                            if (r.IsSuccess)
                            {
                                entOriginal[appId] = nowChecked;
                                updatedCount++;
                            }
                            else
                            {
                                firstError ??= DaemonGatewayClient.ExtractJsonField(r.BodyText, "error")
                                               ?? DaemonGatewayClient.ExtractJsonField(r.BodyText, "message")
                                               ?? $"HTTP {r.StatusCode}";
                                cb.IsChecked = prev;
                            }
                        }
                    }

                    if (firstError != null)
                    {
                        entStatusText.Text = $"RBAC update rejected: {firstError}";
                        entStatusText.Foreground = Brush.Parse("#ef4444");
                    }
                    else
                    {
                        entStatusText.Text = updatedCount > 0
                            ? $"Committed {updatedCount} RBAC entitlement change(s)."
                            : "No entitlement changes selected.";
                        entStatusText.Foreground = Brush.Parse("#10b981");
                    }
                    entStatusText.IsVisible = true;

                    await ReloadExtensionsAsync();
                    await RefreshAllComponentsAsync();
                }
                finally
                {
                    saveEntBtn.IsEnabled = true;
                }
            };

            root.Children.Add(saveEntBtn);
            root.Children.Add(entStatusText);
        }

        root.Children.Add(extensionsHost);

        modal.Content = new ScrollViewer { Margin = new Thickness(22), Content = root };
        _ = ReloadAvatarAsync();
        _ = ReloadExtensionsAsync();
        await modal.ShowDialog(dialogOwner);
    }

    private static Bitmap RenderQrBitmap(string payload)
    {
        using var generator = new QRCodeGenerator();
        using QRCodeData data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M);
        var pngQr = new PngByteQRCode(data);
        byte[] pngBytes = pngQr.GetGraphic(pixelsPerModule: 6);
        using var ms = new MemoryStream(pngBytes);
        return new Bitmap(ms);
    }

    private static Control BuildSingleQrTile(string label, Bitmap qrBitmap) =>
        new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children =
            {
                new TextBlock { Text = label, FontSize = 12, FontWeight = FontWeight.Bold, Foreground = Brushes.White, TextAlignment = TextAlignment.Center },
                new Border { Background = Brushes.White, Padding = new Thickness(8), CornerRadius = new CornerRadius(6), Child = new Image { Source = qrBitmap, Width = 210, Height = 210 } }
            }
        };

    private async Task<bool> ShowConfirmDialogAsync(string title, string message, Window? hostWindow = null)
    {
        bool confirmed = false;
        Window dialogOwner = hostWindow ?? _ownerWindow;
        var dlg = new Window
        {
            Title = title,
            Icon = _ownerWindow.Icon,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brush.Parse("#1e293b"),
            RequestedThemeVariant = ThemeVariant.Dark
        };

        var yesBtn = new Button { Content = "Confirm", Background = Brush.Parse("#dc2626"), Foreground = Brushes.White, FontWeight = FontWeight.Bold, Padding = new Thickness(16, 8) };
        var noBtn = new Button { Content = "Cancel", Background = Brush.Parse("#475569"), Foreground = Brushes.White, Padding = new Thickness(16, 8) };
        yesBtn.Click += (_, _) => { confirmed = true; dlg.Close(); };
        noBtn.Click += (_, _) => dlg.Close();

        dlg.Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 16,
            Children =
            {
                new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.Bold, Foreground = Brush.Parse("#d4af37") },
                new TextBlock { Text = message, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap },
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 10, Children = { noBtn, yesBtn } }
            }
        };

        await dlg.ShowDialog(dialogOwner);
        return confirmed;
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_OPERATOR_INSPECTOR_AND_CONFIRM_MODAL]
    // ==========================================================================

    private static IBrush ResolveButtonBrush(string styleClass) =>
        styleClass.ToLowerInvariant() switch
        {
            "danger"    => Brush.Parse("#dc2626"),
            "secondary" => Brush.Parse("#3f5bca"),
            "muted"     => Brush.Parse("#475569"),
            _           => Brush.Parse("#007b5f")
        };

    // ==========================================================================
    // [LANDMARK START: SECTION_ROW_MODAL_INTERPOLATION_HELPERS]
    // Pre-fills ActionForm modals from clicked DataGrid rows (CWE-20 JSON-safe)
    // ==========================================================================
    private static void SelectMatchingComboItem(ComboBox cb, IReadOnlyList<ComboBoxItem> items, string desiredValue)
    {
        if (items.Count == 0) return;
        if (!string.IsNullOrWhiteSpace(desiredValue))
        {
            for (int i = 0; i < items.Count; i++)
            {
                string tagStr = items[i].Tag?.ToString() ?? string.Empty;
                string contentStr = items[i].Content?.ToString() ?? string.Empty;
                if (tagStr.Equals(desiredValue, StringComparison.OrdinalIgnoreCase) ||
                    contentStr.Contains(desiredValue, StringComparison.OrdinalIgnoreCase))
                {
                    cb.SelectedIndex = i;
                    return;
                }
            }
        }
        cb.SelectedIndex = 0;
    }

    private static string InterpolatePlainRowText(string template, Dictionary<string, string> row)
    {
        if (string.IsNullOrEmpty(template) || !template.Contains('{')) return template;
        string result = template;
        foreach (var (k, v) in row)
        {
            result = result.Replace($"{{{k}}}", v, StringComparison.OrdinalIgnoreCase);
        }
        return result;
    }

    private static JsonElement InterpolateFormJsonForRow(
        JsonElement element,
        Dictionary<string, string> row,
        string fallbackRowKey)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            WriteInterpolatedNode(writer, element, propertyName: null, row, fallbackRowKey);
        }
        using JsonDocument doc = JsonDocument.Parse(ms.ToArray());
        return doc.RootElement.Clone();
    }

    private static void WriteInterpolatedNode(
        Utf8JsonWriter writer,
        JsonElement el,
        string? propertyName,
        Dictionary<string, string> row,
        string fallbackRowKey)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (JsonProperty prop in el.EnumerateObject())
                {
                    writer.WritePropertyName(prop.Name);
                    WriteInterpolatedNode(writer, prop.Value, prop.Name, row, fallbackRowKey);
                }
                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (JsonElement item in el.EnumerateArray())
                {
                    WriteInterpolatedNode(writer, item, null, row, fallbackRowKey);
                }
                writer.WriteEndArray();
                break;

            case JsonValueKind.String:
            {
                string raw = el.GetString() ?? string.Empty;
                bool isUrlProp = propertyName is "target" or "action" or "options_endpoint" or "source_endpoint";
                string resolved = isUrlProp
                    ? InterpolateRowTemplate(raw, row, fallbackRowKey)
                    : InterpolatePlainRowText(raw, row);
                writer.WriteStringValue(resolved);
                break;
            }

            default:
                el.WriteTo(writer);
                break;
        }
    }

    private async Task OpenInterpolatedRowFormModalAsync(
        JsonElement actionSpec,
        Dictionary<string, string> row,
        string rowKey,
        Window hostWin)
    {
        if (!actionSpec.TryGetProperty("form", out JsonElement rawForm) ||
            rawForm.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        string modalTitle = InterpolatePlainRowText(
            GetStr(actionSpec, "modal_title", GetStr(actionSpec, "label", "Configure Record")),
            row);

        JsonElement resolvedForm = InterpolateFormJsonForRow(rawForm, row, rowKey);

        var modal = new Window
        {
            Title = $"{modalTitle} | Cel-Tech-Serv Pty Ltd",
            Icon = _ownerWindow.Icon,
            Width = 640,
            MaxHeight = 820,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brush.Parse("#0f172a"),
            RequestedThemeVariant = ThemeVariant.Dark
        };

        Control modalBody = GetStr(resolvedForm, "type") == "ActionForm" &&
                            resolvedForm.TryGetProperty("properties", out JsonElement fp)
            ? BuildActionForm(fp, modal)
            : RenderComponent(resolvedForm);

        modal.Content = new ScrollViewer
        {
            Margin = new Thickness(20),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = modalBody
        };

        await modal.ShowDialog(hostWin);
        await RefreshAllComponentsAsync();
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_ROW_MODAL_INTERPOLATION_HELPERS]
    // ==========================================================================

    private static string InterpolateRowTemplate(string template, Dictionary<string, string> row, string fallbackRowKey)
    {
        string result = template;
        foreach (var (k, v) in row)
        {
            result = result.Replace($"{{{k}}}", Uri.EscapeDataString(v), StringComparison.OrdinalIgnoreCase);
        }
        if (result.Contains('{') && row.TryGetValue(fallbackRowKey, out string? rkVal))
        {
            int open = result.IndexOf('{');
            int close = result.IndexOf('}', open + 1);
            if (open >= 0 && close > open)
            {
                result = string.Concat(result.AsSpan(0, open), Uri.EscapeDataString(rkVal), result.AsSpan(close + 1));
            }
        }
        return result;
    }

    private static IEnumerable<JsonElement> EnumerateChildren(JsonElement node)
    {
        if (!node.TryGetProperty("children", out JsonElement ch))
        {
            yield break;
        }
        if (ch.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in ch.EnumerateArray())
            {
                yield return item;
            }
        }
        else if (ch.ValueKind == JsonValueKind.Object)
        {
            yield return ch;
        }
    }

    private static string FormatJsonScalar(JsonElement val, string format)
    {
        string raw = val.ValueKind switch
        {
            JsonValueKind.String => val.GetString() ?? string.Empty,
            JsonValueKind.Number => val.ToString(),
            JsonValueKind.True   => "true",
            JsonValueKind.False  => "false",
            JsonValueKind.Null   => string.Empty,
            _                    => val.ToString()
        };

        return format switch
        {
            "boolean"  => raw.Equals("true", StringComparison.OrdinalIgnoreCase) ? "Yes" : "No",
            "currency" => decimal.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal dec)
                ? $"${dec:N2}"
                : raw,
            "datetime" => DateTimeOffset.TryParse(raw, out DateTimeOffset dto)
                ? dto.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                : raw,
            "date"     => DateTimeOffset.TryParse(raw, out DateTimeOffset d)
                ? d.ToLocalTime().ToString("yyyy-MM-dd")
                : raw,
            _          => raw
        };
    }

    private static string GetStr(JsonElement obj, string key, string fallback = "") =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out JsonElement p) && p.ValueKind == JsonValueKind.String
            ? p.GetString() ?? fallback
            : fallback;

    // [LANDMARK START: SECTION_SAFE_JSON_NUMERIC_ACCESSORS]
    private static int GetInt(JsonElement obj, string key, int fallback = 0)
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

    private static double GetDouble(JsonElement obj, string key, double fallback = 0.0)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(key, out JsonElement p))
        {
            return fallback;
        }
        if (p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out double v))
        {
            return v;
        }
        if (p.ValueKind == JsonValueKind.String &&
            double.TryParse(p.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double sv))
        {
            return sv;
        }
        return fallback;
    }
    // [LANDMARK END: SECTION_SAFE_JSON_NUMERIC_ACCESSORS]

    private static bool GetBool(JsonElement obj, string key, bool fallback = false) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out JsonElement p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? p.GetBoolean()
            : fallback;
}
