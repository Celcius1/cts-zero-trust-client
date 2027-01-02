// ==============================================================================
// CTS ZERO TRUST ENGINE - AGNOSTIC E2EE X25519 PEER & RELAY SESSION BROKER
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CTS.ZeroTrust.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CTS.ZeroTrust.Daemon.Services;

public sealed class EndpointSessionBrokerService : IDisposable
{
    private static readonly byte[] EchoPrefix = Encoding.ASCII.GetBytes("CTS-E2EE-ECHO|");

    private sealed class TargetSessionContext : IDisposable
    {
        public string SessionId { get; init; } = string.Empty;
        public string SessionKind { get; init; } = "ping_probe";
        public CtsCipherBox CipherBox { get; init; } = null!;
        public TcpClient? DirectTcp { get; set; }
        public CancellationTokenSource SessionCts { get; } = new();

        public void Dispose()
        {
            SessionCts.Cancel();
            DirectTcp?.Dispose();
            CipherBox.Dispose();
            SessionCts.Dispose();
        }
    }

    private readonly ILogger<EndpointSessionBrokerService> _logger;
    private readonly MachineVaultService _vaultService;
    private readonly MtlsGatewayService _mtlsGateway;
    private readonly string _endpointApiPrefix;
    private readonly ConcurrentDictionary<string, TargetSessionContext> _targetSessions = new(StringComparer.OrdinalIgnoreCase);
    private uint _uplinkSeq;

    public EndpointSessionBrokerService(
        ILogger<EndpointSessionBrokerService> logger,
        MachineVaultService vaultService,
        MtlsGatewayService mtlsGateway,
        IConfiguration configuration)
    {
        _logger = logger;
        _vaultService = vaultService;
        _mtlsGateway = mtlsGateway;

        string configuredPrefix = configuration["EndpointTelemetry:RoutePrefix"]?.Trim() ?? "/api/v1/endpoints";
        _endpointApiPrefix = configuredPrefix.StartsWith('/')
            ? configuredPrefix.TrimEnd('/')
            : "/api/v1/endpoints";
    }

    public uint NextUplinkSequence() => Interlocked.Increment(ref _uplinkSeq);

    public async Task SendUplinkTlvFrameAsync(CtsTlvType type, byte[] payload, CancellationToken ct)
    {
        byte[] wire = CtsTlvCodec.EncodeFrame(type, NextUplinkSequence(), payload);
        var req = new DaemonIpcRequest
        {
            Operation = DaemonIpcOp.ProxyMtlsRequest,
            HttpMethod = "POST",
            RelativePathAndQuery = $"{_endpointApiPrefix}/mux",
            ContentType = "application/octet-stream",
            BodyBytes = wire,
            IsSilentPoll = true
        };
        await _mtlsGateway.ProxyMtlsRequestAsync(req, ct).ConfigureAwait(false);
    }

