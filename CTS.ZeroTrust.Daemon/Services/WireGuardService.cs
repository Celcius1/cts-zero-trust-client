// ==============================================================================
// CTS ZERO TRUST ENGINE - CROSS-PLATFORM WIREGUARD KERNEL/WINTUN DRIVER
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================
// ARCHITECTURE:
//   * Windows: P/Invokes wireguard.dll (WireGuardTurnOn / WireGuardTurnOff) +
//              wintun.dll and binds dynamic routes via ArgumentList (no shell).
//   * Linux:   Uses wg-quick or direct ip + wg fallback (Gentoo OpenRC ready).
//   * macOS:   Uses wg-quick over utun with 0600 ephemeral config in /var/run.
// Zero hardcoded subnets: AllowedIPs and OS routes are derived strictly from the
// authenticated .cai AssignedIP and GatewayInternalUrl.
// ==============================================================================

using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using CTS.ZeroTrust.Core;

namespace CTS.ZeroTrust.Daemon.Services;

public sealed class WireGuardTunnelSpec
{
    public string PrivateKeyBase64 { get; init; } = string.Empty;
    public string AssignedIp { get; init; } = string.Empty;
    public string ServerPublicKeyBase64 { get; init; } = string.Empty;
    public string ServerEndpoint { get; init; } = string.Empty;
    public string GatewayInternalUrl { get; init; } = string.Empty;
}

public sealed class WireGuardService : IAsyncDisposable
{
    private const string WindowsInterfaceName = "CTSSecureLink";
    private const string PosixInterfaceName = "cts0";

    private readonly ILogger<WireGuardService> _logger;
    private readonly SemaphoreSlim _tunnelLock = new(1, 1);

    private IntPtr _windowsTunnelHandle = IntPtr.Zero;
    private string? _posixActiveConfPath;
    private bool _posixUsedDirectIpFallback;
    private readonly List<string> _activeWindowsRouteDestinations = new();
    private string? _activeAssignedIp;

    public WireGuardService(ILogger<WireGuardService> logger)
    {
        _logger = logger;
    }

    public bool IsTunnelActive
    {
        get
        {
            if (OperatingSystem.IsWindows())
            {
                return _windowsTunnelHandle != IntPtr.Zero && IsNetworkAdapterUp(WindowsInterfaceName);
            }
            return !string.IsNullOrEmpty(_activeAssignedIp) && IsNetworkAdapterUp(PosixInterfaceName);
        }
    }

    public string? ActiveAssignedIp => _activeAssignedIp;

