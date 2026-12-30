// ==============================================================================
// CTS ZERO TRUST ENGINE - ACL-HARDENED BIDIRECTIONAL LOCAL IPC SERVER
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================

using System;
using System.IO;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CTS.ZeroTrust.Core;
using CTS.ZeroTrust.Daemon.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CTS.ZeroTrust.Daemon;

public sealed class Worker : BackgroundService
{
    // ==========================================================================
    // [LANDMARK START: SECTION_WORKER_DEPENDENCIES_AND_ENTRY]
    // Privileged Daemon IPC service host entry point
    // ==========================================================================
    private readonly ILogger<Worker> _logger;
    private readonly MachineVaultService _vaultService;
    private readonly WireGuardService _wgService;
    private readonly MtlsGatewayService _mtlsGateway;
    private readonly EndpointSessionBrokerService _sessionBroker;
    private readonly EndpointTelemetryService _endpointTelemetry;
    private readonly LocalMediaRelayService _mediaRelay;

    public Worker(
        ILogger<Worker> logger,
        MachineVaultService vaultService,
        WireGuardService wgService,
        MtlsGatewayService mtlsGateway,
        EndpointSessionBrokerService sessionBroker,
        EndpointTelemetryService endpointTelemetry,
        LocalMediaRelayService mediaRelay)
    {
        _logger = logger;
        _vaultService = vaultService;
        _wgService = wgService;
        _mtlsGateway = mtlsGateway;
        _sessionBroker = sessionBroker;
        _endpointTelemetry = endpointTelemetry;
        _mediaRelay = mediaRelay;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("[CTS-DAEMON] Cel-Tech-Serv Zero Trust Privileged Daemon active.");

        if (OperatingSystem.IsWindows())
        {
            await RunWindowsNamedPipeLoopAsync(stoppingToken).ConfigureAwait(false);
        }
        else
        {
            await RunPosixUnixSocketLoopAsync(stoppingToken).ConfigureAwait(false);
        }
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_WORKER_DEPENDENCIES_AND_ENTRY]
    // ==========================================================================

    // ==========================================================================
    // [LANDMARK START: SECTION_WORKER_WINDOWS_NAMED_PIPE_SERVER]
    // Windows ACL-hardened Named Pipe server (explicitly denies NetworkSid SMB)
    // ==========================================================================
    private async Task RunWindowsNamedPipeLoopAsync(CancellationToken stoppingToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        _logger.LogInformation("[CTS-IPC] Listening on local Named Pipe '{Pipe}' (NetworkSid DENIED).",
            DaemonIpcTransport.WindowsPipeName);

        while (!stoppingToken.IsCancellationRequested)
        {
            NamedPipeServerStream? pipeServer = null;
            try
            {
                var pipeSecurity = new PipeSecurity();

                var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var interactiveSid = new SecurityIdentifier(WellKnownSidType.InteractiveSid, null);
            var authUsersSid = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
            var networkSid = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);

            // Include Synchronize (0x100000) to match Win32 FILE_GENERIC_READ|FILE_GENERIC_WRITE
            // so standard unprivileged desktop UI tokens connect to the LocalSystem daemon pipe.
            const PipeAccessRights clientRights = PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize;

            pipeSecurity.AddAccessRule(new PipeAccessRule(systemSid, PipeAccessRights.FullControl, AccessControlType.Allow));
            pipeSecurity.AddAccessRule(new PipeAccessRule(adminsSid, PipeAccessRights.FullControl, AccessControlType.Allow));
            pipeSecurity.AddAccessRule(new PipeAccessRule(interactiveSid, clientRights, AccessControlType.Allow));
            pipeSecurity.AddAccessRule(new PipeAccessRule(authUsersSid, clientRights, AccessControlType.Allow));
            // Explicit DENY on NetworkSid prevents remote SMB IPC$ access across LAN
            pipeSecurity.AddAccessRule(new PipeAccessRule(networkSid, PipeAccessRights.FullControl, AccessControlType.Deny));

                pipeServer = NamedPipeServerStreamAcl.Create(
                    DaemonIpcTransport.WindowsPipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    0,
                    0,
                    pipeSecurity);

                await pipeServer.WaitForConnectionAsync(stoppingToken).ConfigureAwait(false);

                NamedPipeServerStream connectedClient = pipeServer;
                pipeServer = null; // Ownership transferred to background client handler
                _ = Task.Run(() => HandleClientStreamAsync(connectedClient, ownsStream: true, stoppingToken), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                pipeServer?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                pipeServer?.Dispose();
                _logger.LogError(ex, "[CTS-IPC] Named Pipe listener error.");
                await Task.Delay(1000, stoppingToken).ConfigureAwait(false);
            }
        }
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_WORKER_WINDOWS_NAMED_PIPE_SERVER]
    // ==========================================================================

