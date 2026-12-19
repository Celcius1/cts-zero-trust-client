// ==============================================================================
// CTS ZERO TRUST ENGINE - TORN-OFF MULTI-MONITOR SDUI TAB WINDOW HOST
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using CTS.ZeroTrust.Core;

namespace CTS.ZeroTrust.UI;

// ==============================================================================
// [LANDMARK START: SECTION_FLOATING_TAB_WINDOW]
// Native OS window wrapper for undocked multi-monitor SDUI TabPanel instances
// ==============================================================================
public sealed class SduiFloatingTabWindow : Window
{
    private readonly WorkspaceWindowLayoutStore _layoutStore;
    private readonly string _appId;
    private readonly string _tabKey;
    private readonly Border _contentSlot;
    private readonly TextBlock _coordBadgeText;
    private readonly Action<Control?> _onManualRedockCallback;
    private readonly Action<KeyEventArgs>? _keyForwarder;

    private bool _trackingBoundsEnabled;
    private bool _isProgrammaticTeardown;
    private int _lastNormalX;
    private int _lastNormalY;
    private double _lastNormalWidth;
    private double _lastNormalHeight;

    public SduiFloatingTabWindow(
        Window mainOwner,
        WorkspaceWindowLayoutStore layoutStore,
        string appId,
        string appTitle,
        string tabKey,
        string tabTitle,
        SavedTabWindowPlacement initialPlacement,
        Control liveTabContent,
        Action<Control?> onManualRedockCallback,
        Action<KeyEventArgs>? keyForwarder = null)
    {
        _layoutStore = layoutStore;
        _appId = appId;
        _tabKey = tabKey;
        _onManualRedockCallback = onManualRedockCallback;
        _keyForwarder = keyForwarder;

        _lastNormalX = initialPlacement.X;
        _lastNormalY = initialPlacement.Y;
        _lastNormalWidth = initialPlacement.Width;
        _lastNormalHeight = initialPlacement.Height;

        Title = $"{tabTitle} — {appTitle} | Cel-Tech-Serv Pty Ltd";
        Icon = mainOwner.Icon;
        Background = Brush.Parse("#0f172a");
        RequestedThemeVariant = ThemeVariant.Dark;

        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = new PixelPoint(initialPlacement.X, initialPlacement.Y);
        Width = initialPlacement.Width;
        Height = initialPlacement.Height;
        MinWidth = 480;
        MinHeight = 360;

        // Top floating header strip with module context, live coordinate badge & Re-Dock button
        _coordBadgeText = new TextBlock
        {
            Text = $"X:{initialPlacement.X} Y:{initialPlacement.Y}",
            FontSize = 11,
            FontFamily = new FontFamily("Consolas, Monospace"),
            Foreground = Brush.Parse("#94a3b8"),
            VerticalAlignment = VerticalAlignment.Center
        };

        var redockBtn = new Button
        {
            Content = "↙ Re-Dock Tab",
            Background = Brush.Parse("#3f5bca"),
            Foreground = Brushes.White,
            FontWeight = FontWeight.Bold,
            FontSize = 12,
            Padding = new Thickness(12, 6)
        };
        redockBtn.Click += (_, _) => Close(); // Triggers normal manual re-dock path

        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*, Auto")
        };