    private static class NativeWireGuardDll
    {
        [DllImport("wireguard.dll", EntryPoint = "WireGuardTurnOn", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        internal static extern IntPtr WireGuardTurnOn(string interfaceName, string confString);

        [DllImport("wireguard.dll", EntryPoint = "WireGuardTurnOff", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void WireGuardTurnOff(IntPtr handle);
    }

    /// <summary>
    /// Establishes or hot-swaps the Layer-3 WireGuard tunnel and verifies TCP
    /// reachability to the internal mTLS Gateway port before returning.
    /// </summary>
    public async Task<(bool Success, string? Error)> EstablishTunnelAsync(
        WireGuardTunnelSpec spec,
        CancellationToken ct = default)
    {
        // 1. Strict CWE-20 Validation of all tunnel parameters before touching OS networking
        string cleanIpStr = spec.AssignedIp.Split('/')[0].Trim();
        if (!IPAddress.TryParse(cleanIpStr, out IPAddress? vpnIp) || vpnIp.AddressFamily != AddressFamily.InterNetwork)
        {
            return (false, $"CWE-20 Rejection: Invalid IPv4 tunnel address '{spec.AssignedIp}'.");
        }
        if (!CtsValidate.IsValidWireGuardKey(spec.PrivateKeyBase64) ||
            !CtsValidate.IsValidWireGuardKey(spec.ServerPublicKeyBase64))
        {
            return (false, "CWE-20 Rejection: Invalid Curve25519 WireGuard key format.");
        }
        if (!Uri.TryCreate(spec.GatewayInternalUrl, UriKind.Absolute, out Uri? gwUri) ||
            !IPAddress.TryParse(gwUri.Host, out IPAddress? gatewayIp) ||
            gatewayIp.AddressFamily != AddressFamily.InterNetwork)
        {
            return (false, $"CWE-20 Rejection: GatewayInternalUrl must target an internal IPv4 host ('{spec.GatewayInternalUrl}').");
        }

        string? resolvedEndpoint = await ResolveEndpointToNumericIpv4Async(spec.ServerEndpoint, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(resolvedEndpoint))
        {
            return (false, $"Failed resolving WireGuard endpoint '{spec.ServerEndpoint}' to an IPv4 address.");
        }

        // Derive least-privilege routes dynamically from AssignedIp (/24) and GatewayInternalUrl (/32)
        byte[] octets = vpnIp.GetAddressBytes();
        string vpnSubnetBase = $"{octets[0]}.{octets[1]}.{octets[2]}.0";
        string gatewayHostIp = gatewayIp.ToString();
        int gatewayPort = gwUri.Port > 0 ? gwUri.Port : 8443;

        string allowedIps = $"{vpnSubnetBase}/24, {gatewayHostIp}/32";

        await _tunnelLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await TearDownInternalLockedAsync(ct).ConfigureAwait(false);

            bool broughtUp = OperatingSystem.IsWindows()
                ? await BringUpWindowsWintunLockedAsync(spec.PrivateKeyBase64, cleanIpStr, vpnSubnetBase, gatewayHostIp, spec.ServerPublicKeyBase64, resolvedEndpoint, allowedIps, ct).ConfigureAwait(false)
                : await BringUpPosixWireGuardLockedAsync(spec.PrivateKeyBase64, cleanIpStr, vpnSubnetBase, gatewayHostIp, spec.ServerPublicKeyBase64, resolvedEndpoint, allowedIps, ct).ConfigureAwait(false);

            if (!broughtUp)
            {
                return (false, "OS WireGuard driver failed to bring up tunnel interface.");
            }

            // Active TCP socket readiness probe to internal mTLS port (replaces fixed 7s UI sleep)
            CtsDiagnostics.Trace("CTS-VPN", $"Probing internal mTLS listener TCP reachability at {gatewayHostIp}:{gatewayPort}...");
            bool reachable = await ProbeTcpPortReachableAsync(gatewayIp, gatewayPort, timeoutSeconds: 12, ct).ConfigureAwait(false);
            if (!reachable)
            {
                _logger.LogWarning("[CTS-VPN] Tunnel interface is UP, but {Host}:{Port} did not answer TCP SYN within 12s.", gatewayHostIp, gatewayPort);
                await TearDownInternalLockedAsync(ct).ConfigureAwait(false);
                return (false, $"WireGuard handshake or routing timed out reaching {gatewayHostIp}:{gatewayPort}.");
            }

            _activeAssignedIp = cleanIpStr;
            _logger.LogInformation("[CTS-VPN] WireGuard tunnel operational at {VpnIp} -> {GatewayIp}:{Port}.", cleanIpStr, gatewayHostIp, gatewayPort);
            return (true, null);
        }
        finally
        {
            _tunnelLock.Release();
        }
    }

    public async Task TearDownAsync(CancellationToken ct = default)
    {
        await _tunnelLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await TearDownInternalLockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _tunnelLock.Release();
        }
    }

    // --------------------------------------------------------------------------
    // WINDOWS WINTUN + WIREGUARD.DLL IMPLEMENTATION
    // --------------------------------------------------------------------------
    private async Task<bool> BringUpWindowsWintunLockedAsync(
        string privateKey,
        string vpnIp,
        string vpnSubnetBase,
        string gatewayHostIp,
        string serverPubKey,
        string resolvedEndpoint,
        string allowedIps,
        CancellationToken ct)
    {
        var conf = new StringBuilder();
        conf.Append("[Interface]\n");
        conf.Append($"PrivateKey = {privateKey}\n");
        conf.Append($"Address = {vpnIp}/32\n\n");
        conf.Append("[Peer]\n");
        conf.Append($"PublicKey = {serverPubKey}\n");
        conf.Append($"AllowedIPs = {allowedIps}\n");
        conf.Append($"Endpoint = {resolvedEndpoint}\n");
        conf.Append("PersistentKeepalive = 25\n");

        CtsDiagnostics.Trace("CTS-VPN-WIN", $"Invoking wireguard.dll WireGuardTurnOn('{WindowsInterfaceName}')...");
        _windowsTunnelHandle = NativeWireGuardDll.WireGuardTurnOn(WindowsInterfaceName, conf.ToString());
        if (_windowsTunnelHandle == IntPtr.Zero)
        {
            _logger.LogError("[CTS-VPN] wireguard.dll returned IntPtr.Zero. Ensure Daemon is running as Administrator/SYSTEM.");
            return false;
        }

        // Poll every 250ms for Wintun virtual adapter readiness (up to 10s)
        int ifaceIndex = -1;
        for (int attempt = 0; attempt < 40; attempt++)
        {
            ifaceIndex = GetIpv4InterfaceIndex(WindowsInterfaceName);
            if (ifaceIndex >= 0)
            {
                break;
            }
            await Task.Delay(250, ct).ConfigureAwait(false);
        }

        if (ifaceIndex < 0)
        {
            _logger.LogError("[CTS-VPN] Wintun interface '{Iface}' failed to reach OperationalStatus.Up.", WindowsInterfaceName);
            return false;
        }

        // Bind static IPv4 address via ArgumentList (zero shell interpolation)
        await RunProcessSafeAsync("netsh", new[]
        {
            "interface", "ipv4", "set", "address",
            $"name={WindowsInterfaceName}", "static", vpnIp, "255.255.255.0"
        }, ct).ConfigureAwait(false);

        await Task.Delay(750, ct).ConfigureAwait(false);
        ifaceIndex = GetIpv4InterfaceIndex(WindowsInterfaceName);
        if (ifaceIndex < 0)
        {
            return false;
        }

        // Bind least-privilege routes strictly to the Wintun Interface Index
        await RunProcessSafeAsync("route", new[]
        {
            "add", vpnSubnetBase, "mask", "255.255.255.0", vpnIp, "metric", "1", "IF", ifaceIndex.ToString()
        }, ct).ConfigureAwait(false);
        _activeWindowsRouteDestinations.Add(vpnSubnetBase);

        if (!gatewayHostIp.StartsWith(vpnSubnetBase[..^1], StringComparison.Ordinal))
        {
            await RunProcessSafeAsync("route", new[]
            {
                "add", gatewayHostIp, "mask", "255.255.255.255", vpnIp, "metric", "1", "IF", ifaceIndex.ToString()
            }, ct).ConfigureAwait(false);
            _activeWindowsRouteDestinations.Add(gatewayHostIp);
        }

        return true;
    }

    // --------------------------------------------------------------------------
    // LINUX (GENTOO / UBUNTU) & MACOS IMPLEMENTATION
    // --------------------------------------------------------------------------
    private async Task<bool> BringUpPosixWireGuardLockedAsync(
        string privateKey,
        string vpnIp,
        string vpnSubnetBase,
        string gatewayHostIp,
        string serverPubKey,
        string resolvedEndpoint,
        string allowedIps,
        CancellationToken ct)
    {
        string runDir = OperatingSystem.IsMacOS() ? "/var/run/cts-zte" : "/run/cts-zte";
        Directory.CreateDirectory(runDir);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(runDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                         UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                                         UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        string wgQuickConfPath = Path.Combine(runDir, $"{PosixInterfaceName}.conf");

        var fullConf = new StringBuilder();
        fullConf.Append("[Interface]\n");
        fullConf.Append($"PrivateKey = {privateKey}\n");
        fullConf.Append($"Address = {vpnIp}/24\n\n");
        fullConf.Append("[Peer]\n");
        fullConf.Append($"PublicKey = {serverPubKey}\n");
        fullConf.Append($"AllowedIPs = {allowedIps}\n");
        fullConf.Append($"Endpoint = {resolvedEndpoint}\n");
        fullConf.Append("PersistentKeepalive = 25\n");

        await WritePosixMode0600Async(wgQuickConfPath, fullConf.ToString(), ct).ConfigureAwait(false);

        string? wgQuickBin = FindExecutable(new[] { "/usr/bin/wg-quick", "/bin/wg-quick", "/opt/homebrew/bin/wg-quick", "/usr/local/bin/wg-quick" });
        if (wgQuickBin != null)
        {
            int rc = await RunProcessSafeAsync(wgQuickBin, new[] { "up", wgQuickConfPath }, ct).ConfigureAwait(false);
            if (rc == 0)
            {
                _posixActiveConfPath = wgQuickConfPath;
                _posixUsedDirectIpFallback = false;
                return true;
            }
        }

        // Gentoo Linux direct kernel netlink fallback using ip + wg (when wg-quick is absent)
        if (OperatingSystem.IsLinux())
        {
            CtsDiagnostics.Trace("CTS-VPN-LINUX", "Falling back to direct ip + wg interface setup on Linux...");
            string strippedConfPath = Path.Combine(runDir, $"{PosixInterfaceName}.stripped.conf");
            var stripped = new StringBuilder();
            stripped.Append("[Interface]\n");
            stripped.Append($"PrivateKey = {privateKey}\n\n");
            stripped.Append("[Peer]\n");
            stripped.Append($"PublicKey = {serverPubKey}\n");
            stripped.Append($"AllowedIPs = {allowedIps}\n");
            stripped.Append($"Endpoint = {resolvedEndpoint}\n");
            stripped.Append("PersistentKeepalive = 25\n");

            await WritePosixMode0600Async(strippedConfPath, stripped.ToString(), ct).ConfigureAwait(false);

            try
            {
                string ipBin = FindExecutable(new[] { "/sbin/ip", "/usr/sbin/ip", "/bin/ip", "/usr/bin/ip" }) ?? "ip";
                string wgBin = FindExecutable(new[] { "/usr/bin/wg", "/bin/wg" }) ?? "wg";

                if (await RunProcessSafeAsync(ipBin, new[] { "link", "add", "dev", PosixInterfaceName, "type", "wireguard" }, ct).ConfigureAwait(false) != 0)
                {
                    return false;
                }
                if (await RunProcessSafeAsync(wgBin, new[] { "setconf", PosixInterfaceName, strippedConfPath }, ct).ConfigureAwait(false) != 0)
                {
                    await RunProcessSafeAsync(ipBin, new[] { "link", "del", "dev", PosixInterfaceName }, ct).ConfigureAwait(false);
                    return false;
                }
                await RunProcessSafeAsync(ipBin, new[] { "address", "add", $"{vpnIp}/24", "dev", PosixInterfaceName }, ct).ConfigureAwait(false);
                await RunProcessSafeAsync(ipBin, new[] { "link", "set", "mtu", "1420", "up", "dev", PosixInterfaceName }, ct).ConfigureAwait(false);
                await RunProcessSafeAsync(ipBin, new[] { "route", "replace", $"{vpnSubnetBase}/24", "dev", PosixInterfaceName }, ct).ConfigureAwait(false);
                await RunProcessSafeAsync(ipBin, new[] { "route", "replace", $"{gatewayHostIp}/32", "dev", PosixInterfaceName }, ct).ConfigureAwait(false);

                _posixActiveConfPath = wgQuickConfPath;
                _posixUsedDirectIpFallback = true;
                return true;
            }
            finally
            {
                if (File.Exists(strippedConfPath))
                {
                    File.Delete(strippedConfPath);
                }
            }
        }

        return false;
    }

    private async Task TearDownInternalLockedAsync(CancellationToken ct)
    {
        _activeAssignedIp = null;

        if (OperatingSystem.IsWindows())
        {
            if (_windowsTunnelHandle != IntPtr.Zero)
            {
                CtsDiagnostics.Trace("CTS-VPN-WIN", "Tearing down Wintun handle & dynamic routes...");
                NativeWireGuardDll.WireGuardTurnOff(_windowsTunnelHandle);
                _windowsTunnelHandle = IntPtr.Zero;
            }

            foreach (string dest in _activeWindowsRouteDestinations)
            {
                await RunProcessSafeAsync("route", new[] { "delete", dest }, ct).ConfigureAwait(false);
            }
            _activeWindowsRouteDestinations.Clear();
        }
        else
        {
            if (!string.IsNullOrEmpty(_posixActiveConfPath))
            {
                if (!_posixUsedDirectIpFallback)
                {
                    string? wgQuickBin = FindExecutable(new[] { "/usr/bin/wg-quick", "/bin/wg-quick", "/opt/homebrew/bin/wg-quick", "/usr/local/bin/wg-quick" });
                    if (wgQuickBin != null && File.Exists(_posixActiveConfPath))
                    {
                        await RunProcessSafeAsync(wgQuickBin, new[] { "down", _posixActiveConfPath }, ct).ConfigureAwait(false);
                    }
                }

                if (File.Exists(_posixActiveConfPath))
                {
                    File.Delete(_posixActiveConfPath);
                }
                _posixActiveConfPath = null;
            }

            // Sweep any orphaned Linux cts0 kernel interface left behind by an unclean prior exit
            if (OperatingSystem.IsLinux() && Directory.Exists($"/sys/class/net/{PosixInterfaceName}"))
            {
                CtsDiagnostics.Info("CTS-VPN-LINUX", $"Removing orphaned kernel interface '{PosixInterfaceName}' before tunnel bring-up...");
                string ipBin = FindExecutable(new[] { "/sbin/ip", "/usr/sbin/ip", "/bin/ip", "/usr/bin/ip" }) ?? "ip";
                await RunProcessSafeAsync(ipBin, new[] { "link", "del", "dev", PosixInterfaceName }, ct).ConfigureAwait(false);
            }
        }
    }

    // --------------------------------------------------------------------------
    // NETWORK & PROCESS HELPERS
    // --------------------------------------------------------------------------
    private static async Task<string?> ResolveEndpointToNumericIpv4Async(string rawEndpoint, CancellationToken ct)
    {
        int colonIdx = rawEndpoint.LastIndexOf(':');
        if (colonIdx <= 0 || colonIdx + 1 >= rawEndpoint.Length)
        {
            return null;
        }

        string hostPart = rawEndpoint[..colonIdx].Trim();
        string portPart = rawEndpoint[(colonIdx + 1)..].Trim();
        if (!int.TryParse(portPart, out int port) || port < 1 || port > 65535)
        {
            return null;
        }

        if (IPAddress.TryParse(hostPart, out IPAddress? parsedIp) && parsedIp.AddressFamily == AddressFamily.InterNetwork)
        {
            return $"{parsedIp}:{port}";
        }

        try
        {
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(hostPart, ct).ConfigureAwait(false);
            IPAddress? ipv4 = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            return ipv4 != null ? $"{ipv4}:{port}" : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsNetworkAdapterUp(string interfaceName)
    {
        foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.Name.Equals(interfaceName, StringComparison.OrdinalIgnoreCase) &&
                ni.OperationalStatus == OperationalStatus.Up)
            {
                return true;
            }
        }
        return false;
    }

    private static int GetIpv4InterfaceIndex(string interfaceName)
    {
        foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.Name.Equals(interfaceName, StringComparison.OrdinalIgnoreCase) &&
                ni.OperationalStatus == OperationalStatus.Up)
            {
                try
                {
                    return ni.GetIPProperties().GetIPv4Properties().Index;
                }
                catch
                {
                    return -1;
                }
            }
        }
        return -1;
    }