    public async Task HandleIncomingSessionOfferAsync(string offerJson, CancellationToken daemonStoppingToken)
    {
        byte[]? myPrivKey = null;
        try
        {
            MachineVaultState? vault = await _vaultService.GetStateAsync(daemonStoppingToken).ConfigureAwait(false);
            if (vault == null) return;

            using JsonDocument doc = JsonDocument.Parse(offerJson);
            JsonElement root = doc.RootElement;

            string sessionId = root.GetProperty("session_id").GetString() ?? string.Empty;
            string sessionKind = root.GetProperty("session_kind").GetString() ?? "ping_probe";
            string opPubB64 = root.GetProperty("operator_x25519_pub").GetString() ?? string.Empty;
            string opVpnIp = root.GetProperty("operator_vpn_ip").GetString() ?? string.Empty;
            int opDirectPort = root.GetProperty("operator_direct_port").GetInt32();

            if (!Guid.TryParse(sessionId, out _))
            {
                return;
            }

            (myPrivKey, string myPubB64) = CtsCipherBox.GenerateEphemeralX25519KeyPair();
            CtsCipherBox cipherBox = CtsCipherBox.DeriveFromX25519(
                sessionId, myPrivKey, myPubB64, opPubB64, isInitiator: false);

            var ctx = new TargetSessionContext
            {
                SessionId = sessionId,
                SessionKind = sessionKind,
                CipherBox = cipherBox
            };

            string transportMode = "server_relay";
            if (opDirectPort > 0 &&
                IPAddress.TryParse(opVpnIp, out IPAddress? parsedOpIp) &&
                IPAddress.TryParse(vault.AssignedVpnIp, out IPAddress? localWgIp))
            {
                TcpClient? directClient = null;
                try
                {
                    directClient = new TcpClient(new IPEndPoint(localWgIp, 0)) { NoDelay = true };
                    using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(daemonStoppingToken);
                    connectCts.CancelAfter(2_000);
                    await directClient.ConnectAsync(parsedOpIp, opDirectPort, connectCts.Token).ConfigureAwait(false);

                    ctx.DirectTcp = directClient;
                    directClient = null;
                    transportMode = "direct_wg";
                }
                catch (Exception wgEx)
                {
                    directClient?.Dispose();
                    CtsDiagnostics.Trace("CTS-E2EE", $"Direct WG TCP to {opVpnIp}:{opDirectPort} unavailable ({wgEx.Message}); using server_relay.");
                }
            }

            _targetSessions[sessionId] = ctx;

            string acceptJson = JsonSerializer.Serialize(new
            {
                session_id = sessionId,
                transport_mode = transportMode,
                target_x25519_pub = myPubB64,
                target_vpn_ip = vault.AssignedVpnIp,
                target_direct_port = 0
            });

            await SendUplinkTlvFrameAsync(
                CtsTlvType.SessionAccept,
                Encoding.UTF8.GetBytes(acceptJson),
                daemonStoppingToken).ConfigureAwait(false);

            if (transportMode == "direct_wg" && ctx.DirectTcp != null)
            {
                _ = Task.Run(() => RunTargetDirectTcpLoopAsync(ctx, daemonStoppingToken), daemonStoppingToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[CTS-E2EE] Failed handling incoming SessionOffer: {Msg}", ex.Message);
        }
        finally
        {
            if (myPrivKey != null)
            {
                CryptographicOperations.ZeroMemory(myPrivKey);
            }
        }
    }

    private async Task RunTargetDirectTcpLoopAsync(TargetSessionContext ctx, CancellationToken daemonCt)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(daemonCt, ctx.SessionCts.Token);
        try
        {
            NetworkStream net = ctx.DirectTcp!.GetStream();
            while (!linked.IsCancellationRequested)
            {
                byte[]? incomingCipher = await CtsCipherBox
                    .ReadLengthPrefixedPacketAsync(net, linked.Token)
                    .ConfigureAwait(false);
                if (incomingCipher == null) break;

                byte[] plain = ctx.CipherBox.OpenPacket(incomingCipher);
                byte[] replyPlain = ProcessTargetDecryptedPayload(plain);
                byte[] replyCipher = ctx.CipherBox.SealPacket(replyPlain);

                await CtsCipherBox
                    .WriteLengthPrefixedPacketAsync(net, replyCipher, linked.Token)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            CtsDiagnostics.Trace("CTS-E2EE", $"Direct WG target session '{ctx.SessionId}' ended: {ex.Message}");
        }
        finally
        {
            if (_targetSessions.TryRemove(ctx.SessionId, out TargetSessionContext? removed))
            {
                removed.Dispose();
            }
        }
    }

    public async Task HandleIncomingRelayCipherAsync(byte[] payload, CancellationToken daemonCt)
    {
        if (payload.Length <= 36) return;
        string sessionId = Encoding.ASCII.GetString(payload, 0, 36);
        if (!_targetSessions.TryGetValue(sessionId, out TargetSessionContext? ctx))
        {
            return;
        }

        try
        {
            byte[] cipherPacket = payload[36..];
            byte[] plain = ctx.CipherBox.OpenPacket(cipherPacket);
            byte[] replyPlain = ProcessTargetDecryptedPayload(plain);
            byte[] replyCipher = ctx.CipherBox.SealPacket(replyPlain);

            byte[] uplinkBody = new byte[36 + replyCipher.Length];
            Buffer.BlockCopy(payload, 0, uplinkBody, 0, 36);
            Buffer.BlockCopy(replyCipher, 0, uplinkBody, 36, replyCipher.Length);

            await SendUplinkTlvFrameAsync(CtsTlvType.RelayCipher, uplinkBody, daemonCt).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            CtsDiagnostics.Warn("CTS-E2EE", $"Rejected relay ciphertext on session {sessionId}: {ex.Message}");
        }
    }

    public void HandleIncomingSessionClose(string closeJson)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(closeJson);
            string sid = doc.RootElement.GetProperty("session_id").GetString() ?? string.Empty;
            if (_targetSessions.TryRemove(sid, out TargetSessionContext? removed))
            {
                removed.Dispose();
            }
        }
        catch
        {
        }
    }

