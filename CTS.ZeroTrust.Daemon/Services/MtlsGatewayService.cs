// ==============================================================================
// CTS ZERO TRUST ENGINE - SOVEREIGN mTLS 1.3 PROXY & CSR HANDOVER ENGINE
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CTS.ZeroTrust.Core;
using Microsoft.Extensions.Logging;

namespace CTS.ZeroTrust.Daemon.Services;

public sealed partial class MtlsGatewayService : IDisposable
{
    // ==========================================================================
    // [LANDMARK START: SECTION_MTLS_GATEWAY_FIELDS_AND_VALIDATORS]
    // Core service dependencies, pooled mTLS 1.3 clients & CWE-20 allow-lists
    // ==========================================================================
    private readonly ILogger<MtlsGatewayService> _logger;
    private readonly MachineVaultService _vaultService;
    private readonly WireGuardService _wgService;
    private readonly SemaphoreSlim _clientLock = new(1, 1);

    private HttpClient? _permanentHttpClient;
    private HttpClient? _streamingHttpClient;
    private SocketsHttpHandler? _permanentHandler;
    private X509Certificate2? _activeClientCert;
    private string? _activeBoundCertSha256;

    // Strict CWE-20 allow-list for HTTP byte-range seeking headers from LibVLC
    [GeneratedRegex(@"^bytes=[0-9]{0,20}-[0-9]{0,20}$", RegexOptions.CultureInvariant)]
    private static partial Regex ByteRangeHeaderRegex();

    public MtlsGatewayService(
        ILogger<MtlsGatewayService> logger,
        MachineVaultService vaultService,
        WireGuardService wgService)
    {
        _logger = logger;
        _vaultService = vaultService;
        _wgService = wgService;
    }

    /// <summary>
    /// Enforces CWE-20 Zero-Trust allow-list checks on all relative Plane B gateway paths.
    /// Rejects traversal sequences, control characters, protocol-relative URLs, and bootstrap paths.
    /// </summary>
    public static bool ValidateRelativeGatewayPath(
        string? rawPath,
        out string cleanPath,
        out string? errorMessage)
    {
        cleanPath = rawPath?.Trim() ?? string.Empty;

        if (string.IsNullOrEmpty(cleanPath) ||
            !cleanPath.StartsWith('/') ||
            cleanPath.StartsWith("//", StringComparison.Ordinal) ||
            cleanPath.Contains("..", StringComparison.Ordinal) ||
            cleanPath.Contains('\r') ||
            cleanPath.Contains('\n') ||
            cleanPath.StartsWith("/api/v1/bootstrap/", StringComparison.OrdinalIgnoreCase))
        {
            errorMessage = "CWE-20 Rejection: Disallowed or non-relative gateway path.";
            return false;
        }

        errorMessage = null;
        return true;
    }

    public static bool IsValidByteRangeHeader(string? rawRange) =>
        !string.IsNullOrWhiteSpace(rawRange) && ByteRangeHeaderRegex().IsMatch(rawRange.Trim());
    // ==========================================================================
    // [LANDMARK END: SECTION_MTLS_GATEWAY_FIELDS_AND_VALIDATORS]
    // ==========================================================================

