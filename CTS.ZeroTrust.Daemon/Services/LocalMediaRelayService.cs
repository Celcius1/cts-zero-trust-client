// ==============================================================================
// CTS ZERO TRUST ENGINE - LOOPBACK-ONLY mTLS 1.3 MEDIA STREAM & EXPORT RELAY
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================
// SECURITY ARCHITECTURE:
//   * Binds strictly to IPAddress.Loopback (127.0.0.1) on an OS-assigned
//     ephemeral port (0) so remote network peers cannot reach the listener.
//   * Requires a 256-bit CSPRNG hex ticket (/stream/<64-hex>) stored exclusively
//     in RAM with sliding lease expiry and immediate revocation on logout.
//   * Pipes unbounded live fMP4 feeds, HTTP 206 Partial Content Range seeks,
//     and multi-gigabyte MP4 exports directly from Plane B mTLS 1.3 to host
//     LibVLC or disk without buffering into RAM or exposing mTLS private keys.
// ==============================================================================

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CTS.ZeroTrust.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CTS.ZeroTrust.Daemon.Services;

public sealed class LocalMediaRelayService : BackgroundService
{
    // ==========================================================================
    // [LANDMARK START: SECTION_MEDIA_RELAY_TICKET_STATE]
    // RAM-only cryptographic stream ticket model & listener fields
    // ==========================================================================
    private const int MaxHttpHeaderBytes = 8192; // 8 KiB CWE-20 header ceiling
    private const int StreamCopyBufferSize = 16 * 1024; // Low-latency 16 KiB pipe chunks

    private sealed class MediaStreamTicket
    {
        public required string TicketId { get; init; }
        public required string UpstreamMethod { get; init; }
        public required string RelativePathAndQuery { get; init; }
        public required string BearerToken { get; init; }
        public string ContentType { get; init; } = "application/json";
        public byte[]? PostBodyBytes { get; set; }
        public bool IsSilentPoll { get; init; }
        public bool SingleUse { get; init; }
        public int LeaseSeconds { get; init; }

        private long _expiresUnixSeconds;
        private int _consumedFlag;

        public MediaStreamTicket(int leaseSeconds)
        {
            LeaseSeconds = leaseSeconds;
            RollExpiry();
        }

        public bool IsExpired => DateTimeOffset.UtcNow.ToUnixTimeSeconds() > Interlocked.Read(ref _expiresUnixSeconds);

        public void RollExpiry() =>
            Interlocked.Exchange(ref _expiresUnixSeconds, DateTimeOffset.UtcNow.AddSeconds(LeaseSeconds).ToUnixTimeSeconds());

        public bool TryConsumeIfSingleUse()
        {
            if (!SingleUse)
            {
                RollExpiry();
                return true;
            }
            return Interlocked.CompareExchange(ref _consumedFlag, 1, 0) == 0;
        }

        public void ScrubSensitiveBytes()
        {
            if (PostBodyBytes is { Length: > 0 })
            {
                CryptographicOperations.ZeroMemory(PostBodyBytes);
                PostBodyBytes = null;
            }
        }
    }

    private readonly ILogger<LocalMediaRelayService> _logger;
    private readonly MtlsGatewayService _mtlsGateway;
    private readonly ConcurrentDictionary<string, MediaStreamTicket> _tickets = new(StringComparer.Ordinal);
    private readonly object _listenerLock = new();

    private TcpListener? _loopbackListener;
    private volatile int _boundLoopbackPort;

    public LocalMediaRelayService(
        ILogger<LocalMediaRelayService> logger,
        MtlsGatewayService mtlsGateway)
    {
        _logger = logger;
        _mtlsGateway = mtlsGateway;
    }

    public int BoundLoopbackPort => _boundLoopbackPort;
    // ==========================================================================
    // [LANDMARK END: SECTION_MEDIA_RELAY_TICKET_STATE]
    // ==========================================================================

