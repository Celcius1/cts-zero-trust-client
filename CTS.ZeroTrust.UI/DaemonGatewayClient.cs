// ==============================================================================
// CTS ZERO TRUST ENGINE - USERSPACE TO PRIVILEGED DAEMON mTLS IPC CLIENT
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================

using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CTS.ZeroTrust.Core;

namespace CTS.ZeroTrust.UI;

public sealed class GatewayApiResult
{
    public bool IsSuccess => StatusCode is >= 200 and < 300;
    public int StatusCode { get; init; }
    public string ContentType { get; init; } = "application/json";
    public byte[] RawBytes { get; init; } = Array.Empty<byte>();
    public string BodyText => RawBytes.Length == 0 ? string.Empty : Encoding.UTF8.GetString(RawBytes);
    public string? TransportError { get; init; }
}

public sealed class DaemonGatewayClient
{
    // ==========================================================================
    // [LANDMARK START: SECTION_GATEWAY_CLIENT_SESSION_SCOPE]
    // RAM-only session & tenancy scope; wiped on logout, TTL expiry, or exit
    // Cel-Tech-Serv Pty Ltd - CTS Zero Trust Engine (AGPL-3.0-or-later)
    // ==========================================================================
    private string _bearerToken = string.Empty;

    public string CurrentUserId { get; private set; } = string.Empty;
    public string CurrentUsername { get; private set; } = string.Empty;
    public string CurrentRole { get; private set; } = string.Empty;
    public string CurrentTenancyId { get; private set; } = "root";
    public string CurrentTenancyTier { get; private set; } = "ROOT";
    public bool IsServerOwner { get; private set; }
    public bool IsAuthenticated => !string.IsNullOrEmpty(_bearerToken);

    // Fired whenever X-CTS-TTL-Remaining arrives from the C++20 gateway
    public event Action<int>? OnTtlUpdated;

    // Fired when the server enforces Dual-TTL auto-logout (401) or Anti-Scrape quarantine (429)
    public event Action<string>? OnSessionTerminated;

    public void SetAuthenticatedSession(
        string token,
        string userId,
        string username,
        string role,
        int initialTtlSeconds,
        string tenancyId = "root",
        string tenancyTier = "ROOT",
        bool isServerOwner = false)
    {
        _bearerToken = token;
        CurrentUserId = userId;
        CurrentUsername = username;
        CurrentRole = role;
        CurrentTenancyId = string.IsNullOrWhiteSpace(tenancyId) ? "root" : tenancyId.Trim();
        CurrentTenancyTier = string.IsNullOrWhiteSpace(tenancyTier) ? "ROOT" : tenancyTier.Trim();
        IsServerOwner = isServerOwner;

        CtsDiagnostics.Trace("CTS-UI-AUTH",
            $"Session bound in RAM: user=@{CurrentUsername} role={CurrentRole} tenancy={CurrentTenancyId} ({CurrentTenancyTier})");
        OnTtlUpdated?.Invoke(initialTtlSeconds);
    }

    public void ClearSession()
    {
        bool hadActiveSession = !string.IsNullOrEmpty(_bearerToken);
        _bearerToken = string.Empty;
        CurrentUserId = string.Empty;
        CurrentUsername = string.Empty;
        CurrentRole = string.Empty;
        CurrentTenancyId = "root";
        CurrentTenancyTier = "ROOT";
        IsServerOwner = false;
        InvalidateReadBurstCache();

        if (hadActiveSession)
        {
            _ = RevokeMediaStreamTicketAsync("*");
        }
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_GATEWAY_CLIENT_SESSION_SCOPE]
    // ==========================================================================

    public Task<DaemonIpcResponse> GetVaultStatusAsync(CancellationToken ct = default) =>
        DaemonIpcTransport.SendToDaemonAsync(new DaemonIpcRequest { Operation = DaemonIpcOp.GetVaultStatus }, 10_000, ct);