    public async Task HandleIncomingAppCommandAsync(string commandEnvelopeJson, CancellationToken daemonCt)
    {
        string reqId = string.Empty;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(commandEnvelopeJson);
            JsonElement root = doc.RootElement;

            if (root.TryGetProperty("req_id", out JsonElement ridEl) && ridEl.ValueKind == JsonValueKind.String)
            {
                reqId = ridEl.GetString() ?? string.Empty;
            }

            string cmd = root.TryGetProperty("command", out JsonElement cmdEl) && cmdEl.ValueKind == JsonValueKind.String
                ? (cmdEl.GetString() ?? string.Empty)
                : string.Empty;

            int maxW = 1600;
            int maxH = 900;
            int displayIdx = 0;
            int ptyCols = 120;
            int ptyRows = 32;
            string ptyId = string.Empty;
            string stdinB64 = string.Empty;
            string actor = root.TryGetProperty("actor", out JsonElement actEl) && actEl.ValueKind == JsonValueKind.String
                ? (actEl.GetString() ?? "operator")
                : "operator";

            if (root.TryGetProperty("args", out JsonElement argsEl) && argsEl.ValueKind == JsonValueKind.Object)
            {
                if (argsEl.TryGetProperty("max_width", out JsonElement wEl) && wEl.TryGetInt32(out int pw)) maxW = pw;
                if (argsEl.TryGetProperty("max_height", out JsonElement hEl) && hEl.TryGetInt32(out int ph)) maxH = ph;
                if (argsEl.TryGetProperty("display", out JsonElement dEl) && dEl.TryGetInt32(out int pd)) displayIdx = pd;
                if (argsEl.TryGetProperty("cols", out JsonElement cEl) && cEl.TryGetInt32(out int pc)) ptyCols = pc;
                if (argsEl.TryGetProperty("rows", out JsonElement rEl) && rEl.TryGetInt32(out int pr)) ptyRows = pr;
                if (argsEl.TryGetProperty("pty_id", out JsonElement pidEl) && pidEl.ValueKind == JsonValueKind.String)
                    ptyId = pidEl.GetString() ?? string.Empty;
                if (argsEl.TryGetProperty("stdin_b64", out JsonElement inEl) && inEl.ValueKind == JsonValueKind.String)
                    stdinB64 = inEl.GetString() ?? string.Empty;
            }

            byte statusByte = 1;
            byte[] replyBody;

            switch (cmd)
            {
                case "query_sessions":
                    replyBody = Encoding.UTF8.GetBytes(EndpointNativeShim.QuerySessionsAndGpuJson());
                    break;

                case "capture_snapshot":
                    replyBody = EndpointNativeShim.CaptureDisplayPng(maxW, maxH, displayIdx);
                    break;

                case "pty_open":
                {
                    var (ok, json) = EndpointTerminalService.OpenSession(ptyCols, ptyRows, actor);
                    statusByte = ok ? (byte)1 : (byte)0;
                    replyBody = Encoding.UTF8.GetBytes(json);
                    break;
                }

                case "pty_io":
                {
                    var (ok, json) = EndpointTerminalService.ExchangeIo(ptyId, stdinB64);
                    statusByte = ok ? (byte)1 : (byte)0;
                    replyBody = Encoding.UTF8.GetBytes(json);
                    break;
                }

                case "pty_resize":
                {
                    var (ok, json) = EndpointTerminalService.ResizeSession(ptyId, ptyCols, ptyRows);
                    statusByte = ok ? (byte)1 : (byte)0;
                    replyBody = Encoding.UTF8.GetBytes(json);
                    break;
                }

                case "pty_close":
                {
                    var (ok, json) = EndpointTerminalService.CloseSession(ptyId);
                    statusByte = ok ? (byte)1 : (byte)0;
                    replyBody = Encoding.UTF8.GetBytes(json);
                    break;
                }

                default:
                    statusByte = 0;
                    replyBody = Encoding.UTF8.GetBytes("{\"error\":\"Unsupported ZTE endpoint command.\"}");
                    break;
            }

            if (Guid.TryParse(reqId, out _))
            {
                // AppCommandReply binary format: [36-byte ASCII req_id || 1-byte status || raw payload]
                byte[] wire = new byte[37 + replyBody.Length];
                Encoding.ASCII.GetBytes(reqId).CopyTo(wire, 0);
                wire[36] = statusByte;
                Buffer.BlockCopy(replyBody, 0, wire, 37, replyBody.Length);
                await SendUplinkTlvFrameAsync(CtsTlvType.AppCommandReply, wire, daemonCt).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            CtsDiagnostics.Warn("CTS-CMD", $"Failed executing ZTE AppCommand: {ex.Message}");
            if (Guid.TryParse(reqId, out _))
            {
                byte[] errBytes = Encoding.UTF8.GetBytes($"{{\"error\":\"{ex.Message}\"}}");
                byte[] wire = new byte[37 + errBytes.Length];
                Encoding.ASCII.GetBytes(reqId).CopyTo(wire, 0);
                wire[36] = 0;
                Buffer.BlockCopy(errBytes, 0, wire, 37, errBytes.Length);
                try { await SendUplinkTlvFrameAsync(CtsTlvType.AppCommandReply, wire, daemonCt).ConfigureAwait(false); } catch { }
            }
        }
    }