    // ==========================================================================
    // [LANDMARK START: SECTION_MEDIA_RELAY_TICKET_MINT_AND_REVOKE]
    // Mints 256-bit CSPRNG RAM tickets and revokes/zero-wipes expired tickets
    // ==========================================================================
    public DaemonIpcResponse MintTicket(DaemonIpcRequest req)
    {
        EnsureLoopbackListenerBound();
        if (_boundLoopbackPort <= 0)
        {
            return new DaemonIpcResponse
            {
                Success = false,
                HttpStatusCode = 503,
                ErrorMessage = "Local loopback media relay listener is not active."
            };
        }

        if (!MtlsGatewayService.ValidateRelativeGatewayPath(req.RelativePathAndQuery, out string cleanPath, out string? pathErr))
        {
            return new DaemonIpcResponse
            {
                Success = false,
                HttpStatusCode = 400,
                ErrorMessage = pathErr
            };
        }

        if (string.IsNullOrWhiteSpace(req.BearerToken))
        {
            return new DaemonIpcResponse
            {
                Success = false,
                HttpStatusCode = 401,
                ErrorMessage = "CWE-20 Rejection: Media stream ticket requires an active Bearer token."
            };
        }

        string method = (req.HttpMethod ?? "GET").Trim().ToUpperInvariant();
        if (method is not ("GET" or "POST"))
        {
            return new DaemonIpcResponse
            {
                Success = false,
                HttpStatusCode = 405,
                ErrorMessage = "CWE-20 Rejection: Media stream ticket permits only GET or POST."
            };
        }

        int leaseSec = Math.Clamp(req.MediaTicketLeaseSeconds ?? 900, 30, 7200);
        bool singleUse = method == "POST";

        Span<byte> randomBytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(randomBytes);
        string ticketId = Convert.ToHexString(randomBytes).ToLowerInvariant();
        CryptographicOperations.ZeroMemory(randomBytes);

        byte[]? clonedBody = null;
        if (method == "POST" && req.BodyBytes is { Length: > 0 })
        {
            clonedBody = new byte[req.BodyBytes.Length];
            Buffer.BlockCopy(req.BodyBytes, 0, clonedBody, 0, req.BodyBytes.Length);
        }

        var ticket = new MediaStreamTicket(leaseSec)
        {
            TicketId = ticketId,
            UpstreamMethod = method,
            RelativePathAndQuery = cleanPath,
            BearerToken = req.BearerToken.Trim(),
            ContentType = string.IsNullOrWhiteSpace(req.ContentType) ? "application/json" : req.ContentType.Trim(),
            PostBodyBytes = clonedBody,
            IsSilentPoll = req.IsSilentPoll,
            SingleUse = singleUse
        };

        _tickets[ticketId] = ticket;
        string loopbackUrl = $"http://127.0.0.1:{_boundLoopbackPort}/stream/{ticketId}";

        CtsDiagnostics.Trace("CTS-MEDIA-RELAY",
            $"Minted {(singleUse ? "single-use" : "sliding")} stream ticket for {method} {cleanPath} (lease={leaseSec}s, port={_boundLoopbackPort}).");

        return new DaemonIpcResponse
        {
            Success = true,
            HttpStatusCode = 200,
            MediaTicketId = ticketId,
            LoopbackStreamUrl = loopbackUrl
        };
    }

    public DaemonIpcResponse RevokeTicket(string? ticketId)
    {
        if (string.IsNullOrWhiteSpace(ticketId))
        {
            return new DaemonIpcResponse { Success = false, ErrorMessage = "Missing MediaTicketId." };
        }

        string trimmed = ticketId.Trim();
        if (trimmed == "*" || trimmed.Equals("ALL", StringComparison.OrdinalIgnoreCase))
        {
            int count = RevokeAllTickets();
            CtsDiagnostics.Trace("CTS-MEDIA-RELAY", $"Revoked all ({count}) active media stream tickets.");
            return new DaemonIpcResponse { Success = true, HttpStatusCode = 200 };
        }

        if (_tickets.TryRemove(trimmed, out MediaStreamTicket? removed))
        {
            removed.ScrubSensitiveBytes();
            CtsDiagnostics.Trace("CTS-MEDIA-RELAY", $"Revoked media stream ticket '{trimmed[..8]}...'.");
        }

        return new DaemonIpcResponse { Success = true, HttpStatusCode = 200 };
    }

    public int RevokeAllTickets()
    {
        int removedCount = 0;
        foreach (string key in _tickets.Keys)
        {
            if (_tickets.TryRemove(key, out MediaStreamTicket? t))
            {
                t.ScrubSensitiveBytes();
                removedCount++;
            }
        }
        return removedCount;
    }

