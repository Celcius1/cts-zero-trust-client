// ==============================================================================
// CTS ZERO TRUST ENGINE - AVALONIA DESKTOP ENTRY POINT
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// ==============================================================================

using System;
using Avalonia;

namespace CTS.ZeroTrust.UI;

// ==============================================================================
// [LANDMARK START: SECTION_UI_PROGRAM_ENTRYPOINT]
// Initialises Xlib thread safety for Host LibVLC prior to Avalonia X11 boot
// ==============================================================================
class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        HostVlcEngine.InitialisePosixX11ThreadsIfRequired();

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            HostVlcEngine.Shutdown();
        }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
// ==============================================================================
// [LANDMARK END: SECTION_UI_PROGRAM_ENTRYPOINT]
// ==============================================================================