    private static async Task<bool> ProbeTcpPortReachableAsync(IPAddress targetIp, int port, int timeoutSeconds, CancellationToken ct)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            try
            {
                using var tcp = new TcpClient(AddressFamily.InterNetwork);
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attemptCts.CancelAfter(1200);
                await tcp.ConnectAsync(targetIp, port, attemptCts.Token).ConfigureAwait(false);
                return true;
            }
            catch
            {
                await Task.Delay(300, ct).ConfigureAwait(false);
            }
        }
        return false;
    }

    private async Task<int> RunProcessSafeAsync(string fileName, IReadOnlyList<string> args, CancellationToken ct)
    {
        CtsDiagnostics.Trace("CTS-EXEC", $"{fileName} {string.Join(' ', args)}");
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var proc = Process.Start(psi);
        if (proc == null)
        {
            return -1;
        }
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        return proc.ExitCode;
    }

    private static string? FindExecutable(IEnumerable<string> candidates) =>
        candidates.FirstOrDefault(File.Exists);

    private static async Task WritePosixMode0600Async(string path, string content, CancellationToken ct)
    {
        var opts = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None
        };
        if (!OperatingSystem.IsWindows())
        {
            opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        byte[] bytes = Encoding.UTF8.GetBytes(content);
        await using var fs = new FileStream(path, opts);
        await fs.WriteAsync(bytes.AsMemory(), ct).ConfigureAwait(false);
        await fs.FlushAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await TearDownAsync().ConfigureAwait(false);
        _tunnelLock.Dispose();
    }
}