    // ==========================================================================
    // [LANDMARK START: SECTION_MTLS_PERMANENT_CHANNEL_ACTIVATION]
    // Verifies or brings up the pinned WireGuard interface and mTLS 1.3 pool
    // ==========================================================================
    /// <summary>
    /// Ensures the permanent WireGuard tunnel and mTLS 1.3 client pool are active
    /// for a provisioned endpoint.
    /// </summary>
    public async Task<(bool Success, string? Error)> EnsurePermanentChannelActiveAsync(CancellationToken ct = default)
    {
        CtsDiagnostics.Trace("CTS-MTLS", "Checking permanent WireGuard & mTLS 1.3 channel readiness...");

        MachineVaultState? vault = await _vaultService.GetStateAsync(ct).ConfigureAwait(false);
        if (vault == null)
        {
            return (false, "Endpoint has not been provisioned with a .cai vault yet.");
        }

        if (!_wgService.IsTunnelActive || !string.Equals(_wgService.ActiveAssignedIp, vault.AssignedVpnIp, StringComparison.Ordinal))
        {
            CtsDiagnostics.Trace("CTS-MTLS", $"Tunnel inactive or IP drift detected; bringing up WireGuard ({vault.AssignedVpnIp})...");

            var spec = new WireGuardTunnelSpec
            {
                PrivateKeyBase64 = vault.WireGuardPrivateKey,
                AssignedIp = vault.AssignedVpnIp,
                ServerPublicKeyBase64 = vault.PinnedVpnServerPublicKey,
                ServerEndpoint = vault.PinnedVpnEndpoint,
                GatewayInternalUrl = vault.PinnedGatewayInternalUrl
            };

            var (wgOk, wgErr) = await _wgService.EstablishTunnelAsync(spec, ct).ConfigureAwait(false);
            if (!wgOk)
            {
                return (false, wgErr);
            }

            // Reset pooled mTLS sockets whenever the underlying virtual adapter rotates
            await ResetPermanentHttpClientAsync(vault, ct).ConfigureAwait(false);
        }
        else if (_permanentHttpClient == null || _streamingHttpClient == null || _activeBoundCertSha256 != vault.ClientCertSha256)
        {
            CtsDiagnostics.Trace("CTS-MTLS", "Initialising or refreshing pinned mTLS 1.3 HttpClient pool...");
            await ResetPermanentHttpClientAsync(vault, ct).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(vault.PinnedAuthorityEd25519PubKey) ||
            string.IsNullOrWhiteSpace(vault.AuthorityPinSignature))
        {
            await TryUpgradeVaultV4AttestationAsync(vault, ct).ConfigureAwait(false);
        }

        return (true, null);
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_MTLS_PERMANENT_CHANNEL_ACTIVATION]
    // ==========================================================================

