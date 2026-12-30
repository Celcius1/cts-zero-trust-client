// ==============================================================================
// CTS ZERO TRUST ENGINE (ZTE) - CROSS-PLATFORM BIDIRECTIONAL IPC PROTOCOL
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CTS.ZeroTrust.Core;

// ==============================================================================
// [LANDMARK START: SECTION_1_DAEMON_IPC_DTO_CONTRACTS]
// SECTION 1: DAEMON IPC OPERATIONS & DATA TRANSFER OBJECTS
// ==============================================================================
public static class DaemonIpcOp
{
    public const string GetVaultStatus          = "get_vault_status";
    public const string AdoptCai                = "adopt_cai";
    public const string EnsureTunnelUp          = "ensure_tunnel_up";
    public const string TearDownTunnel          = "teardown_tunnel";
    public const string ProxyMtlsRequest        = "proxy_mtls_request";
    public const string GetEndpointStatus       = "get_endpoint_status";
    public const string UnlockVault             = "unlock_vault";
    public const string MintMediaStreamTicket   = "mint_media_stream_ticket";
    public const string RevokeMediaStreamTicket = "revoke_media_stream_ticket";
}

public sealed class EnrolledOperatorSummary
{
    public string Username { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public DateTimeOffset EnrolledAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class DaemonIpcRequest
{
    public string Operation { get; set; } = string.Empty;

    // Populated for AdoptCai (Base64 .cai + unlock PIN/password)
    public string? CaiBase64Payload { get; set; }
    public string? UnlockSecret { get; set; }
    public string? OperatorDisplayName { get; set; }

    // Populated for ProxyMtlsRequest & MintMediaStreamTicket (Relative gateway path ONLY - CWE-20 enforced)
    public string? HttpMethod { get; set; }
    public string? RelativePathAndQuery { get; set; }
    public string? BearerToken { get; set; }
    public string? ContentType { get; set; }
    public byte[]? BodyBytes { get; set; }
    public bool IsSilentPoll { get; set; }
    public bool AllowEngineOverride { get; set; }

    // Populated for MintMediaStreamTicket / RevokeMediaStreamTicket ("*" revokes all active tickets)
    public string? MediaTicketId { get; set; }
    public int? MediaTicketLeaseSeconds { get; set; }

    // Populated for UnlockVault (Stateless Ed25519 CTSU4.<payload>.<sig> token)
    public string? UnlockToken { get; set; }
    public bool DecommissionWipe { get; set; }
}

public sealed class DaemonIpcResponse
{
    public bool Success { get; set; }
    public string? ErrorMessage { get; set; }

    // Machine Vault & Immutable Server Lock Status
    public bool IsMachineProvisioned { get; set; }
    public bool IsTunnelActive { get; set; }
    public string? DeviceId { get; set; }
    public string? MachineName { get; set; }
    public string? AssignedVpnIp { get; set; }
    public string? LockedGatewayUrl { get; set; }
    public string? LockedRootCaSha256 { get; set; }
    public List<EnrolledOperatorSummary> EnrolledOperators { get; set; } = new();

    // Proxied mTLS HTTP Response Fields
    public int HttpStatusCode { get; set; }
    public string? ResponseContentType { get; set; }
    public byte[]? ResponseBodyBytes { get; set; }
    public int? RemainingTtlSeconds { get; set; }

    // Loopback Media Stream Relay Fields (127.0.0.1:<ephemeral>/stream/<64-hex-ticket>)
    public string? MediaTicketId { get; set; }
    public string? LoopbackStreamUrl { get; set; }

    // Machine Vault v4 Anti-Tamper Posture
    public int VaultSchemaVersion { get; set; }
    public ulong VaultGeneration { get; set; }
    public bool IsAuthorityPinned { get; set; }
    public bool IsKernelImmutableLocked { get; set; }
    public string? DecommissionUnlockedUntilUtc { get; set; }

    // Agnostic Endpoint Keeper & CTST Binary TLV Mux Summary
    public bool EndpointAgentConnected { get; set; }
    public string? EndpointStatusSummary { get; set; }
}
// ==============================================================================
// [LANDMARK END: SECTION_1_DAEMON_IPC_DTO_CONTRACTS]
// ==============================================================================

// ==============================================================================
// SECTION 2: LENGTH-PREFIXED FRAMING & CROSS-PLATFORM CLIENT BRIDGE
// Uses Windows NamedPipe ("CTSZeroTrustBridge") on Windows and AF_UNIX
// ("/run/cts-zte/daemon.sock" or "/var/run/cts-zte/daemon.sock") on Linux/macOS.
// ==============================================================================
public static class DaemonIpcTransport
{
    public const string WindowsPipeName = "CTSZeroTrustBridge";
    public const int MaxFrameBytes = 12 * 1024 * 1024; // 12 MiB cap (covers 5 MiB avatars + JSON overhead)

    public static string GetUnixSocketPath()
    {
        string? envOverride = Environment.GetEnvironmentVariable("CTS_DAEMON_SOCKET")?.Trim();
        if (!string.IsNullOrEmpty(envOverride))
        {
            return envOverride;
        }

        return OperatingSystem.IsMacOS()
            ? "/var/run/cts-zte/daemon.sock"
            : "/run/cts-zte/daemon.sock";
    }

    public static async Task WriteFrameAsync(Stream stream, byte[] utf8Payload, CancellationToken ct)
    {
        if (utf8Payload.Length == 0 || utf8Payload.Length > MaxFrameBytes)
        {
            throw new InvalidOperationException($"IPC frame size {utf8Payload.Length} outside permitted bounds.");
        }

        byte[] lengthPrefix = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lengthPrefix, utf8Payload.Length);

        await stream.WriteAsync(lengthPrefix.AsMemory(0, 4), ct).ConfigureAwait(false);
        await stream.WriteAsync(utf8Payload.AsMemory(), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<byte[]> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        byte[] lengthPrefix = new byte[4];
        await ReadExactAsync(stream, lengthPrefix, ct).ConfigureAwait(false);

        int payloadLength = BinaryPrimitives.ReadInt32BigEndian(lengthPrefix);
        if (payloadLength <= 0 || payloadLength > MaxFrameBytes)
        {
            throw new InvalidDataException($"CWE-20 Rejection: Invalid IPC frame length ({payloadLength} bytes).");
        }

        byte[] buffer = new byte[payloadLength];
        await ReadExactAsync(stream, buffer, ct).ConfigureAwait(false);
        return buffer;
    }

    private static async Task ReadExactAsync(Stream stream, byte[] target, CancellationToken ct)
    {
        int offset = 0;
        while (offset < target.Length)
        {
            int read = await stream.ReadAsync(target.AsMemory(offset, target.Length - offset), ct).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException("IPC peer closed stream mid-frame.");
            }
            offset += read;
        }
    }

    // ==========================================================================
    // [LANDMARK START: SECTION_IPC_CLIENT_SEND_FRAME]
    // Sends a single length-prefixed request frame from userspace UI to the
    // privileged Daemon and awaits the response across Windows, Linux, or macOS.
    // Catches OS-specific transport failures (such as Linux SocketException 99
    // when daemon.sock is absent or 13 on EACCES) and returns a structured
    // DaemonIpcResponse instead of crashing async void UI callers.
    // ==========================================================================
    /// <summary>
    /// Sends a single request frame from userspace UI to the privileged Daemon
    /// and awaits the Daemon's response across Windows, Linux, or macOS.
    /// </summary>
    public static async Task<DaemonIpcResponse> SendToDaemonAsync(
        DaemonIpcRequest request,
        int timeoutMs = 20_000,
        CancellationToken externalToken = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        cts.CancelAfter(timeoutMs);

        CtsDiagnostics.Trace("CTS-IPC-CLIENT", $"Dispatching IPC operation '{request.Operation}' (timeout={timeoutMs}ms)...");

        byte[] reqBytes = JsonSerializer.SerializeToUtf8Bytes(request);

        try
        {
            if (OperatingSystem.IsWindows())
            {
                CtsDiagnostics.Trace("CTS-IPC-CLIENT", $"Connecting to Windows NamedPipe '{WindowsPipeName}'...");
                await using var pipe = new NamedPipeClientStream(
                    ".",
                    WindowsPipeName,
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous);

                await pipe.ConnectAsync(cts.Token).ConfigureAwait(false);
                CtsDiagnostics.Trace("CTS-IPC-CLIENT", $"NamedPipe connected. Writing {reqBytes.Length} byte frame for '{request.Operation}'...");
                await WriteFrameAsync(pipe, reqBytes, cts.Token).ConfigureAwait(false);

                byte[] respBytes = await ReadFrameAsync(pipe, cts.Token).ConfigureAwait(false);
                CtsDiagnostics.Trace("CTS-IPC-CLIENT", $"Received {respBytes.Length} byte response frame for '{request.Operation}'.");

                return JsonSerializer.Deserialize<DaemonIpcResponse>(respBytes)
                       ?? new DaemonIpcResponse { Success = false, ErrorMessage = "Empty IPC response from Daemon." };
            }
            else
            {
                string sockPath = GetUnixSocketPath();
                CtsDiagnostics.Trace("CTS-IPC-CLIENT", $"Connecting to AF_UNIX socket '{sockPath}' for '{request.Operation}'...");

                using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(sockPath), cts.Token).ConfigureAwait(false);

                CtsDiagnostics.Trace("CTS-IPC-CLIENT", $"AF_UNIX connected. Writing {reqBytes.Length} byte frame for '{request.Operation}'...");
                await using var netStream = new NetworkStream(socket, ownsSocket: false);
                await WriteFrameAsync(netStream, reqBytes, cts.Token).ConfigureAwait(false);

                byte[] respBytes = await ReadFrameAsync(netStream, cts.Token).ConfigureAwait(false);
                CtsDiagnostics.Trace("CTS-IPC-CLIENT", $"Received {respBytes.Length} byte response frame for '{request.Operation}'.");

                return JsonSerializer.Deserialize<DaemonIpcResponse>(respBytes)
                       ?? new DaemonIpcResponse { Success = false, ErrorMessage = "Empty IPC response from Daemon." };
            }
        }
        catch (SocketException sockEx)
        {
            // On Linux, .NET maps ENOENT (missing .sock file) to AddressNotAvailable (errno 99)
            // and EACCES (root-only socket permissions) to AccessDenied (errno 13).
            string sockPath = GetUnixSocketPath();
            string hint = sockEx.SocketErrorCode switch
            {
                SocketError.AddressNotAvailable or SocketError.ConnectionRefused =>
                    $"Privileged Daemon socket '{sockPath}' is not active (is cts-zte-daemon running?).",
                SocketError.AccessDenied =>
                    $"Permission denied on '{sockPath}' (verify socket mode/group allows desktop user access).",
                _ =>
                    $"Unix socket failure on '{sockPath}' ({sockEx.SocketErrorCode} / errno {sockEx.NativeErrorCode}): {sockEx.Message}"
            };

            CtsDiagnostics.Warn("CTS-IPC-CLIENT", $"IPC SocketException during '{request.Operation}': {hint}");
            return new DaemonIpcResponse { Success = false, ErrorMessage = hint };
        }
        catch (UnauthorizedAccessException authEx)
        {
            CtsDiagnostics.Warn("CTS-IPC-CLIENT", $"IPC permission denied during '{request.Operation}': {authEx.Message}");
            return new DaemonIpcResponse
            {
                Success = false,
                ErrorMessage = $"IPC permission denied contacting Privileged Daemon: {authEx.Message}"
            };
        }
        catch (OperationCanceledException) when (!externalToken.IsCancellationRequested)
        {
            CtsDiagnostics.Warn("CTS-IPC-CLIENT", $"IPC operation '{request.Operation}' timed out after {timeoutMs}ms.");
            return new DaemonIpcResponse
            {
                Success = false,
                ErrorMessage = $"Timed out waiting for Privileged Daemon ({timeoutMs} ms)."
            };
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or JsonException or InvalidDataException)
        {
            CtsDiagnostics.Error("CTS-IPC-CLIENT", $"IPC transport failure during '{request.Operation}': {ex.GetType().Name} - {ex.Message}");
            return new DaemonIpcResponse
            {
                Success = false,
                ErrorMessage = $"Daemon IPC error: {ex.Message}"
            };
        }
        finally
        {
            // Scrub request buffer in case it carried an onboarding secret or password JSON
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(reqBytes);
        }
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_IPC_CLIENT_SEND_FRAME]
    // ==========================================================================
}