// ==============================================================================
// CTS ZERO TRUST ENGINE - SOVEREIGN mTLS 1.3 PROXY & CSR HANDOVER ENGINE
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================

using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using CTS.ZeroTrust.Core;

namespace CTS.ZeroTrust.Daemon.Services;

public sealed class MtlsGatewayService : IDisposable
{
    private readonly ILogger<MtlsGatewayService> _logger;
    private readonly MachineVaultService _vaultService;
    private readonly WireGuardService _wgService;
    private readonly SemaphoreSlim _clientLock = new(1, 1);

    private HttpClient? _permanentHttpClient;
    private SocketsHttpHandler? _permanentHandler;
    private X509Certificate2? _activeClientCert;
    private string? _activeBoundCertSha256;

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
    /// Ensures the permanent WireGuard tunnel and mTLS 1.3 client pool are active
    /// for a provisioned endpoint.
    /// </summary>
    public async Task<(bool Success, string? Error)> EnsurePermanentChannelActiveAsync(CancellationToken ct = default)
    {
        MachineVaultState? vault = await _vaultService.GetStateAsync(ct).ConfigureAwait(false);
        if (vault == null)
        {
            return (false, "Endpoint has not been provisioned with a .cai vault yet.");
        }

        if (!_wgService.IsTunnelActive || !string.Equals(_wgService.ActiveAssignedIp, vault.AssignedVpnIp, StringComparison.Ordinal))
        {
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
        else if (_permanentHttpClient == null || _activeBoundCertSha256 != vault.ClientCertSha256)
        {
            await ResetPermanentHttpClientAsync(vault, ct).ConfigureAwait(false);
        }

        return (true, null);
    }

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

            // 3. Generate permanent ECDSA P-256 private key and CSR locally (private key never leaves endpoint)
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

            // Verify returned Root CA matches the .cai's Root CA pin before committing
            string returnedCaSha256 = CaiCrypto.ComputeCertificateDerSha256Hex(returnedRootCaPem);
            if (!string.Equals(rootCaSha256, returnedCaSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new CryptographicException("Handover Root CA fingerprint mismatch.");
            }

            // 6. Merge operator into EnrolledOperators list and seal MachineVaultState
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
                SchemaVersion = 3,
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

    /// <summary>
    /// Proxies an authenticated or login HTTP request from userspace UI over the
    /// Daemon's pinned mTLS 1.3 channel. Enforces CWE-20 relative-path rules.
    /// </summary>
    public async Task<DaemonIpcResponse> ProxyMtlsRequestAsync(DaemonIpcRequest req, CancellationToken ct = default)
    {
        string path = req.RelativePathAndQuery?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(path) ||
            !path.StartsWith('/') ||
            path.StartsWith("//", StringComparison.Ordinal) ||
            path.Contains("..", StringComparison.Ordinal) ||
            path.Contains('\r') ||
            path.Contains('\n') ||
            path.StartsWith("/api/v1/bootstrap/", StringComparison.OrdinalIgnoreCase))
        {
            return new DaemonIpcResponse
            {
                Success = false,
                HttpStatusCode = 400,
                ErrorMessage = "CWE-20 Rejection: Disallowed or non-relative gateway path."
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
            EnrolledOperators = vault.EnrolledOperators
        };
    }

    // --------------------------------------------------------------------------
    // CUSTOM ROOT-CA PINNED SOCKETS HTTP HANDLER BUILDER
    // Ignores public OS CA stores completely; trusts ONLY the pinned CTS Root CA.
    // --------------------------------------------------------------------------
    private async Task ResetPermanentHttpClientAsync(MachineVaultState vault, CancellationToken ct)
    {
        await _clientLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _permanentHttpClient?.Dispose();
            _permanentHandler?.Dispose();
            _activeClientCert?.Dispose();

            _activeClientCert = CaiCrypto.MaterialisePlatformMtlsCertificate(vault.ClientCertPem, vault.ClientPrivateKeyPem);
            _permanentHandler = BuildPinnedMtlsHandler(_activeClientCert, vault.PinnedRootCaPem, vault.PinnedRootCaSha256);
            _permanentHttpClient = new HttpClient(_permanentHandler, disposeHandler: false)
            {
                Timeout = TimeSpan.FromSeconds(25)
            };
            _activeBoundCertSha256 = vault.ClientCertSha256;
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
        _permanentHandler?.Dispose();
        _activeClientCert?.Dispose();
        _clientLock.Dispose();
    }
}