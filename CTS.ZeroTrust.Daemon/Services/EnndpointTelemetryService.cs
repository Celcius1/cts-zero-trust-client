// ==============================================================================
// CTS ZERO TRUST ENGINE - AGNOSTIC ENDPOINT TUNNEL KEEPER & TELEMETRY HOST
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================
using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CTS.ZeroTrust.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CTS.ZeroTrust.Daemon.Services;

public sealed class EndpointTelemetryService : BackgroundService
{
    private readonly ILogger<EndpointTelemetryService> _logger;
    private readonly MachineVaultService _vaultService;
    private readonly MtlsGatewayService _mtlsGateway;
    private readonly EndpointSessionBrokerService _sessionBroker;
    private readonly string _telemetryPrefix;

    private volatile bool _endpointConnected;
    private bool _loggedAbsentNotice;
    private int _cyclesUntilNextPresenceProbe;
    private string _statusSummary = "Unprovisioned (awaiting .cai adoption)";

    public EndpointTelemetryService(
        ILogger<EndpointTelemetryService> logger,
        MachineVaultService vaultService,
        MtlsGatewayService mtlsGateway,
        EndpointSessionBrokerService sessionBroker,
        IConfiguration configuration)
    {
        _logger = logger;
        _vaultService = vaultService;
        _mtlsGateway = mtlsGateway;
        _sessionBroker = sessionBroker;

        string configuredPrefix = configuration["EndpointTelemetry:RoutePrefix"]?.Trim() ?? "/api/v1/endpoints";
        _telemetryPrefix = configuredPrefix.StartsWith('/')
            ? configuredPrefix.TrimEnd('/')
            : "/api/v1/endpoints";
    }

    public bool IsConnected => _endpointConnected;
    public string StatusSummary => _statusSummary;

