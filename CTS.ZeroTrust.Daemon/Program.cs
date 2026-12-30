// ==============================================================================
// CTS ZERO TRUST ENGINE - PRIVILEGED DAEMON & HEADLESS OSSC BOOTSTRAP HOST
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================

using System.IO;
using System.Security.Cryptography;
using System.Text;
using CTS.ZeroTrust.Core;
using CTS.ZeroTrust.Daemon;
using CTS.ZeroTrust.Daemon.Services;

// Built-in ZTE Session-1+ Worker Mode (spawned by Session-0 LocalSystem Windows Service)
if (OperatingSystem.IsWindows() && args.Length >= 2 && args[0] == "--zte-session-worker")
{
    Environment.Exit(EndpointNativeShim.RunWindowsSessionWorkerEntry(args));
    return;
}

CaiCrypto.EnsureInitialised();

// ==============================================================================
// [LANDMARK START: SECTION_1_HEADLESS_CLI_DISPATCHER]
// Headless server CLI commands (--help, --status, --adopt-cai) for OSSC nodes
// ==============================================================================
if (args.Length >= 1)
{
    string cmd = args[0].Trim();

    if (cmd.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
        cmd.Equals("-h", StringComparison.OrdinalIgnoreCase))
    {
        PrintCliBanner();
        return;
    }

    if (cmd.Equals("--status", StringComparison.OrdinalIgnoreCase))
    {
        Environment.ExitCode = await RunHeadlessStatusProbeAsync();
        return;
    }

    if (cmd.Equals("--adopt-cai", StringComparison.OrdinalIgnoreCase))
    {
        Environment.ExitCode = await RunHeadlessCaiAdoptionAsync(args);
        return;
    }

    if (cmd.Equals("--unlock-vault", StringComparison.OrdinalIgnoreCase))
    {
        Environment.ExitCode = await RunHeadlessVaultUnlockAsync(args);
        return;
    }
}
// ==============================================================================
// [LANDMARK END: SECTION_1_HEADLESS_CLI_DISPATCHER]
// ==============================================================================

// ==============================================================================
// [LANDMARK START: SECTION_2_BACKGROUND_SERVICE_HOST]
// Standard Windows Service (SYSTEM), Gentoo OpenRC daemon, or launchd host
// ==============================================================================
IHostBuilder builder = Host.CreateDefaultBuilder(args);

if (OperatingSystem.IsWindows())
{
    builder.UseWindowsService(options =>
    {
        options.ServiceName = "CTS Zero Trust Engine Daemon";
    });
}

IHost host = builder
    .ConfigureServices(services =>
    {
        services.AddSingleton<MachineVaultService>();
        services.AddSingleton<WireGuardService>();
        services.AddSingleton<MtlsGatewayService>();
        services.AddSingleton<EndpointSessionBrokerService>();
        services.AddSingleton<EndpointTelemetryService>();
        services.AddSingleton<LocalMediaRelayService>();

        services.AddHostedService(sp => sp.GetRequiredService<LocalMediaRelayService>());
        services.AddHostedService(sp => sp.GetRequiredService<EndpointTelemetryService>());
        services.AddHostedService<Worker>();
    })
    .Build();

await host.RunAsync();
// ==============================================================================
// [LANDMARK END: SECTION_2_BACKGROUND_SERVICE_HOST]
// ==============================================================================

// ==============================================================================
// [LANDMARK START: SECTION_3_HEADLESS_OSSC_ROUTINES]
// IPC-first adoption, offline vault fallback, zero-wipe scrub, and status output
// ==============================================================================
static void PrintCliBanner()
{
    Console.WriteLine("==========================================================================");
    Console.WriteLine(" Cel-Tech-Serv Pty Ltd — CTS Zero Trust Engine Privileged Daemon CLI");
    Console.WriteLine(" Licence: GNU Affero General Public License v3.0 or later (AGPL-3.0)");
    Console.WriteLine("==========================================================================");
    Console.WriteLine("Usage:");
    Console.WriteLine("  CTS.ZeroTrust.Daemon                       Run background daemon / service");
    Console.WriteLine("  CTS.ZeroTrust.Daemon --status              Display vault, VPN & mux status");
    Console.WriteLine("  CTS.ZeroTrust.Daemon --adopt-cai <file> [--name <label>] [--pin-stdin]");
    Console.WriteLine("                                             Adopt .cai & pin hardware node");
    Console.WriteLine("  CTS.ZeroTrust.Daemon --unlock-vault <token> [--decommission]");
    Console.WriteLine("                                             Verify Ed25519 token & unlock/wipe");
}