    // ==========================================================================
    // [LANDMARK START: SECTION_MTLS_CAI_CSR_HANDOVER]
    // Schema v3 .cai Argon2id unsealing, ECDSA P-256 CSR generation & handover
    // ==========================================================================
    /// <summary>
    /// Executes the full Schema v3 .cai adoption or shared-desktop additional
    /// operator enrolment inside the privileged Daemon.
    /// </summary>
    public async Task<DaemonIpcResponse> AdoptOrEnrolCaiAsync(
        string caiBase64,
        string unlockSecret,
        string? operatorDisplayName,
        CancellationToken ct = default)
    {
        try
        {
            // 1. Decrypt .cai with Argon2id13 + XSalsa20-Poly1305
            DecryptedCaiPayload cai = CaiCrypto.DecryptCaiPayload(caiBase64, unlockSecret);

            // 2. Enforce Anti-Repointing Lock against existing vault (if already enrolled)
            await _vaultService.EnforceImmutableServerPinAsync(cai, ct).ConfigureAwait(false);

            MachineVaultState? existingVault = await _vaultService.GetStateAsync(ct).ConfigureAwait(false);
            string machineName = existingVault?.MachineName ?? CtsValidate.SanitiseMachineName(Environment.MachineName);

            // Reuse this physical machine's WireGuard keypair if adding a 2nd operator to a shared desktop
            string permWgPriv;
            string permWgPub;
            if (existingVault != null && CtsValidate.IsValidWireGuardKey(existingVault.WireGuardPublicKey))
            {
                permWgPriv = existingVault.WireGuardPrivateKey;
                permWgPub = existingVault.WireGuardPublicKey;
            }
            else
            {
                (permWgPriv, permWgPub) = CaiCrypto.GenerateWireGuardKeyPair();
            }

            // 3. Generate permanent ECDSA P-256 private key and CSR locally (private key stays on endpoint)
            var (permMtlsKeyPem, csrPem) = CaiCrypto.GenerateDeviceEcdsaCsr(machineName);

            // 4. Bring up the .cai Jail WireGuard tunnel so the Jail mTLS cert matches the user row
            CtsDiagnostics.Info("CTS-HANDOVER", $"Connecting Jail WireGuard tunnel ({cai.WireGuard.Address}) for '{cai.Username}'...");
            var jailSpec = new WireGuardTunnelSpec
            {
                PrivateKeyBase64 = cai.WireGuard.PrivateKey,
                AssignedIp = cai.WireGuard.Address,
                ServerPublicKeyBase64 = cai.WireGuard.ServerPublicKey,
                ServerEndpoint = cai.WireGuard.Endpoint,
                GatewayInternalUrl = cai.GatewayInternalUrl
            };

            var (jailUp, jailErr) = await _wgService.EstablishTunnelAsync(jailSpec, ct).ConfigureAwait(false);
            if (!jailUp)
            {
                return new DaemonIpcResponse { Success = false, ErrorMessage = $"Jail tunnel failed: {jailErr}" };
            }

            // 5. Perform POST /api/v1/bootstrap/device-handover over ephemeral Jail mTLS 1.3
            string rootCaSha256 = CaiCrypto.ComputeCertificateDerSha256Hex(cai.Mtls.RootCaCertPem);
            using X509Certificate2 jailCert = CaiCrypto.MaterialisePlatformMtlsCertificate(cai.Mtls.ClientCertPem, cai.Mtls.ClientKeyPem);
            using SocketsHttpHandler jailHandler = BuildPinnedMtlsHandler(jailCert, cai.Mtls.RootCaCertPem, rootCaSha256);
            using var jailHttp = new HttpClient(jailHandler) { Timeout = TimeSpan.FromSeconds(20) };

            var handoverBody = new
            {
                username = cai.Username,
                pin = unlockSecret,
                public_key = permWgPub,
                csr_pem = csrPem,
                machine_name = machineName,
                device_type = "desktop"
            };

            string gatewayUrl = cai.GatewayInternalUrl.TrimEnd('/');
            using var content = new StringContent(JsonSerializer.Serialize(handoverBody), Encoding.UTF8, "application/json");
            using HttpResponseMessage resp = await jailHttp.PostAsync($"{gatewayUrl}/api/v1/bootstrap/device-handover", content, ct).ConfigureAwait(false);
            string respJson = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("[CTS-HANDOVER] Gateway rejected CSR handover ({Status}): {Body}", resp.StatusCode, respJson);
                return new DaemonIpcResponse
                {
                    Success = false,
                    ErrorMessage = $"Handover rejected ({(int)resp.StatusCode}): {respJson}"
                };
            }

            using JsonDocument doc = JsonDocument.Parse(respJson);
            JsonElement root = doc.RootElement;

            string deviceId = root.GetProperty("DeviceID").GetString() ?? string.Empty;
            string assignedIp = root.GetProperty("AssignedIP").GetString() ?? string.Empty;
            string serverPubKey = root.GetProperty("ServerPublicKey").GetString() ?? string.Empty;
            string endpoint = root.GetProperty("Endpoint").GetString() ?? string.Empty;
            string internalUrl = root.GetProperty("GatewayInternalUrl").GetString() ?? gatewayUrl;
            string signedCertPem = root.GetProperty("SignedClientCertPEM").GetString() ?? string.Empty;
            string returnedRootCaPem = root.GetProperty("RootCACertPEM").GetString() ?? string.Empty;
            string certFingerprint = root.GetProperty("CertFingerprint").GetString() ?? string.Empty;
            string authorityEd25519Pub = root.TryGetProperty("AuthorityEd25519PublicKey", out JsonElement authPubEl)
                ? (authPubEl.GetString() ?? string.Empty)
                : string.Empty;
            string authorityPinSig = root.TryGetProperty("AuthorityPinSignature", out JsonElement authSigEl)
                ? (authSigEl.GetString() ?? string.Empty)
                : string.Empty;

            // Verify returned Root CA matches the .cai's Root CA pin before committing
            string returnedCaSha256 = CaiCrypto.ComputeCertificateDerSha256Hex(returnedRootCaPem);
            if (!string.Equals(rootCaSha256, returnedCaSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new CryptographicException("Handover Root CA fingerprint mismatch.");
            }

            if (!string.IsNullOrWhiteSpace(authorityEd25519Pub))
            {
                bool pinVerified = VaultAttestation.VerifyServerPinSignature(
                    authorityEd25519Pub,
                    authorityPinSig,
                    deviceId,
                    assignedIp,
                    serverPubKey,
                    rootCaSha256,
                    certFingerprint);

                if (!pinVerified)
                {
                    throw new CryptographicException("Handover Ed25519 Enrolling Authority signature verification failed.");
                }
            }

            // 6. Merge operator into EnrolledOperators list and seal MachineVaultState v4
            List<EnrolledOperatorSummary> operators = existingVault?.EnrolledOperators ?? new List<EnrolledOperatorSummary>();
            EnrolledOperatorSummary? existingOp = operators.FirstOrDefault(o =>
                o.Username.Equals(cai.Username, StringComparison.OrdinalIgnoreCase));

            string display = !string.IsNullOrWhiteSpace(operatorDisplayName)
                ? operatorDisplayName.Trim()
                : cai.Username;

            if (existingOp == null)
            {
                operators.Add(new EnrolledOperatorSummary
                {
                    Username = cai.Username,
                    FullName = display,
                    EnrolledAtUtc = DateTimeOffset.UtcNow
                });
            }
            else
            {
                existingOp.FullName = display;
            }

            var updatedVault = new MachineVaultState
            {
                SchemaVersion = 4,
                VaultGeneration = (existingVault?.VaultGeneration ?? 0UL) + 1UL,
                PinnedAuthorityEd25519PubKey = authorityEd25519Pub,
                AuthorityPinSignature = authorityPinSig,
                ConsumedUnlockNonces = existingVault?.ConsumedUnlockNonces ?? new List<string>(),
                DeviceId = deviceId,
                MachineName = machineName,
                DeviceType = "desktop",
                AssignedVpnIp = assignedIp,
                WireGuardPrivateKey = permWgPriv,
                WireGuardPublicKey = permWgPub,
                PinnedVpnEndpoint = endpoint,
                PinnedVpnServerPublicKey = serverPubKey,
                PinnedGatewayInternalUrl = internalUrl.TrimEnd('/'),
                PinnedRootCaPem = returnedRootCaPem,
                PinnedRootCaSha256 = rootCaSha256,
                ClientCertPem = signedCertPem,
                ClientPrivateKeyPem = permMtlsKeyPem,
                ClientCertSha256 = certFingerprint,
                EnrolledOperators = operators
            };

            await _vaultService.SaveStateAsync(updatedVault, ct).ConfigureAwait(false);

            // 7. Cut over from Jail WireGuard tunnel to Permanent Trusted tunnel
            var (permUp, permErr) = await EnsurePermanentChannelActiveAsync(ct).ConfigureAwait(false);
            if (!permUp)
            {
                return new DaemonIpcResponse
                {
                    Success = false,
                    ErrorMessage = $"Vault sealed, but permanent tunnel activation failed: {permErr}"
                };
            }

            _logger.LogInformation("[CTS-HANDOVER] Endpoint '{Machine}' locked to server & active at {Ip}.", machineName, assignedIp);
            return await BuildVaultStatusResponseAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[CTS-HANDOVER] .cai adoption failed.");
            return new DaemonIpcResponse { Success = false, ErrorMessage = ex.Message };
        }
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_MTLS_CAI_CSR_HANDOVER]
    // ==========================================================================