    // ==========================================================================
    // [LANDMARK START: SECTION_AGNOSTIC_TUNNEL_KEEPER_AND_TELEMETRY_LOOP]
    // Maintains permanent server-pinned WireGuard + mTLS 1.3 channel and reports
    // hardware posture whenever an endpoint-management module is registered.
    // ==========================================================================
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        CtsDiagnostics.Info("CTS-KEEPER",
            $"Daemon tunnel keeper active (telemetry route prefix='{_telemetryPrefix}').");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                MachineVaultState? vault = await _vaultService.GetStateAsync(stoppingToken).ConfigureAwait(false);
                if (vault == null)
                {
                    _endpointConnected = false;
                    _statusSummary = "Awaiting initial .cai endpoint adoption";
                    await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken).ConfigureAwait(false);
                    continue;
                }

                // 1. Keep the permanent server-pinned WireGuard + mTLS 1.3 channel alive
                var (channelUp, err) = await _mtlsGateway.EnsurePermanentChannelActiveAsync(stoppingToken).ConfigureAwait(false);
                if (!channelUp)
                {
                    _endpointConnected = false;
                    _cyclesUntilNextPresenceProbe = 0;
                    _statusSummary = $"Tunnel reconnecting ({err})";
                    await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken).ConfigureAwait(false);
                    continue;
                }

                // 2. Throttle presence probes (every 10 cycles / 5 mins) when management app is absent
                if (!_endpointConnected && _cyclesUntilNextPresenceProbe > 0)
                {
                    _cyclesUntilNextPresenceProbe--;
                    await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken).ConfigureAwait(false);
                    continue;
                }

                // 3. Bodyless GET probe (0 body bytes avoids desynchronising pooled TLS keep-alive sockets)
                var probeReq = new DaemonIpcRequest
                {
                    Operation = DaemonIpcOp.ProxyMtlsRequest,
                    HttpMethod = "GET",
                    RelativePathAndQuery = $"{_telemetryPrefix}/health",
                    IsSilentPoll = true
                };

                DaemonIpcResponse probeResp = await _mtlsGateway.ProxyMtlsRequestAsync(probeReq, stoppingToken).ConfigureAwait(false);
                if (!probeResp.Success || probeResp.HttpStatusCode is < 200 or >= 300)
                {
                    _endpointConnected = false;
                    _cyclesUntilNextPresenceProbe = 10;
                    _statusSummary = $"Tunnel Pinned ({vault.AssignedVpnIp}); endpoint module absent (standby)";

                    if (!_loggedAbsentNotice)
                    {
                        CtsDiagnostics.Trace("CTS-KEEPER",
                            $"Endpoint telemetry module at '{_telemetryPrefix}' not detected; running tunnel-only mode.");
                        _loggedAbsentNotice = true;
                    }

                    await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken).ConfigureAwait(false);
                    continue;
                }

                // 4. Endpoint module online: dispatch hardware-pinned mTLS heartbeat
                _loggedAbsentNotice = false;
                var heartbeatPayload = new
                {
                    device_id = vault.DeviceId,
                    machine_name = vault.MachineName,
                    assigned_ip = vault.AssignedVpnIp,
                    os_description = RuntimeInformation.OSDescription,
                    architecture = RuntimeInformation.OSArchitecture.ToString(),
                    daemon_version = "1.3.0",
                    uptime_ms = Environment.TickCount64,
                    pinned_ca_sha256 = vault.PinnedRootCaSha256
                };

                var hbReq = new DaemonIpcRequest
                {
                    Operation = DaemonIpcOp.ProxyMtlsRequest,
                    HttpMethod = "POST",
                    RelativePathAndQuery = $"{_telemetryPrefix}/heartbeat",
                    ContentType = "application/json",
                    BodyBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(heartbeatPayload)),
                    IsSilentPoll = true
                };

                DaemonIpcResponse hbResp = await _mtlsGateway.ProxyMtlsRequestAsync(hbReq, stoppingToken).ConfigureAwait(false);
                _endpointConnected = hbResp.Success && hbResp.HttpStatusCode is >= 200 and < 300;
                if (!_endpointConnected)
                {
                    _statusSummary = $"Tunnel Pinned ({vault.AssignedVpnIp}); endpoint telemetry standby (HTTP {hbResp.HttpStatusCode})";
                    await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken).ConfigureAwait(false);
                    continue;
                }

                // 5. Open persistent unbuffered Machine-mTLS binary TLV downlink stream
                _statusSummary = $"Active & Pinned ({vault.AssignedVpnIp})";
                await RunPersistentTlvDownlinkAsync(vault, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _endpointConnected = false;
                _logger.LogDebug("[CTS-KEEPER] Tunnel/telemetry cycle exception: {Msg}", ex.Message);
            }

            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task RunPersistentTlvDownlinkAsync(MachineVaultState vault, CancellationToken ct)
    {
        var (streamResp, errCode, _) = await _mtlsGateway.OpenUpstreamMediaStreamAsync(
            upstreamMethodStr: "GET",
            relativePathAndQuery: $"{_telemetryPrefix}/mux",
            bearerToken: null,
            contentType: null,
            bodyBytes: null,
            byteRangeHeader: null,
            isSilentPoll: true,
            headOnly: false,
            ct: ct).ConfigureAwait(false);

        if (streamResp == null)
        {
            CtsDiagnostics.Trace("CTS-MUX", $"Binary TLV mux open deferred (HTTP {errCode}); falling back to poll cycle.");
            await Task.Delay(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
            return;
        }

        using (streamResp)
        {
            if (!streamResp.IsSuccessStatusCode)
            {
                await Task.Delay(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
                return;
            }

            _endpointConnected = true;
            _statusSummary = $"Active & Pinned ({vault.AssignedVpnIp} | LIVE-TLV Mux)";
            CtsDiagnostics.Info("CTS-MUX", $"Persistent ZTE CTST binary TLV mux established ({vault.AssignedVpnIp}).");

            await using var netStream = await streamResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                CtsTlvFrame? frame = await CtsTlvCodec.ReadFrameAsync(netStream, ct).ConfigureAwait(false);
                if (frame == null)
                {
                    break;
                }

                switch (frame.Type)
                {
                    case CtsTlvType.ServerHello:
                        CtsDiagnostics.Trace("CTS-MUX", $"Received ServerHello: {frame.PayloadUtf8}");
                        break;

                    case CtsTlvType.KeepalivePing:
                    {
                        byte[] pongBytes = Encoding.UTF8.GetBytes(
                            JsonSerializer.Serialize(new { uptime_ms = Environment.TickCount64 }));
                        _ = _sessionBroker.SendUplinkTlvFrameAsync(CtsTlvType.KeepalivePong, pongBytes, ct);
                        break;
                    }

                    case CtsTlvType.SessionOffer:
                    {
                        string offerJson = frame.PayloadUtf8;
                        _ = Task.Run(() => _sessionBroker.HandleIncomingSessionOfferAsync(offerJson, ct), ct);
                        break;
                    }

                    case CtsTlvType.RelayCipher:
                        _ = Task.Run(() => _sessionBroker.HandleIncomingRelayCipherAsync(frame.Payload, ct), ct);
                        break;

                    case CtsTlvType.SessionClose:
                        _sessionBroker.HandleIncomingSessionClose(frame.PayloadUtf8);
                        break;

                    case CtsTlvType.AppCommand:
                    {
                        string cmdJson = frame.PayloadUtf8;
                        _ = Task.Run(() => _sessionBroker.HandleIncomingAppCommandAsync(cmdJson, ct), ct);
                        break;
                    }
                }
            }
        }
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_AGNOSTIC_TUNNEL_KEEPER_AND_TELEMETRY_LOOP]
    // ==========================================================================
}