    public Task<DaemonIpcResponse> EnsureTunnelUpAsync(CancellationToken ct = default) =>
        DaemonIpcTransport.SendToDaemonAsync(new DaemonIpcRequest { Operation = DaemonIpcOp.EnsureTunnelUp }, 25_000, ct);

    public Task<DaemonIpcResponse> AdoptCaiAsync(string caiBase64, string unlockSecret, string? displayName, CancellationToken ct = default) =>
        DaemonIpcTransport.SendToDaemonAsync(new DaemonIpcRequest
        {
            Operation = DaemonIpcOp.AdoptCai,
            CaiBase64Payload = caiBase64,
            UnlockSecret = unlockSecret,
            OperatorDisplayName = displayName
        }, 45_000, ct);

    // ==========================================================================
    // [LANDMARK START: SECTION_GATEWAY_GET_COALESCING_AND_BURST_CACHE]
    // Single-flight GET deduplication & 450ms mutation-invalidated burst cache
    // Prevents multi-StatCard & multi-widget SDUI refreshes from tripping ZTE's
    // 120 req/60s anti-scrape circuit breaker.
    // ==========================================================================
    private const long GetBurstCacheWindowMs = 450;

    private sealed record CachedGetEntry(long TimestampMs, long MutationEpoch, GatewayApiResult Result);

    private readonly object _getCoalesceLock = new();
    private readonly Dictionary<string, Task<GatewayApiResult>> _inflightGets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CachedGetEntry> _recentGetCache = new(StringComparer.Ordinal);
    private long _mutationEpoch;

    public void InvalidateReadBurstCache()
    {
        Interlocked.Increment(ref _mutationEpoch);
        _recentGetCache.Clear();
        lock (_getCoalesceLock)
        {
            _inflightGets.Clear();
        }
    }

    private static bool IsMutatingGetPath(string path) =>
        path.Contains("/select-tree/", StringComparison.OrdinalIgnoreCase) ||
        path.Contains("/coa/inspect", StringComparison.OrdinalIgnoreCase);

    private static bool BypassGetCoalescing(string path) =>
        string.IsNullOrWhiteSpace(path) ||
        path.StartsWith("/api/v1/state", StringComparison.OrdinalIgnoreCase) ||
        path.Contains("cb=", StringComparison.OrdinalIgnoreCase) ||
        IsMutatingGetPath(path);

    public Task<GatewayApiResult> GetAsync(string relativePath, bool silentPoll = false, CancellationToken ct = default)
    {
        string cleanKey = relativePath?.Trim() ?? string.Empty;
        if (ct.CanBeCanceled || !IsAuthenticated || BypassGetCoalescing(cleanKey))
        {
            return SendAsync("GET", cleanKey, null, "application/json", silentPoll, false, ct);
        }

        long nowMs = Environment.TickCount64;
        long curEpoch = Volatile.Read(ref _mutationEpoch);

        if (_recentGetCache.TryGetValue(cleanKey, out CachedGetEntry? cached) &&
            cached.MutationEpoch == curEpoch &&
            (nowMs - cached.TimestampMs) <= GetBurstCacheWindowMs)
        {
            CtsDiagnostics.Trace("CTS-UI-COALESCE",
                $"Reused fresh burst-cached GET {cleanKey} (age={nowMs - cached.TimestampMs}ms).");
            return Task.FromResult(cached.Result);
        }

        Task<GatewayApiResult>? sharedTask;
        bool joinedExisting = false;
        lock (_getCoalesceLock)
        {
            if (_inflightGets.TryGetValue(cleanKey, out sharedTask))
            {
                joinedExisting = true;
            }
            else
            {
                long startEpoch = Volatile.Read(ref _mutationEpoch);
                sharedTask = ExecuteCoalescedGetCoreAsync(cleanKey, silentPoll, startEpoch);
                _inflightGets[cleanKey] = sharedTask;
            }
        }

        if (joinedExisting)
        {
            CtsDiagnostics.Trace("CTS-UI-COALESCE", $"Joined concurrent in-flight GET {cleanKey}.");
        }

        return sharedTask!;
    }