    // ==========================================================================
    // [LANDMARK START: SECTION_MTLS_BUFFERED_REST_PROXY]
    // Standard buffered JSON/REST IPC proxy (<= 12 MiB responses)
    // ==========================================================================
    /// <summary>
    /// Proxies an authenticated or login HTTP request from userspace UI over the
    /// Daemon's pinned mTLS 1.3 channel. Enforces CWE-20 relative-path rules.
    /// </summary>
    public async Task<DaemonIpcResponse> ProxyMtlsRequestAsync(DaemonIpcRequest req, CancellationToken ct = default)
    {
        if (!ValidateRelativeGatewayPath(req.RelativePathAndQuery, out string path, out string? pathErr))
        {
            return new DaemonIpcResponse
            {
                Success = false,
                HttpStatusCode = 400,
                ErrorMessage = pathErr
            };
        }

        string methodStr = (req.HttpMethod ?? "GET").ToUpperInvariant();
        HttpMethod? method = methodStr switch
        {
            "GET"    => HttpMethod.Get,
            "POST"   => HttpMethod.Post,
            "PUT"    => HttpMethod.Put,
            "DELETE" => HttpMethod.Delete,
            _        => null
        };

        if (method == null)
        {
            return new DaemonIpcResponse { Success = false, HttpStatusCode = 405, ErrorMessage = "HTTP method not permitted." };
        }

        var (ready, err) = await EnsurePermanentChannelActiveAsync(ct).ConfigureAwait(false);
        if (!ready || _permanentHttpClient == null)
        {
            return new DaemonIpcResponse { Success = false, HttpStatusCode = 503, ErrorMessage = err ?? "mTLS channel unavailable." };
        }

        MachineVaultState? vault = await _vaultService.GetStateAsync(ct).ConfigureAwait(false);
        if (vault == null)
        {
            return new DaemonIpcResponse { Success = false, HttpStatusCode = 503, ErrorMessage = "Machine vault unavailable." };
        }

        string targetUrl = $"{vault.PinnedGatewayInternalUrl}{path}";
        using var httpMsg = new HttpRequestMessage(method, targetUrl);

        if (!string.IsNullOrWhiteSpace(req.BearerToken))
        {
            httpMsg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", req.BearerToken.Trim());
        }
        if (req.IsSilentPoll)
        {
            httpMsg.Headers.TryAddWithoutValidation("X-CTS-Silent-Poll", "true");
        }
        if (req.AllowEngineOverride)
        {
            httpMsg.Headers.TryAddWithoutValidation("X-CTS-Engine-Override", "true");
        }
        if (req.BodyBytes is { Length: > 0 })
        {
            httpMsg.Content = new ByteArrayContent(req.BodyBytes);
            httpMsg.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(
                string.IsNullOrWhiteSpace(req.ContentType) ? "application/json" : req.ContentType);
        }

        try
        {
            using HttpResponseMessage resp = await _permanentHttpClient.SendAsync(httpMsg, ct).ConfigureAwait(false);
            byte[] respBytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            string respContentType = resp.Content.Headers.ContentType?.ToString() ?? "application/json";

            int? ttlRemaining = null;
            if (resp.Headers.TryGetValues("X-CTS-TTL-Remaining", out IEnumerable<string>? ttlVals))
            {
                string? rawTtl = ttlVals.FirstOrDefault();
                if (int.TryParse(rawTtl, out int parsedTtl))
                {
                    ttlRemaining = parsedTtl;
                }
            }

            return new DaemonIpcResponse
            {
                Success = true,
                IsMachineProvisioned = true,
                IsTunnelActive = _wgService.IsTunnelActive,
                HttpStatusCode = (int)resp.StatusCode,
                ResponseContentType = respContentType,
                ResponseBodyBytes = respBytes,
                RemainingTtlSeconds = ttlRemaining
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[CTS-MTLS] Upstream gateway request failed ({Method} {Path}): {Msg}", methodStr, path, ex.Message);
            return new DaemonIpcResponse
            {
                Success = false,
                HttpStatusCode = 502,
                ErrorMessage = $"mTLS Gateway transport error: {ex.Message}"
            };
        }
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_MTLS_BUFFERED_REST_PROXY]
    // ==========================================================================

    // ==========================================================================
    // [LANDMARK START: SECTION_MTLS_UNBOUNDED_MEDIA_STREAM_OPEN]
    // Zero-buffering Plane B mTLS 1.3 stream opener for OSVMS / CelAI VMS feeds,
    // HTTP 206 Range archive scrubbing, and large stitched MP4 clip exports.
    // ==========================================================================
    /// <summary>
    /// Opens an unbuffered upstream Plane B mTLS 1.3 response stream using
    /// HttpCompletionOption.ResponseHeadersRead. Caller owns disposal of Response.
    /// </summary>
    public async Task<(HttpResponseMessage? Response, int ErrorStatusCode, string? ErrorMessage)> OpenUpstreamMediaStreamAsync(
        string upstreamMethodStr,
        string relativePathAndQuery,
        string? bearerToken,
        string? contentType,
        byte[]? bodyBytes,
        string? byteRangeHeader,
        bool isSilentPoll,
        bool headOnly,
        CancellationToken ct = default)
    {
        if (!ValidateRelativeGatewayPath(relativePathAndQuery, out string path, out string? pathErr))
        {
            CtsDiagnostics.Warn("CTS-MTLS-STREAM", $"Rejected stream path: {pathErr}");
            return (null, 400, pathErr);
        }

        string normMethod = upstreamMethodStr.Trim().ToUpperInvariant();
        HttpMethod? method = headOnly && normMethod == "GET"
            ? HttpMethod.Head
            : normMethod switch
            {
                "GET"  => HttpMethod.Get,
                "POST" => HttpMethod.Post,
                _      => null
            };

        if (method == null)
        {
            return (null, 405, "CWE-20 Rejection: Media stream relay permits only GET or POST upstream methods.");
        }

        var (ready, err) = await EnsurePermanentChannelActiveAsync(ct).ConfigureAwait(false);
        if (!ready || _streamingHttpClient == null)
        {
            return (null, 503, err ?? "mTLS streaming channel unavailable.");
        }

        MachineVaultState? vault = await _vaultService.GetStateAsync(ct).ConfigureAwait(false);
        if (vault == null)
        {
            return (null, 503, "Machine vault unavailable.");
        }

        string targetUrl = $"{vault.PinnedGatewayInternalUrl}{path}";
        var httpMsg = new HttpRequestMessage(method, targetUrl);

        if (!string.IsNullOrWhiteSpace(bearerToken))
        {
            httpMsg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken.Trim());
        }

        if (isSilentPoll)
        {
            httpMsg.Headers.TryAddWithoutValidation("X-CTS-Silent-Poll", "true");
        }

        if (!string.IsNullOrWhiteSpace(byteRangeHeader))
        {
            if (!IsValidByteRangeHeader(byteRangeHeader))
            {
                httpMsg.Dispose();
                CtsDiagnostics.Warn("CTS-MTLS-STREAM", $"CWE-20 Rejection: Malformed Range header '{byteRangeHeader}'.");
                return (null, 400, "CWE-20 Rejection: Malformed HTTP Range header.");
            }
            httpMsg.Headers.TryAddWithoutValidation("Range", byteRangeHeader.Trim());
        }

        if (method == HttpMethod.Post && bodyBytes is { Length: > 0 })
        {
            httpMsg.Content = new ByteArrayContent(bodyBytes);
            httpMsg.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(
                string.IsNullOrWhiteSpace(contentType) ? "application/json" : contentType);
        }

        CtsDiagnostics.Trace("CTS-MTLS-STREAM",
            $"Opening unbuffered mTLS stream: {method} {path} (range={byteRangeHeader ?? "none"})");

        try
        {
            HttpResponseMessage resp = await _streamingHttpClient
                .SendAsync(httpMsg, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            CtsDiagnostics.Trace("CTS-MTLS-STREAM",
                $"Upstream stream headers received for {path}: HTTP {(int)resp.StatusCode} ({resp.Content.Headers.ContentType})");

            return (resp, (int)resp.StatusCode, null);
        }
        catch (Exception ex)
        {
            httpMsg.Dispose();
            _logger.LogWarning("[CTS-MTLS-STREAM] Failed opening stream ({Method} {Path}): {Msg}", method, path, ex.Message);
            return (null, 502, $"Upstream mTLS stream error: {ex.Message}");
        }
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_MTLS_UNBOUNDED_MEDIA_STREAM_OPEN]
    // ==========================================================================

    // ==========================================================================
    // [LANDMARK START: SECTION_MTLS_VAULT_STATUS_AND_PINNED_HANDLER]
    // Vault status builder & Custom Root-CA pinned SocketsHttpHandler factory
    // ==========================================================================
    public async Task<DaemonIpcResponse> BuildVaultStatusResponseAsync(CancellationToken ct = default)
    {
        MachineVaultState? vault = await _vaultService.GetStateAsync(ct).ConfigureAwait(false);
        if (vault == null)
        {
            return new DaemonIpcResponse
            {
                Success = true,
                IsMachineProvisioned = false,
                IsTunnelActive = false
            };
        }

        return new DaemonIpcResponse
        {
            Success = true,
            IsMachineProvisioned = true,
            IsTunnelActive = _wgService.IsTunnelActive,
            DeviceId = vault.DeviceId,
            MachineName = vault.MachineName,
            AssignedVpnIp = vault.AssignedVpnIp,
            LockedGatewayUrl = vault.PinnedGatewayInternalUrl,
            LockedRootCaSha256 = vault.PinnedRootCaSha256,
            VaultSchemaVersion = vault.SchemaVersion,
            VaultGeneration = vault.VaultGeneration,
            IsAuthorityPinned = !string.IsNullOrWhiteSpace(vault.PinnedAuthorityEd25519PubKey),
            IsKernelImmutableLocked = _vaultService.IsKernelImmutableLocked,
            DecommissionUnlockedUntilUtc = _vaultService.DecommissionUnlockedUntilUtc?.ToString("u"),
            EnrolledOperators = vault.EnrolledOperators
        };
    }

    private async Task TryUpgradeVaultV4AttestationAsync(MachineVaultState vault, CancellationToken ct)
    {
        if (_permanentHttpClient == null)
        {
            return;
        }

        try
        {
            using var content = new StringContent("{}", Encoding.UTF8, "application/json");
            using HttpResponseMessage resp = await _permanentHttpClient
                .PostAsync($"{vault.PinnedGatewayInternalUrl}/api/v1/devices/attest-pin", content, ct)
                .ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                return;
            }

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            string pub = root.TryGetProperty("AuthorityEd25519PublicKey", out JsonElement pEl)
                ? (pEl.GetString() ?? string.Empty)
                : string.Empty;
            string sig = root.TryGetProperty("AuthorityPinSignature", out JsonElement sEl)
                ? (sEl.GetString() ?? string.Empty)
                : string.Empty;

            if (VaultAttestation.VerifyServerPinSignature(
                    pub,
                    sig,
                    vault.DeviceId,
                    vault.AssignedVpnIp,
                    vault.PinnedVpnServerPublicKey,
                    vault.PinnedRootCaSha256,
                    vault.ClientCertSha256))
            {
                vault.PinnedAuthorityEd25519PubKey = pub;
                vault.AuthorityPinSignature = sig;
                await _vaultService.SaveStateAsync(vault, ct).ConfigureAwait(false);
                _logger.LogInformation("[CTS-VAULT] Upgraded endpoint '{Machine}' to Ed25519-pinned Vault Schema v4.", vault.MachineName);
            }
        }
        catch (Exception ex)
        {
            CtsDiagnostics.Trace("CTS-VAULT", $"Deferred Vault v4 Ed25519 pin upgrade: {ex.Message}");
        }
    }