        var leftInfo = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center
        };
        leftInfo.Children.Add(new TextBlock
        {
            Text = tabTitle,
            FontSize = 15,
            FontWeight = FontWeight.Bold,
            Foreground = Brush.Parse("#d4af37"),
            VerticalAlignment = VerticalAlignment.Center
        });
        leftInfo.Children.Add(new TextBlock
        {
            Text = $"•  {appTitle}",
            FontSize = 12,
            Foreground = Brush.Parse("#cbd5e1"),
            VerticalAlignment = VerticalAlignment.Center
        });

        var rightControls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        rightControls.Children.Add( new Border
        {
            Background = Brush.Parse("#1e293b"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 4),
            Child = _coordBadgeText
        });
        rightControls.Children.Add(redockBtn);

        Grid.SetColumn(leftInfo, 0);
        Grid.SetColumn(rightControls, 1);
        headerGrid.Children.Add(leftInfo);
        headerGrid.Children.Add(rightControls);

        var topBar = new Border
        {
            Background = Brush.Parse("#090e1a"),
            BorderBrush = Brush.Parse("#334155"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(16, 10),
            Child = headerGrid
        };

        _contentSlot = new Border
        {
            Padding = new Thickness(16, 8, 16, 16),
            Child = liveTabContent
        };

        var rootGrid = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto, *")
        };
        Grid.SetRow(topBar, 0);
        Grid.SetRow(_contentSlot, 1);
        rootGrid.Children.Add(topBar);
        rootGrid.Children.Add(_contentSlot);

        Content = rootGrid;

        Opened += (_, _) =>
        {
            // Re-assert target monitor position on X11/Win32 before optional Maximized promotion
            Position = new PixelPoint(initialPlacement.X, initialPlacement.Y);
            if (initialPlacement.IsMaximised)
            {
                WindowState = WindowState.Maximized;
            }

            _trackingBoundsEnabled = true;
            PersistCurrentGeometry();
        };

        PositionChanged += (_, _) =>
        {
            if (!_trackingBoundsEnabled || _isProgrammaticTeardown)
            {
                return;
            }
            PersistCurrentGeometry();
        };

        PropertyChanged += (_, e) =>
        {
            if (!_trackingBoundsEnabled || _isProgrammaticTeardown)
            {
                return;
            }
            if (e.Property == BoundsProperty || e.Property == WindowStateProperty)
            {
                PersistCurrentGeometry();
            }
        };

        KeyDown += (_, ke) => _keyForwarder?.Invoke(ke);

        Closing += (_, _) =>
        {
            _trackingBoundsEnabled = false;
            Control? detachedChild = _contentSlot.Child;
            _contentSlot.Child = null;

            if (!_isProgrammaticTeardown)
            {
                // Manual close ([X] or Re-Dock button): return live tab to MainWindow and mark docked
                _layoutStore.MarkTabDocked(_appId, _tabKey);
                _onManualRedockCallback(detachedChild);
            }
        };
    }

    /// <summary>
    /// Invoked during BACK TO APPS, LOGOUT, TTL expiry, or MainWindow exit so
    /// the window closes immediately WITHOUT clearing its saved multi-monitor slot.
    /// </summary>
    public void CloseForWorkspaceTeardown()
    {
        if (_isProgrammaticTeardown)
        {
            return;
        }

        _isProgrammaticTeardown = true;
        _trackingBoundsEnabled = false;
        _contentSlot.Child = null;
        Close();
    }

    private void PersistCurrentGeometry()
    {
        if (WindowState == WindowState.Minimized)
        {
            return;
        }

        bool isMax = WindowState == WindowState.Maximized;
        if (!isMax)
        {
            _lastNormalX = Position.X;
            _lastNormalY = Position.Y;
            if (Bounds.Width >= 320 && Bounds.Height >= 240)
            {
                _lastNormalWidth = Bounds.Width;
                _lastNormalHeight = Bounds.Height;
            }
        }
        else
        {
            // Keep monitor anchor current even if dragged & snapped-maximised onto another monitor
            _lastNormalX = Position.X;
            _lastNormalY = Position.Y;
        }

        _coordBadgeText.Text = isMax
            ? $"MAX @ X:{_lastNormalX} Y:{_lastNormalY}"
            : $"X:{_lastNormalX} Y:{_lastNormalY} ({(int)_lastNormalWidth}x{(int)_lastNormalHeight})";

        _layoutStore.SaveFloatingPlacement(
            _appId,
            _tabKey,
            _lastNormalX,
            _lastNormalY,
            _lastNormalWidth,
            _lastNormalHeight,
            isMax);
    }
}
// ==============================================================================
// [LANDMARK END: SECTION_FLOATING_TAB_WINDOW]
// ==============================================================================