static async Task<int> RunHeadlessStatusProbeAsync()
{
    CtsDiagnostics.Trace("CTS-CLI", "Probing running Cel-Tech-Serv Zero Trust Daemon via local IPC...");
    PrintCliBanner();

    try
    {
        DaemonIpcResponse live = await DaemonIpcTransport.SendToDaemonAsync(
            new DaemonIpcRequest { Operation = DaemonIpcOp.GetEndpointStatus },
            timeoutMs: 4_000);

        if (!live.Success)
        {
            throw new IOException(live.ErrorMessage ?? "Privileged Daemon socket is not active.");
        }

        Console.WriteLine($"Daemon Service IPC  : ONLINE");
        Console.WriteLine($"Endpoint Provisioned: {(live.IsMachineProvisioned ? "YES (Immutably Server-Pinned)" : "NO (Awaiting --adopt-cai)")}");
        if (live.IsMachineProvisioned)
        {
            Console.WriteLine($"Machine Name        : {live.MachineName}");
            Console.WriteLine($"Device ID           : {live.DeviceId}");
            Console.WriteLine($"Assigned VPN IP     : {live.AssignedVpnIp}");
            Console.WriteLine($"WireGuard Tunnel    : {(live.IsTunnelActive ? "ACTIVE & ROUTING" : "STANDBY / RECONNECTING")}");
            Console.WriteLine($"Pinned Gateway URL  : {live.LockedGatewayUrl}");
            Console.WriteLine($"Pinned Root CA Hash : {live.LockedRootCaSha256}");
            Console.WriteLine($"Vault Anti-Tamper   : Schema v{live.VaultSchemaVersion} (Gen #{live.VaultGeneration} | " +
                              $"Ed25519 Pin={(live.IsAuthorityPinned ? "VERIFIED" : "UPGRADING")} | " +
                              $"KernelLock={(live.IsKernelImmutableLocked ? "ACTIVE" : "ACL-ONLY")})");
            if (!string.IsNullOrWhiteSpace(live.DecommissionUnlockedUntilUtc))
            {
                Console.WriteLine($"Decommission Window : OPEN UNTIL {live.DecommissionUnlockedUntilUtc}");
            }
            Console.WriteLine($"Endpoint Telemetry  : {live.EndpointStatusSummary ?? (live.EndpointAgentConnected ? "Connected" : "Standby")}");
            Console.WriteLine($"Enrolled Identities : {live.EnrolledOperators.Count}");
        }
        return 0;
    }
    catch (Exception ex)
    {
        CtsDiagnostics.Trace("CTS-CLI", $"Live IPC unavailable ({ex.Message}); checking local vault offline...");
        Console.WriteLine("Daemon Service IPC  : OFFLINE (Service not running)");

        try
        {
            var vaultSvc = new MachineVaultService();
            MachineVaultState? offlineVault = await vaultSvc.GetStateAsync();
            if (offlineVault == null)
            {
                Console.WriteLine("Endpoint Provisioned: NO (Unprovisioned)");
            }
            else
            {
                Console.WriteLine("Endpoint Provisioned: YES (Offline Vault Present)");
                Console.WriteLine($"Machine Name        : {offlineVault.MachineName}");
                Console.WriteLine($"Device ID           : {offlineVault.DeviceId}");
                Console.WriteLine($"Assigned VPN IP     : {offlineVault.AssignedVpnIp}");
                Console.WriteLine($"Pinned Gateway URL  : {offlineVault.PinnedGatewayInternalUrl}");
                Console.WriteLine($"Pinned Root CA Hash : {offlineVault.PinnedRootCaSha256}");
            }
        }
        catch (Exception vex)
        {
            Console.WriteLine($"Offline Vault Check : Requires Administrator / root privileges ({vex.Message})");
        }
        return 1;
    }
}