    private async Task<GatewayApiResult> ExecuteCoalescedGetCoreAsync(
        string cleanKey,
        bool silentPoll,
        long startEpoch)
    {
        try
        {
            GatewayApiResult res = await SendAsync(
                "GET",
                cleanKey,
                null,
                "application/json",
                silentPoll,
                false,
                CancellationToken.None).ConfigureAwait(false);

            if (res.IsSuccess &&
                IsAuthenticated &&
                res.RawBytes.Length <= 512 * 1024 &&
                res.ContentType.Contains("json", StringComparison.OrdinalIgnoreCase) &&
                Volatile.Read(ref _mutationEpoch) == startEpoch)
            {
                _recentGetCache[cleanKey] = new CachedGetEntry(Environment.TickCount64, startEpoch, res);
            }

            return res;
        }
        finally
        {
            lock (_getCoalesceLock)
            {
                _inflightGets.Remove(cleanKey);
            }
        }
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_GATEWAY_GET_COALESCING_AND_BURST_CACHE]
    // ==========================================================================

    public Task<GatewayApiResult> DeleteAsync(string relativePath, CancellationToken ct = default) =>
        SendAsync("DELETE", relativePath, null, "application/json", false, false, ct);

    public Task<GatewayApiResult> PostJsonAsync(string relativePath, object payload, CancellationToken ct = default) =>
        SendAsync("POST", relativePath, JsonSerializer.SerializeToUtf8Bytes(payload), "application/json", false, false, ct);

    public Task<GatewayApiResult> PutJsonAsync(string relativePath, object payload, bool allowEngineOverride = false, CancellationToken ct = default) =>
        SendAsync("PUT", relativePath, JsonSerializer.SerializeToUtf8Bytes(payload), "application/json", false, allowEngineOverride, ct);

    public Task<GatewayApiResult> SendRawJsonAsync(string httpMethod, string relativePath, string rawJson, CancellationToken ct = default) =>
        SendAsync(httpMethod, relativePath, Encoding.UTF8.GetBytes(rawJson), "application/json", false, false, ct);

    public Task<GatewayApiResult> PostBinaryAsync(string relativePath, byte[] binaryPayload, string contentType = "application/octet-stream", CancellationToken ct = default) =>
        SendAsync("POST", relativePath, binaryPayload, contentType, false, false, ct);