    private async Task ResetPermanentHttpClientAsync(MachineVaultState vault, CancellationToken ct)
    {
        await _clientLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _permanentHttpClient?.Dispose();
            _streamingHttpClient?.Dispose();
            _permanentHandler?.Dispose();
            _activeClientCert?.Dispose();

            _activeClientCert = CaiCrypto.MaterialisePlatformMtlsCertificate(vault.ClientCertPem, vault.ClientPrivateKeyPem);
            _permanentHandler = BuildPinnedMtlsHandler(_activeClientCert, vault.PinnedRootCaPem, vault.PinnedRootCaSha256);

            _permanentHttpClient = new HttpClient(_permanentHandler, disposeHandler: false)
            {
                Timeout = TimeSpan.FromSeconds(25)
            };

            // Dedicated streaming client sharing the same pinned mTLS handler with infinite stream duration
            _streamingHttpClient = new HttpClient(_permanentHandler, disposeHandler: false)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };

            _activeBoundCertSha256 = vault.ClientCertSha256;
            CtsDiagnostics.Trace("CTS-MTLS", $"Pinned mTLS 1.3 pool bound to cert fingerprint {_activeBoundCertSha256}.");
        }
        finally
        {
            _clientLock.Release();
        }
    }

    private static SocketsHttpHandler BuildPinnedMtlsHandler(
        X509Certificate2 clientCert,
        string pinnedRootCaPem,
        string expectedRootCaSha256)
    {
        X509Certificate2 pinnedRoot = X509Certificate2.CreateFromPem(pinnedRootCaPem);
        byte[] expectedDigestBytes = Encoding.ASCII.GetBytes(expectedRootCaSha256.ToLowerInvariant());

        // Keep idle timeout (2s) strictly below cpp-httplib's 5s keep-alive reaper
        // so non-idempotent POST requests do not hit half-closed pooled TLS sockets.
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(2),
            ConnectTimeout = TimeSpan.FromSeconds(6)
        };

        handler.SslOptions.EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12;
        handler.SslOptions.ClientCertificates = new X509CertificateCollection { clientCert };
        handler.SslOptions.CertificateRevocationCheckMode = X509RevocationMode.NoCheck;

        handler.SslOptions.RemoteCertificateValidationCallback = (_, serverCert, _, _) =>
        {
            if (serverCert == null)
            {
                return false;
            }

            using var serverCert2 = new X509Certificate2(serverCert);
            using var customChain = new X509Chain();
            customChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            customChain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            customChain.ChainPolicy.CustomTrustStore.Add(pinnedRoot);

            if (!customChain.Build(serverCert2) || customChain.ChainElements.Count == 0)
            {
                return false;
            }

            X509Certificate2 chainRoot = customChain.ChainElements[^1].Certificate;
            string actualRootHex = Convert.ToHexString(SHA256.HashData(chainRoot.RawData)).ToLowerInvariant();
            byte[] actualBytes = Encoding.ASCII.GetBytes(actualRootHex);

            return CryptographicOperations.FixedTimeEquals(expectedDigestBytes, actualBytes);
        };

        return handler;
    }

    public void Dispose()
    {
        _permanentHttpClient?.Dispose();
        _streamingHttpClient?.Dispose();
        _permanentHandler?.Dispose();
        _activeClientCert?.Dispose();
        _clientLock.Dispose();
    }
    // ==========================================================================
    // [LANDMARK END: SECTION_MTLS_VAULT_STATUS_AND_PINNED_HANDLER]
    // ==========================================================================
}