static async Task<int> RunHeadlessCaiAdoptionAsync(string[] cliArgs)
{
    if (cliArgs.Length < 2 || string.IsNullOrWhiteSpace(cliArgs[1]))
    {
        Console.Error.WriteLine("[CTS-OSSC] ERROR: Missing path to .cai file.");
        PrintCliBanner();
        return 1;
    }

    string caiPath = Path.GetFullPath(cliArgs[1]);
    if (!File.Exists(caiPath))
    {
        Console.Error.WriteLine($"[CTS-OSSC] ERROR: .cai file not found at '{caiPath}'.");
        return 1;
    }

    string displayLabel = Environment.MachineName;
    bool usePinStdin = Console.IsInputRedirected;

    for (int i = 2; i < cliArgs.Length; i++)
    {
        if (cliArgs[i].Equals("--pin-stdin", StringComparison.OrdinalIgnoreCase))
        {
            usePinStdin = true;
        }
        else if (cliArgs[i].Equals("--name", StringComparison.OrdinalIgnoreCase) && i + 1 < cliArgs.Length)
        {
            displayLabel = cliArgs[++i].Trim();
        }
    }

    string secret;
    if (usePinStdin)
    {
        CtsDiagnostics.Trace("CTS-CLI", "Reading .cai unlock secret from standard input (--pin-stdin).");
        secret = (await Console.In.ReadLineAsync() ?? string.Empty).Trim();
    }
    else
    {
        Console.Write("[Cel-Tech-Serv ZTE] Enter .cai Unlock PIN / Password: ");
        secret = ReadMaskedConsoleLine().Trim();
        Console.WriteLine();
    }

    if (!CtsValidate.IsValidSecretBounds(secret))
    {
        Console.Error.WriteLine("[CTS-OSSC] CWE-20 Rejection: Unlock PIN/password must be between 6 and 128 characters.");
        return 1;
    }

    string rawCai = (await File.ReadAllTextAsync(caiPath)).Trim();
    DaemonIpcResponse? result = null;
    bool adoptedViaRunningDaemon = false;

    // 1. Prefer delegating adoption to the running background Daemon via IPC so
    //    there is no Wintun / cts0 interface clash and the live vault stays hot.
    try
    {
        DaemonIpcResponse ping = await DaemonIpcTransport.SendToDaemonAsync(
            new DaemonIpcRequest { Operation = DaemonIpcOp.GetVaultStatus },
            timeoutMs: 2_500);

        if (ping.Success)
        {
            Console.WriteLine("[CTS-OSSC] Connected to running Cel-Tech-Serv Daemon; executing live CSR handover...");
            CtsDiagnostics.Trace("CTS-CLI", "Delegating AdoptCai operation over local IPC to active Daemon service.");

            result = await DaemonIpcTransport.SendToDaemonAsync(
                new DaemonIpcRequest
                {
                    Operation = DaemonIpcOp.AdoptCai,
                    CaiBase64Payload = rawCai,
                    UnlockSecret = secret,
                    OperatorDisplayName = displayLabel
                },
                timeoutMs: 45_000);

            adoptedViaRunningDaemon = true;
        }
    }
    catch (Exception ipcEx)
    {
        CtsDiagnostics.Trace("CTS-CLI", $"Running Daemon not reachable via IPC ({ipcEx.Message}); falling back to standalone handover.");
    }

    // 2. Fallback: execute standalone handover in-process if the service is currently stopped
    if (result == null)
    {
        Console.WriteLine("[CTS-OSSC] Daemon service is stopped; executing standalone elevated CSR handover...");
        using ILoggerFactory loggerFactory = LoggerFactory.Create(b => b.AddConsole());
        var vaultSvc = new MachineVaultService();
        await using var wgSvc = new WireGuardService(loggerFactory.CreateLogger<WireGuardService>());
        using var mtlsSvc = new MtlsGatewayService(loggerFactory.CreateLogger<MtlsGatewayService>(), vaultSvc, wgSvc);

        result = await mtlsSvc.AdoptOrEnrolCaiAsync(rawCai, secret, displayLabel);
        await wgSvc.TearDownAsync();
    }

    if (!result.Success)
    {
        Console.Error.WriteLine($"[CTS-OSSC] ADOPTION FAILED: {result.ErrorMessage}");
        return 2;
    }

    // 3. Zero-wipe and unlink the consumed .cai file so no secret remains on disk
    try
    {
        long fileLen = Math.Max(new FileInfo(caiPath).Length, Encoding.UTF8.GetByteCount(rawCai));
        byte[] zeros = new byte[Math.Max(fileLen, 64)];
        await File.WriteAllBytesAsync(caiPath, zeros);
        File.Delete(caiPath);
        CtsDiagnostics.Info("CTS-OSSC", $"Zero-wiped and deleted consumed .cai file at '{caiPath}'.");
    }
    catch (Exception scrubEx)
    {
        Console.Error.WriteLine($"[CTS-OSSC] WARNING: Vault sealed, but failed deleting '{caiPath}': {scrubEx.Message}");
    }

    Console.WriteLine("--------------------------------------------------------------------------");
    Console.WriteLine($"[CTS-OSSC] SUCCESS: Endpoint '{result.MachineName}' locked to Cel-Tech-Serv ZTE.");
    Console.WriteLine($"[CTS-OSSC] DeviceID          : {result.DeviceId}");
    Console.WriteLine($"[CTS-OSSC] Assigned VPN IP   : {result.AssignedVpnIp}");
    Console.WriteLine($"[CTS-OSSC] Pinned Root CA    : {result.LockedRootCaSha256}");
    Console.WriteLine($"[CTS-OSSC] Tunnel Mode       : {(adoptedViaRunningDaemon ? "ACTIVE IN BACKGROUND SERVICE" : "SEALED (Start service to connect)")}");
    Console.WriteLine("--------------------------------------------------------------------------");
    return 0;
}