    // ==========================================================================
    // [LANDMARK START: SECTION_GATEWAY_MEDIA_STREAM_TICKETS]
    // Loopback mTLS 1.3 media stream ticket minting, revocation & large-file streaming
    // ==========================================================================
    private static readonly HttpClient LoopbackStreamHttp = new(new SocketsHttpHandler
    {
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    public sealed class MediaStreamLease
    {
        public bool Success { get; init; }
        public string TicketId { get; init; } = string.Empty;
        public string LoopbackUrl { get; init; } = string.Empty;
        public string? ErrorMessage { get; init; }
    }

    /// <summary>
    /// Mints a RAM-only 256-bit loopback media stream ticket inside the Privileged Daemon
    /// so host LibVLC can stream live fMP4 or HTTP 206 Range archive feeds over mTLS 1.3.
    /// </summary>
    public async Task<MediaStreamLease> MintMediaStreamAsync(
        string relativePathAndQuery,
        int leaseSeconds = 900,
        bool silentPoll = false,
        CancellationToken ct = default)
    {
        if (!IsAuthenticated)
        {
            return new MediaStreamLease { Success = false, ErrorMessage = "Not authenticated." };
        }

        CtsDiagnostics.Trace("CTS-UI-STREAM", $"Minting loopback media ticket for GET {relativePathAndQuery}...");

        DaemonIpcResponse resp = await DaemonIpcTransport.SendToDaemonAsync(new DaemonIpcRequest
        {
            Operation = DaemonIpcOp.MintMediaStreamTicket,
            HttpMethod = "GET",
            RelativePathAndQuery = relativePathAndQuery,
            BearerToken = _bearerToken,
            IsSilentPoll = silentPoll,
            MediaTicketLeaseSeconds = leaseSeconds
        }, 10_000, ct).ConfigureAwait(false);

        if (!resp.Success || string.IsNullOrWhiteSpace(resp.LoopbackStreamUrl))
        {
            return new MediaStreamLease
            {
                Success = false,
                ErrorMessage = resp.ErrorMessage ?? "Failed minting loopback stream ticket."
            };
        }

        return new MediaStreamLease
        {
            Success = true,
            TicketId = resp.MediaTicketId ?? string.Empty,
            LoopbackUrl = resp.LoopbackStreamUrl
        };
    }

    public async Task RevokeMediaStreamTicketAsync(string? ticketId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ticketId))
        {
            return;
        }

        try
        {
            await DaemonIpcTransport.SendToDaemonAsync(new DaemonIpcRequest
            {
                Operation = DaemonIpcOp.RevokeMediaStreamTicket,
                MediaTicketId = ticketId
            }, 5_000, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            CtsDiagnostics.Trace("CTS-UI-STREAM", $"Ticket revocation notice ({ticketId}): {ex.Message}");
        }
    }

    /// <summary>
    /// Streams arbitrarily large files (such as stitched OSVMS .mp4 archive clip exports)
    /// directly to disk via a single-use loopback ticket, bypassing the 12 MiB IPC frame cap.
    /// </summary>
    public async Task<(bool Success, string? ErrorMessage)> DownloadLargeStreamToAsync(
        string httpMethod,
        string relativePathAndQuery,
        object? jsonPayload,
        Stream destinationStream,
        Action<long>? onBytesCopied = null,
        CancellationToken ct = default)
    {
        if (!IsAuthenticated)
        {
            return (false, "Operator session is not authenticated.");
        }

        string normMethod = httpMethod.Trim().ToUpperInvariant();
        byte[]? bodyBytes = normMethod == "POST" && jsonPayload != null
            ? JsonSerializer.SerializeToUtf8Bytes(jsonPayload)
            : null;

        DaemonIpcResponse ticketResp = await DaemonIpcTransport.SendToDaemonAsync(new DaemonIpcRequest
        {
            Operation = DaemonIpcOp.MintMediaStreamTicket,
            HttpMethod = normMethod,
            RelativePathAndQuery = relativePathAndQuery,
            BearerToken = _bearerToken,
            ContentType = "application/json",
            BodyBytes = bodyBytes,
            MediaTicketLeaseSeconds = 600
        }, 15_000, ct).ConfigureAwait(false);

        if (!ticketResp.Success || string.IsNullOrWhiteSpace(ticketResp.LoopbackStreamUrl))
        {
            return (false, ticketResp.ErrorMessage ?? "Could not mint download stream ticket.");
        }

        try
        {
            using HttpResponseMessage httpResp = await LoopbackStreamHttp
                .GetAsync(ticketResp.LoopbackStreamUrl, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if (!httpResp.IsSuccessStatusCode)
            {
                string errText = await httpResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                return (false, string.IsNullOrWhiteSpace(errText)
                    ? $"Upstream server returned HTTP {(int)httpResp.StatusCode}."
                    : errText);
            }

            await using Stream src = await httpResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            byte[] buffer = new byte[64 * 1024];
            long totalCopied = 0;

            while (true)
            {
                int read = await src.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }
                await destinationStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                totalCopied += read;
                onBytesCopied?.Invoke(totalCopied);
            }

            await destinationStream.FlushAsync(ct).ConfigureAwait(false);
            CtsDiagnostics.Info("CTS-UI-STREAM", $"Streamed {totalCopied:N0} bytes to destination from {relativePathAndQuery}.");
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, $"Stream download interrupted: {ex.Message}");
        }
        finally
        {
            if (!string.IsNullOrEmpty(ticketResp.MediaTicketId))
            {
                await RevokeMediaStreamTicketAsync(ticketResp.MediaTicketId, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_GATEWAY_MEDIA_STREAM_TICKETS]
    // ==========================================================================

    private async Task<GatewayApiResult> SendAsync(
        string method,
        string relativePath,
        byte[]? bodyBytes,
        string contentType,
        bool silentPoll,
        bool allowEngineOverride,
        CancellationToken ct)
    {
        CtsDiagnostics.Trace("CTS-UI-API", $"{method} {relativePath} (silent={silentPoll})");
        bool isMutation = !method.Equals("GET", StringComparison.OrdinalIgnoreCase) || IsMutatingGetPath(relativePath);
        if (isMutation)
        {
            InvalidateReadBurstCache();
        }

        try
        {
            var req = new DaemonIpcRequest
            {
                Operation = DaemonIpcOp.ProxyMtlsRequest,
                HttpMethod = method,
                RelativePathAndQuery = relativePath,
                BearerToken = _bearerToken,
                ContentType = contentType,
                BodyBytes = bodyBytes,
                IsSilentPoll = silentPoll,
                AllowEngineOverride = allowEngineOverride
            };

            DaemonIpcResponse ipcResp = await DaemonIpcTransport.SendToDaemonAsync(req, 30_000, ct).ConfigureAwait(false);
            if (isMutation)
            {
                InvalidateReadBurstCache();
            }
            if (!ipcResp.Success && ipcResp.HttpStatusCode == 0)
            {
                return new GatewayApiResult
                {
                    StatusCode = 503,
                    TransportError = ipcResp.ErrorMessage ?? "Privileged Daemon unreachable."
                };
            }

            if (ipcResp.RemainingTtlSeconds.HasValue)
            {
                OnTtlUpdated?.Invoke(ipcResp.RemainingTtlSeconds.Value);
            }

            var result = new GatewayApiResult
            {
                StatusCode = ipcResp.HttpStatusCode,
                ContentType = ipcResp.ResponseContentType ?? "application/json",
                RawBytes = ipcResp.ResponseBodyBytes ?? Array.Empty<byte>(),
                TransportError = ipcResp.ErrorMessage
            };

            // Inspect 401 / 429 security enforcement triggers (skipping unauthenticated login POST)
            if (IsAuthenticated && !relativePath.StartsWith("/api/v1/auth/login", StringComparison.OrdinalIgnoreCase))
            {
                if (result.StatusCode == 401)
                {
                    string reason = ExtractJsonField(result.BodyText, "error")
                                    ?? "Session TTL expired. Auto-logout enforced.";
                    ClearSession();
                    OnSessionTerminated?.Invoke(reason);
                }
                else if (result.StatusCode == 429 && result.BodyText.Contains("ANTISCRAPE_QUARANTINE_TRIPPED", StringComparison.Ordinal))
                {
                    string reason = ExtractJsonField(result.BodyText, "error")
                                    ?? "Anti-scraping circuit breaker tripped. Session quarantined.";
                    ClearSession();
                    OnSessionTerminated?.Invoke(reason);
                }
            }

            return result;
        }
        catch (Exception ex)
        {
            CtsDiagnostics.Error("CTS-UI-API", $"IPC proxy failure on {method} {relativePath}: {ex.Message}");
            return new GatewayApiResult
            {
                StatusCode = 503,
                TransportError = $"Local Daemon IPC error: {ex.Message}"
            };
        }
    }

    public static string? ExtractJsonField(string json, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty(propertyName, out JsonElement prop) &&
                prop.ValueKind == JsonValueKind.String)
            {
                return prop.GetString();
            }
        }
        catch
        {
            // Non-JSON body
        }
        return null;
    }
}