    // ==========================================================================
    // [LANDMARK START: SECTION_WORKER_POSIX_UNIX_SOCKET_SERVER]
    // Gentoo Linux & macOS AF_UNIX domain socket server (/run/cts-zte/daemon.sock)
    // ==========================================================================
    private async Task RunPosixUnixSocketLoopAsync(CancellationToken stoppingToken)
    {
        string sockPath = DaemonIpcTransport.GetUnixSocketPath();
        string sockDir = Path.GetDirectoryName(sockPath) ?? "/run/cts-zte";

        Directory.CreateDirectory(sockDir);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(sockDir,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        if (File.Exists(sockPath))
        {
            File.Delete(sockPath);
        }

        using var listenSocket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listenSocket.Bind(new UnixDomainSocketEndPoint(sockPath));
        listenSocket.Listen(32);

        if (!OperatingSystem.IsWindows())
        {
            // Permits local interactive userspace UI sessions to reach the local IPC socket
            File.SetUnixFileMode(sockPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite |
                UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
                UnixFileMode.OtherRead | UnixFileMode.OtherWrite);
        }

        _logger.LogInformation("[CTS-IPC] Listening on AF_UNIX socket '{Sock}'.", sockPath);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                Socket clientSock = await listenSocket.AcceptAsync(stoppingToken).ConfigureAwait(false);
                _ = Task.Run(async () =>
                {
                    using (clientSock)
                    await using (var netStream = new NetworkStream(clientSock, ownsSocket: false))
                    {
                        await HandleClientStreamAsync(netStream, ownsStream: false, stoppingToken).ConfigureAwait(false);
                    }
                }, stoppingToken);
            }
        }
        finally
        {
            if (File.Exists(sockPath))
            {
                File.Delete(sockPath);
            }
        }
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_WORKER_POSIX_UNIX_SOCKET_SERVER]
    // ==========================================================================

    // ==========================================================================
    // [LANDMARK START: SECTION_WORKER_IPC_FRAME_DISPATCHER]
    // Length-prefixed IPC frame reader, operation router & memory zero-wipe
    // ==========================================================================
    private async Task HandleClientStreamAsync(Stream stream, bool ownsStream, CancellationToken ct)
    {
        byte[]? reqBytes = null;
        try
        {
            reqBytes = await DaemonIpcTransport.ReadFrameAsync(stream, ct).ConfigureAwait(false);
            DaemonIpcRequest? req = JsonSerializer.Deserialize<DaemonIpcRequest>(reqBytes);

            DaemonIpcResponse resp = req == null
                ? new DaemonIpcResponse { Success = false, ErrorMessage = "Malformed IPC JSON request." }
                : await DispatchRequestAsync(req, ct).ConfigureAwait(false);

            resp.EndpointAgentConnected = _endpointTelemetry.IsConnected;
            resp.EndpointStatusSummary = _endpointTelemetry.StatusSummary;

            byte[] respBytes = JsonSerializer.SerializeToUtf8Bytes(resp);
            await DaemonIpcTransport.WriteFrameAsync(stream, respBytes, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            CtsDiagnostics.Warn("CTS-IPC", $"IPC client session error: {ex.Message}");
        }
        finally
        {
            if (reqBytes != null)
            {
                CryptographicOperations.ZeroMemory(reqBytes);
            }
            if (ownsStream)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<DaemonIpcResponse> DispatchRequestAsync(DaemonIpcRequest req, CancellationToken ct)
    {
        CtsDiagnostics.Trace("CTS-IPC", $"Handling IPC operation '{req.Operation}'.");

        switch (req.Operation)
        {
            case DaemonIpcOp.GetVaultStatus:
            case DaemonIpcOp.GetEndpointStatus:
                return await _mtlsGateway.BuildVaultStatusResponseAsync(ct).ConfigureAwait(false);

            case DaemonIpcOp.AdoptCai:
                if (string.IsNullOrWhiteSpace(req.CaiBase64Payload) || string.IsNullOrWhiteSpace(req.UnlockSecret))
                {
                    return new DaemonIpcResponse { Success = false, ErrorMessage = "Missing .cai payload or unlock secret." };
                }
                return await _mtlsGateway.AdoptOrEnrolCaiAsync(
                    req.CaiBase64Payload,
                    req.UnlockSecret,
                    req.OperatorDisplayName,
                    ct).ConfigureAwait(false);

            case DaemonIpcOp.EnsureTunnelUp:
            {
                var (ok, err) = await _mtlsGateway.EnsurePermanentChannelActiveAsync(ct).ConfigureAwait(false);
                DaemonIpcResponse status = await _mtlsGateway.BuildVaultStatusResponseAsync(ct).ConfigureAwait(false);
                if (!ok)
                {
                    status.Success = false;
                    status.ErrorMessage = err;
                }
                return status;
            }

            case DaemonIpcOp.TearDownTunnel:
                _mediaRelay.RevokeAllTickets();
                await _wgService.TearDownAsync(ct).ConfigureAwait(false);
                return await _mtlsGateway.BuildVaultStatusResponseAsync(ct).ConfigureAwait(false);

            case DaemonIpcOp.ProxyMtlsRequest:
            {
                if (string.Equals(req.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(req.RelativePathAndQuery))
                {
                    string cleanPath = req.RelativePathAndQuery.Split('?')[0].Trim();
                    const string pfx = "/api/v1/endpoints/";
                    const string sfx = "/verify-e2ee";
                    if (cleanPath.StartsWith(pfx, StringComparison.OrdinalIgnoreCase) &&
                        cleanPath.EndsWith(sfx, StringComparison.OrdinalIgnoreCase) &&
                        cleanPath.Length == pfx.Length + 36 + sfx.Length)
                    {
                        string targetDeviceId = cleanPath.Substring(pfx.Length, 36);
                        if (Guid.TryParse(targetDeviceId, out _))
                        {
                            return await _sessionBroker
                                .ExecuteUiVerifyE2eeActionAsync(targetDeviceId, req.BearerToken, ct)
                                .ConfigureAwait(false);
                        }
                    }
                }
                return await _mtlsGateway.ProxyMtlsRequestAsync(req, ct).ConfigureAwait(false);
            }

            case DaemonIpcOp.MintMediaStreamTicket:
                return _mediaRelay.MintTicket(req);

            case DaemonIpcOp.UnlockVault:
            {
                if (string.IsNullOrWhiteSpace(req.UnlockToken))
                {
                    return new DaemonIpcResponse { Success = false, ErrorMessage = "Missing Ed25519 unlock token." };
                }

                var (unlocked, msg) = await _vaultService
                    .UnlockOrDecommissionVaultAsync(req.UnlockToken, req.DecommissionWipe, ct)
                    .ConfigureAwait(false);

                if (unlocked && req.DecommissionWipe)
                {
                    _mediaRelay.RevokeAllTickets();
                    await _wgService.TearDownAsync(ct).ConfigureAwait(false);
                }

                DaemonIpcResponse status = await _mtlsGateway.BuildVaultStatusResponseAsync(ct).ConfigureAwait(false);
                status.Success = unlocked;
                status.ErrorMessage = msg;
                return status;
            }

            case DaemonIpcOp.RevokeMediaStreamTicket:
                return _mediaRelay.RevokeTicket(req.MediaTicketId);

            default:
                return new DaemonIpcResponse { Success = false, ErrorMessage = $"Unknown IPC operation '{req.Operation}'." };
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _mediaRelay.RevokeAllTickets();
        await _wgService.TearDownAsync(cancellationToken).ConfigureAwait(false);
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_WORKER_IPC_FRAME_DISPATCHER]
    // ==========================================================================
}