static async Task<int> RunHeadlessVaultUnlockAsync(string[] cliArgs)
{
    if (cliArgs.Length < 2 || string.IsNullOrWhiteSpace(cliArgs[1]))
    {
        Console.Error.WriteLine("[CTS-VAULT] ERROR: Missing signed Ed25519 CTSU4 unlock token.");
        PrintCliBanner();
        return 1;
    }

    string rawToken = cliArgs[1].Trim();
    bool wipeNow = cliArgs.Skip(2).Any(a => a.Equals("--decommission", StringComparison.OrdinalIgnoreCase));

    try
    {
        DaemonIpcResponse ipcResp = await DaemonIpcTransport.SendToDaemonAsync(
            new DaemonIpcRequest
            {
                Operation = DaemonIpcOp.UnlockVault,
                UnlockToken = rawToken,
                DecommissionWipe = wipeNow
            },
            timeoutMs: 15_000);

        if (!ipcResp.Success)
        {
            Console.Error.WriteLine($"[CTS-VAULT] UNLOCK REJECTED: {ipcResp.ErrorMessage}");
            return 2;
        }

        Console.WriteLine($"[CTS-VAULT] SUCCESS: {ipcResp.ErrorMessage}");
        return 0;
    }
    catch
    {
        using var vaultSvc = new MachineVaultService();
        var (ok, msg) = await vaultSvc.UnlockOrDecommissionVaultAsync(rawToken, wipeNow);
        if (!ok)
        {
            Console.Error.WriteLine($"[CTS-VAULT] OFFLINE UNLOCK REJECTED: {msg}");
            return 2;
        }

        Console.WriteLine($"[CTS-VAULT] OFFLINE SUCCESS: {msg}");
        return 0;
    }
}

static string ReadMaskedConsoleLine()
{
    var sb = new StringBuilder();
    while (true)
    {
        ConsoleKeyInfo key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter)
        {
            break;
        }
        if (key.Key == ConsoleKey.Backspace)
        {
            if (sb.Length > 0)
            {
                sb.Length -= 1;
            }
        }
        else if (!char.IsControl(key.KeyChar))
        {
            sb.Append(key.KeyChar);
        }
    }
    return sb.ToString();
}
// ==============================================================================
// [LANDMARK END: SECTION_3_HEADLESS_OSSC_ROUTINES]
// ==============================================================================