    private static byte[] ProcessTargetDecryptedPayload(byte[] plain)
    {
        byte[] echoed = new byte[EchoPrefix.Length + plain.Length];
        Buffer.BlockCopy(EchoPrefix, 0, echoed, 0, EchoPrefix.Length);
        Buffer.BlockCopy(plain, 0, echoed, EchoPrefix.Length, plain.Length);
        return echoed;
    }

    public async Task<DaemonIpcResponse> ExecuteUiVerifyE2eeActionAsync(
        string targetDeviceId,
        string? operatorBearerToken,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(operatorBearerToken))
        {
            return BuildJsonHttpResponse(401, new { error = "Active operator session token required." });
        }

        MachineVaultState? vault = await _vaultService.GetStateAsync(ct).ConfigureAwait(false);
        if (vault == null || !IPAddress.TryParse(vault.AssignedVpnIp, out IPAddress? localWgIp))
        {
            return BuildJsonHttpResponse(503, new { error = "Local WireGuard vault is not active." });
        }

        byte[]? myPrivKey = null;
        TcpListener? directListener = null;
        string? sessionId = null;

        try
        {
            (myPrivKey, string myPubB64) = CtsCipherBox.GenerateEphemeralX25519KeyPair();

            directListener = new TcpListener(localWgIp, 0);
            directListener.Start(backlog: 2);
            int listenPort = ((IPEndPoint)directListener.LocalEndpoint).Port;

            using var acceptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            acceptCts.CancelAfter(9_000);
            Task<TcpClient> pendingAcceptTask = directListener.AcceptTcpClientAsync(acceptCts.Token).AsTask();

            byte[] openBody = JsonSerializer.SerializeToUtf8Bytes(new
            {
                target_device_id = targetDeviceId,
                session_kind = "ping_probe",
                operator_x25519_pub = myPubB64,
                operator_vpn_ip = vault.AssignedVpnIp,
                operator_direct_port = listenPort
            });

            DaemonIpcResponse openResp = await _mtlsGateway.ProxyMtlsRequestAsync(new DaemonIpcRequest
            {
                Operation = DaemonIpcOp.ProxyMtlsRequest,
                HttpMethod = "POST",
                RelativePathAndQuery = $"{_endpointApiPrefix}/sessions/open",
                BearerToken = operatorBearerToken,
                ContentType = "application/json",
                BodyBytes = openBody
            }, ct).ConfigureAwait(false);

            if (!openResp.Success || openResp.HttpStatusCode is < 200 or >= 300 || openResp.ResponseBodyBytes == null)
            {
                string errText = openResp.ResponseBodyBytes != null
                    ? Encoding.UTF8.GetString(openResp.ResponseBodyBytes)
                    : (openResp.ErrorMessage ?? "ZTE Session broker failed.");
                return new DaemonIpcResponse
                {
                    Success = true,
                    IsMachineProvisioned = true,
                    IsTunnelActive = true,
                    HttpStatusCode = openResp.HttpStatusCode > 0 ? openResp.HttpStatusCode : 502,
                    ResponseContentType = "application/json",
                    ResponseBodyBytes = Encoding.UTF8.GetBytes(errText),
                    RemainingTtlSeconds = openResp.RemainingTtlSeconds
                };
            }

            using JsonDocument doc = JsonDocument.Parse(openResp.ResponseBodyBytes);
            JsonElement root = doc.RootElement;
            sessionId = root.GetProperty("session_id").GetString() ?? string.Empty;
            string transportMode = root.GetProperty("transport_mode").GetString() ?? "server_relay";
            string targetPubB64 = root.GetProperty("target_x25519_pub").GetString() ?? string.Empty;

            using CtsCipherBox cipherBox = CtsCipherBox.DeriveFromX25519(
                sessionId, myPrivKey, myPubB64, targetPubB64, isInitiator: true);

            byte[] challenge = new byte[32];
            RandomNumberGenerator.Fill(challenge);
            byte[] expectedPlain = new byte[EchoPrefix.Length + challenge.Length];
            Buffer.BlockCopy(EchoPrefix, 0, expectedPlain, 0, EchoPrefix.Length);
            Buffer.BlockCopy(challenge, 0, expectedPlain, EchoPrefix.Length, challenge.Length);

            var sw = Stopwatch.StartNew();
            byte[] sealedChallenge = cipherBox.SealPacket(challenge);
            byte[]? receivedCipher;

            if (transportMode == "direct_wg")
            {
                using TcpClient peerTcp = await pendingAcceptTask.ConfigureAwait(false);
                peerTcp.NoDelay = true;
                directListener.Stop();

                NetworkStream net = peerTcp.GetStream();
                await CtsCipherBox.WriteLengthPrefixedPacketAsync(net, sealedChallenge, ct).ConfigureAwait(false);
                receivedCipher = await CtsCipherBox.ReadLengthPrefixedPacketAsync(net, ct).ConfigureAwait(false);
            }
            else
            {
                directListener.Stop();
                DaemonIpcResponse relayResp = await _mtlsGateway.ProxyMtlsRequestAsync(new DaemonIpcRequest
                {
                    Operation = DaemonIpcOp.ProxyMtlsRequest,
                    HttpMethod = "POST",
                    RelativePathAndQuery = $"{_endpointApiPrefix}/sessions/{sessionId}/relay",
                    BearerToken = operatorBearerToken,
                    ContentType = "application/octet-stream",
                    BodyBytes = sealedChallenge
                }, ct).ConfigureAwait(false);

                if (!relayResp.Success || relayResp.HttpStatusCode != 200 || relayResp.ResponseBodyBytes == null)
                {
                    return BuildJsonHttpResponse(502, new { error = "ZTE server-blind E2EE ciphertext relay failed." });
                }
                receivedCipher = relayResp.ResponseBodyBytes;
            }
            sw.Stop();

            if (receivedCipher == null)
            {
                return BuildJsonHttpResponse(502, new { error = "Peer closed E2EE channel before echoing challenge." });
            }

            byte[] openedReply = cipherBox.OpenPacket(receivedCipher);
            if (!CryptographicOperations.FixedTimeEquals(openedReply, expectedPlain))
            {
                return BuildJsonHttpResponse(502, new { error = "E2EE ChaCha20-Poly1305 challenge echo mismatch." });
            }

            string modeLabel = transportMode == "direct_wg" ? "DIRECT-WG" : "TLV-RELAY";
            string summary = $"{modeLabel} ({sw.Elapsed.TotalMilliseconds:F1}ms | SAS:{cipherBox.SasFingerprint})";

            byte[] closeBody = JsonSerializer.SerializeToUtf8Bytes(new
            {
                target_device_id = targetDeviceId,
                summary
            });

            DaemonIpcResponse closeResp = await _mtlsGateway.ProxyMtlsRequestAsync(new DaemonIpcRequest
            {
                Operation = DaemonIpcOp.ProxyMtlsRequest,
                HttpMethod = "POST",
                RelativePathAndQuery = $"{_endpointApiPrefix}/sessions/{sessionId}/close",
                BearerToken = operatorBearerToken,
                ContentType = "application/json",
                BodyBytes = closeBody
            }, ct).ConfigureAwait(false);

            sessionId = null;
            _logger.LogInformation("[CTS-E2EE] Verified E2EE X25519+ChaCha20-Poly1305 link to {Target}: {Summary}",
                targetDeviceId, summary);

            return BuildJsonHttpResponse(
                200,
                new { status = "success", message = $"Verified {summary}", summary },
                closeResp.RemainingTtlSeconds ?? openResp.RemainingTtlSeconds);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[CTS-E2EE] E2EE session probe failed for target {Target}.", targetDeviceId);
            return BuildJsonHttpResponse(502, new { error = $"E2EE Handshake failed: {ex.Message}" });
        }
        finally
        {
            if (myPrivKey != null)
            {
                CryptographicOperations.ZeroMemory(myPrivKey);
            }
            try { directListener?.Stop(); } catch { }

            if (!string.IsNullOrEmpty(sessionId) && !string.IsNullOrWhiteSpace(operatorBearerToken))
            {
                _ = _mtlsGateway.ProxyMtlsRequestAsync(new DaemonIpcRequest
                {
                    Operation = DaemonIpcOp.ProxyMtlsRequest,
                    HttpMethod = "POST",
                    RelativePathAndQuery = $"{_endpointApiPrefix}/sessions/{sessionId}/close",
                    BearerToken = operatorBearerToken,
                    ContentType = "application/json",
                    BodyBytes = Encoding.UTF8.GetBytes("{}")
                }, CancellationToken.None);
            }
        }
    }

    private static DaemonIpcResponse BuildJsonHttpResponse(int statusCode, object payload, int? ttl = null) =>
        new()
        {
            Success = true,
            IsMachineProvisioned = true,
            IsTunnelActive = true,
            HttpStatusCode = statusCode,
            ResponseContentType = "application/json",
            ResponseBodyBytes = JsonSerializer.SerializeToUtf8Bytes(payload),
            RemainingTtlSeconds = ttl
        };

    public void Dispose()
    {
        foreach (var kv in _targetSessions)
        {
            if (_targetSessions.TryRemove(kv.Key, out TargetSessionContext? ctx))
            {
                ctx.Dispose();
            }
        }
    }
}