    private void SweepExpiredTickets()
    {
        foreach (var (key, ticket) in _tickets)
        {
            if (ticket.IsExpired && _tickets.TryRemove(key, out MediaStreamTicket? expired))
            {
                expired.ScrubSensitiveBytes();
                CtsDiagnostics.Trace("CTS-MEDIA-RELAY", $"Reaped expired media ticket '{key[..8]}...'.");
            }
        }
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_MEDIA_RELAY_TICKET_MINT_AND_REVOKE]
    // ==========================================================================

    // ==========================================================================
    // [LANDMARK START: SECTION_MEDIA_RELAY_LOOPBACK_ACCEPT_LOOP]
    // Ephemeral 127.0.0.1 TcpListener accept loop & background ticket reaper
    // ==========================================================================
    private void EnsureLoopbackListenerBound()
    {
        if (_boundLoopbackPort > 0 && _loopbackListener != null)
        {
            return;
        }

        lock (_listenerLock)
        {
            if (_boundLoopbackPort > 0 && _loopbackListener != null)
            {
                return;
            }

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(64);
            _loopbackListener = listener;
            _boundLoopbackPort = ((IPEndPoint)listener.LocalEndpoint).Port;

            _logger.LogInformation("[CTS-MEDIA-RELAY] Loopback mTLS stream relay bound strictly to 127.0.0.1:{Port}.",
                _boundLoopbackPort);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        EnsureLoopbackListenerBound();

        using var reaperTimer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        Task reaperTask = Task.Run(async () =>
        {
            try
            {
                while (await reaperTimer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                {
                    SweepExpiredTickets();
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
        }, stoppingToken);

        try
        {
            while (!stoppingToken.IsCancellationRequested && _loopbackListener != null)
            {
                TcpClient client = await _loopbackListener.AcceptTcpClientAsync(stoppingToken).ConfigureAwait(false);
                _ = Task.Run(() => HandleLoopbackHttpClientAsync(client, stoppingToken), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[CTS-MEDIA-RELAY] Loopback accept loop fault.");
        }
        finally
        {
            RevokeAllTickets();
            lock (_listenerLock)
            {
                _loopbackListener?.Stop();
                _loopbackListener = null;
                _boundLoopbackPort = 0;
            }
            await reaperTask.ConfigureAwait(false);
        }
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_MEDIA_RELAY_LOOPBACK_ACCEPT_LOOP]
    // ==========================================================================

    // ==========================================================================
    // [LANDMARK START: SECTION_MEDIA_RELAY_HTTP11_PIPE_HANDLER]
    // Parses loopback HTTP/1.1 request, validates 256-bit ticket & Range header,
    // and pipes Plane B mTLS 1.3 bytes directly to LibVLC / file downloader.
    // ==========================================================================
    private async Task HandleLoopbackHttpClientAsync(TcpClient tcpClient, CancellationToken daemonStopToken)
    {
        using (tcpClient)
        {
            tcpClient.NoDelay = true; // Disable Nagle buffering for low-latency live fMP4 frames

            // Enforce strict defense-in-depth check that peer is 127.0.0.1
            if (tcpClient.Client.RemoteEndPoint is not IPEndPoint remoteEp || !IPAddress.IsLoopback(remoteEp.Address))
            {
                CtsDiagnostics.Warn("CTS-MEDIA-RELAY", "Blocked non-loopback connection attempt.");
                return;
            }

            await using NetworkStream clientStream = tcpClient.GetStream();

            var (parsedOk, clientMethod, ticketHex, rangeHeader) = await TryReadLoopbackHttpHeadersAsync(clientStream, daemonStopToken)
                .ConfigureAwait(false);

            if (!parsedOk)
            {
                await WriteSimpleHttpErrorAsync(clientStream, 400, "Bad Request", "Malformed loopback stream request.", daemonStopToken)
                    .ConfigureAwait(false);
                return;
            }

            if (clientMethod is not ("GET" or "HEAD"))
            {
                await WriteSimpleHttpErrorAsync(clientStream, 405, "Method Not Allowed", "Only GET or HEAD allowed on loopback stream.", daemonStopToken)
                    .ConfigureAwait(false);
                return;
            }

            if (!CtsValidate.IsValidSha256Hex(ticketHex) ||
                !_tickets.TryGetValue(ticketHex, out MediaStreamTicket? ticket) ||
                ticket.IsExpired)
            {
                if (!string.IsNullOrEmpty(ticketHex) && _tickets.TryRemove(ticketHex, out MediaStreamTicket? stale))
                {
                    stale.ScrubSensitiveBytes();
                }

                CtsDiagnostics.Warn("CTS-MEDIA-RELAY", "Rejected unknown or expired loopback media stream ticket.");
                await WriteSimpleHttpErrorAsync(clientStream, 403, "Forbidden", "Invalid or expired media stream ticket.", daemonStopToken)
                    .ConfigureAwait(false);
                return;
            }

            bool isHeadProbe = clientMethod == "HEAD";
            if (!isHeadProbe && !ticket.TryConsumeIfSingleUse())
            {
                _tickets.TryRemove(ticketHex, out _);
                ticket.ScrubSensitiveBytes();
                await WriteSimpleHttpErrorAsync(clientStream, 410, "Gone", "Single-use media ticket already consumed.", daemonStopToken)
                    .ConfigureAwait(false);
                return;
            }

            HttpResponseMessage? upstreamResp = null;
            try
            {
                var (resp, errCode, errMsg) = await _mtlsGateway.OpenUpstreamMediaStreamAsync(
                    ticket.UpstreamMethod,
                    ticket.RelativePathAndQuery,
                    ticket.BearerToken,
                    ticket.ContentType,
                    ticket.PostBodyBytes,
                    rangeHeader,
                    ticket.IsSilentPoll,
                    headOnly: isHeadProbe,
                    daemonStopToken).ConfigureAwait(false);

                if (ticket.SingleUse && !isHeadProbe)
                {
                    _tickets.TryRemove(ticketHex, out _);
                    ticket.ScrubSensitiveBytes();
                }

                if (resp == null)
                {
                    await WriteSimpleHttpErrorAsync(clientStream, errCode, "Bad Gateway", errMsg ?? "Upstream stream failed.", daemonStopToken)
                        .ConfigureAwait(false);
                    return;
                }

                upstreamResp = resp;
                int statusCode = (int)upstreamResp.StatusCode;
                string reasonPhrase = string.IsNullOrWhiteSpace(upstreamResp.ReasonPhrase) ? "OK" : upstreamResp.ReasonPhrase;
                string respContentType = upstreamResp.Content.Headers.ContentType?.ToString() ?? "video/mp4";
                long? contentLength = upstreamResp.Content.Headers.ContentLength;
                string? contentRange = upstreamResp.Content.Headers.ContentRange?.ToString();

                var hdr = new StringBuilder(256);
                hdr.Append(CultureInfo.InvariantCulture, $"HTTP/1.1 {statusCode} {reasonPhrase}\r\n");
                hdr.Append(CultureInfo.InvariantCulture, $"Content-Type: {respContentType}\r\n");
                if (contentLength.HasValue && contentLength.Value >= 0)
                {
                    hdr.Append(CultureInfo.InvariantCulture, $"Content-Length: {contentLength.Value}\r\n");
                    hdr.Append("Accept-Ranges: bytes\r\n");
                }
                if (!string.IsNullOrWhiteSpace(contentRange))
                {
                    hdr.Append(CultureInfo.InvariantCulture, $"Content-Range: {contentRange}\r\n");
                }
                hdr.Append("Cache-Control: no-store, no-cache, must-revalidate\r\n");
                hdr.Append("Connection: close\r\n\r\n");

                byte[] headerBytes = Encoding.ASCII.GetBytes(hdr.ToString());
                await clientStream.WriteAsync(headerBytes.AsMemory(), daemonStopToken).ConfigureAwait(false);
                await clientStream.FlushAsync(daemonStopToken).ConfigureAwait(false);

                if (isHeadProbe)
                {
                    return;
                }

                await using Stream upstreamBody = await upstreamResp.Content.ReadAsStreamAsync(daemonStopToken).ConfigureAwait(false);
                byte[] pipeBuffer = ArrayPool<byte>.Shared.Rent(StreamCopyBufferSize);
                try
                {
                    while (!daemonStopToken.IsCancellationRequested)
                    {
                        int bytesRead = await upstreamBody.ReadAsync(pipeBuffer.AsMemory(0, StreamCopyBufferSize), daemonStopToken)
                            .ConfigureAwait(false);

                        if (bytesRead <= 0)
                        {
                            break;
                        }

                        await clientStream.WriteAsync(pipeBuffer.AsMemory(0, bytesRead), daemonStopToken).ConfigureAwait(false);
                        await clientStream.FlushAsync(daemonStopToken).ConfigureAwait(false);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(pipeBuffer);
                }

                CtsDiagnostics.Trace("CTS-MEDIA-RELAY", $"Completed stream session for {ticket.RelativePathAndQuery}.");
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or HttpRequestException)
            {
                // Normal teardown when operator switches tabs, scrubs timeline, or stops LibVLC player
                CtsDiagnostics.Trace("CTS-MEDIA-RELAY", $"Loopback media pipe closed ({ticket.RelativePathAndQuery}): {ex.Message}");
            }
            finally
            {
                upstreamResp?.Dispose();
            }
        }
    }

    private static async Task<(bool Success, string Method, string TicketHex, string? RangeHeader)> TryReadLoopbackHttpHeadersAsync(
        NetworkStream stream,
        CancellationToken ct)
    {
        using var headerTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerTimeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

        byte[] buf = new byte[MaxHttpHeaderBytes];
        int total = 0;
        int headerEndIdx = -1;

        try
        {
            while (total < MaxHttpHeaderBytes)
            {
                int read = await stream.ReadAsync(buf.AsMemory(total, MaxHttpHeaderBytes - total), headerTimeoutCts.Token)
                    .ConfigureAwait(false);

                if (read <= 0)
                {
                    return (false, string.Empty, string.Empty, null);
                }

                total += read;
                headerEndIdx = FindCrLfCrLf(buf.AsSpan(0, total));
                if (headerEndIdx >= 0)
                {
                    break;
                }
            }
        }
        catch
        {
            return (false, string.Empty, string.Empty, null);
        }

        if (headerEndIdx < 0)
        {
            return (false, string.Empty, string.Empty, null);
        }

        string headerText = Encoding.ASCII.GetString(buf, 0, headerEndIdx);
        string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
        {
            return (false, string.Empty, string.Empty, null);
        }

        string[] reqParts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (reqParts.Length < 2)
        {
            return (false, string.Empty, string.Empty, null);
        }

        string method = reqParts[0].Trim().ToUpperInvariant();
        string rawTarget = reqParts[1].Trim();
        int qIdx = rawTarget.IndexOf('?');
        if (qIdx >= 0)
        {
            rawTarget = rawTarget[..qIdx];
        }

        const string prefix = "/stream/";
        if (!rawTarget.StartsWith(prefix, StringComparison.Ordinal))
        {
            return (false, method, string.Empty, null);
        }

        string ticketHex = rawTarget[prefix.Length..].Trim().ToLowerInvariant();
        string? rangeHeader = null;

        for (int i = 1; i < lines.Length; i++)
        {
            if (lines[i].StartsWith("Range:", StringComparison.OrdinalIgnoreCase))
            {
                string candidate = lines[i][6..].Trim();
                if (MtlsGatewayService.IsValidByteRangeHeader(candidate))
                {
                    rangeHeader = candidate;
                }
                break;
            }
        }

        return (true, method, ticketHex, rangeHeader);
    }

    private static int FindCrLfCrLf(ReadOnlySpan<byte> span)
    {
        for (int i = 0; i <= span.Length - 4; i++)
        {
            if (span[i] == '\r' && span[i + 1] == '\n' && span[i + 2] == '\r' && span[i + 3] == '\n')
            {
                return i;
            }
        }
        return -1;
    }

    private static async Task WriteSimpleHttpErrorAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        string message,
        CancellationToken ct)
    {
        try
        {
            byte[] body = Encoding.UTF8.GetBytes(message);
            string hdr = $"HTTP/1.1 {statusCode} {reason}\r\n" +
                         "Content-Type: text/plain; charset=utf-8\r\n" +
                         $"Content-Length: {body.Length}\r\n" +
                         "Connection: close\r\n\r\n";
            byte[] hdrBytes = Encoding.ASCII.GetBytes(hdr);
            await stream.WriteAsync(hdrBytes.AsMemory(), ct).ConfigureAwait(false);
            await stream.WriteAsync(body.AsMemory(), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        catch
        {
        }
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_MEDIA_RELAY_HTTP11_PIPE_HANDLER]
    // ==========================================================================
}