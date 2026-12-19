// ==============================================================================
// CTS ZERO TRUST ENGINE - OPEN SOURCE SECURE CENTRAL (OSSC) AGENT HOST
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================

using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using CTS.ZeroTrust.Core;

namespace CTS.ZeroTrust.Daemon.Services;

public sealed class OsscAgentService : BackgroundService
{
    private readonly ILogger<OsscAgentService> _logger;
    private readonly MachineVaultService _vaultService;
    private readonly MtlsGatewayService _mtlsGateway;

    private volatile bool _osscConnected;
    private bool _loggedAbsentNotice;
    private int _cyclesUntilNextPresenceProbe;
    private string _statusSummary = "Unprovisioned (awaiting .cai adoption)";

    public OsscAgentService(
        ILogger<OsscAgentService> logger,
        MachineVaultService vaultService,
        MtlsGatewayService mtlsGateway)
    {
        _logger = logger;
        _vaultService = vaultService;
        _mtlsGateway = mtlsGateway;
    }

    public bool IsConnected => _osscConnected;
    public string StatusSummary => _statusSummary;

    // ==========================================================================
    // SECTION: BACKGROUND TUNNEL KEEPALIVE & CONDITIONAL OSSC PRESENCE CHECK
    // Copy-paste replacement for ExecuteAsync() — ignores OSSC telemetry cleanly
    // whenever the Secure Central app container is not detected on the server.
    // ==========================================================================
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        CtsDiagnostics.Info("CTS-OSSC", "Daemon tunnel keeper started (OSSC telemetry conditional on app presence).");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                MachineVaultState? vault = await _vaultService.GetStateAsync(stoppingToken).ConfigureAwait(false);
                if (vault == null)
                {
                    _osscConnected = false;
                    _statusSummary = "Awaiting initial .cai endpoint adoption";
                    await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken).ConfigureAwait(false);
                    continue;
                }

                // 1. Keep the permanent server-pinned WireGuard + mTLS 1.3 channel alive
                var (channelUp, err) = await _mtlsGateway.EnsurePermanentChannelActiveAsync(stoppingToken).ConfigureAwait(false);
                if (!channelUp)
                {
                    _osscConnected = false;
                    _cyclesUntilNextPresenceProbe = 0;
                    _statusSummary = $"Tunnel reconnecting ({err})";
                    await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken).ConfigureAwait(false);
                    continue;
                }

                // 2. If OSSC was not detected, throttle presence checks (every 10 cycles / 5 mins)
                //    and skip all OSSC heartbeat traffic so the mTLS channel stays clean.
                if (!_osscConnected && _cyclesUntilNextPresenceProbe > 0)
                {
                    _cyclesUntilNextPresenceProbe--;
                    await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken).ConfigureAwait(false);
                    continue;
                }

                // 3. Bodyless GET probe (0 body bytes = cannot desynchronise TLS keep-alive sockets)
                var probeReq = new DaemonIpcRequest
                {
                    Operation = DaemonIpcOp.ProxyMtlsRequest,
                    HttpMethod = "GET",
                    RelativePathAndQuery = "/api/ossc/health",
                    IsSilentPoll = true
                };

                DaemonIpcResponse probeResp = await _mtlsGateway.ProxyMtlsRequestAsync(probeReq, stoppingToken).ConfigureAwait(false);
                if (!probeResp.Success || probeResp.HttpStatusCode is < 200 or >= 300)
                {
                    // Secure Central app is not present/registered — ignore cleanly
                    _osscConnected = false;
                    _cyclesUntilNextPresenceProbe = 10;
                    _statusSummary = $"Tunnel Pinned ({vault.AssignedVpnIp}); OSSC app not present (ignored)";

                    if (!_loggedAbsentNotice)
                    {
                        CtsDiagnostics.Trace("CTS-OSSC", "Secure Central (OSSC) app not detected on server; ignoring OSSC agent calls.");
                        _loggedAbsentNotice = true;
                    }

                    await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken).ConfigureAwait(false);
                    continue;
                }

                // 4. Only reached once the OSSC app container is actually built and responds 200 OK
                _loggedAbsentNotice = false;
                var heartbeatPayload = new
                {
                    device_id = vault.DeviceId,
                    machine_name = vault.MachineName,
                    assigned_ip = vault.AssignedVpnIp,
                    os_description = RuntimeInformation.OSDescription,
                    architecture = RuntimeInformation.OSArchitecture.ToString(),
                    uptime_ms = Environment.TickCount64,
                    pinned_ca_sha256 = vault.PinnedRootCaSha256
                };

                var hbReq = new DaemonIpcRequest
                {
                    Operation = DaemonIpcOp.ProxyMtlsRequest,
                    HttpMethod = "POST",
                    RelativePathAndQuery = "/api/ossc/agent/heartbeat",
                    ContentType = "application/json",
                    BodyBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(heartbeatPayload)),
                    IsSilentPoll = true
                };

                DaemonIpcResponse hbResp = await _mtlsGateway.ProxyMtlsRequestAsync(hbReq, stoppingToken).ConfigureAwait(false);
                _osscConnected = hbResp.Success && hbResp.HttpStatusCode is >= 200 and < 300;
                _statusSummary = _osscConnected
                    ? $"Active & Pinned ({vault.AssignedVpnIp})"
                    : $"Tunnel Pinned ({vault.AssignedVpnIp}); OSSC app standby";
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _osscConnected = false;
                _logger.LogDebug("[CTS-OSSC] Presence/keepalive cycle exception: {Msg}", ex.Message);
            }

            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken).ConfigureAwait(false);
        }
    }
}