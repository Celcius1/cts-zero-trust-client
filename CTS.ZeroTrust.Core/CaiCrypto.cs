// ==============================================================================
// CTS ZERO TRUST ENGINE (ZTE) - CRYPTOGRAPHY, CSR & CWE-20 VALIDATION CORE
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================

using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CTS.ZeroTrust.Core;

// ==============================================================================
// SECTION 1: SCHEMA V3 .CAI PAYLOAD MODELS (Matches C++20 zero_trust_engine.cpp)
// ==============================================================================
public sealed class CaiWireGuardSection
{
    [JsonPropertyName("PrivateKey")]
    public string PrivateKey { get; set; } = string.Empty;

    [JsonPropertyName("Address")]
    public string Address { get; set; } = string.Empty;

    [JsonPropertyName("ServerPublicKey")]
    public string ServerPublicKey { get; set; } = string.Empty;

    [JsonPropertyName("Endpoint")]
    public string Endpoint { get; set; } = string.Empty;
}

public sealed class CaiMtlsSection
{
    [JsonPropertyName("RootCACertPEM")]
    public string RootCaCertPem { get; set; } = string.Empty;

    [JsonPropertyName("ClientCertPEM")]
    public string ClientCertPem { get; set; } = string.Empty;

    [JsonPropertyName("ClientKeyPEM")]
    public string ClientKeyPem { get; set; } = string.Empty;

    [JsonPropertyName("Fingerprint")]
    public string Fingerprint { get; set; } = string.Empty;
}

public sealed class DecryptedCaiPayload
{
    [JsonPropertyName("SchemaVersion")]
    public int SchemaVersion { get; set; }

    [JsonPropertyName("Application")]
    public string Application { get; set; } = string.Empty;

    [JsonPropertyName("Vendor")]
    public string Vendor { get; set; } = string.Empty;

    [JsonPropertyName("Type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("DeviceType")]
    public string DeviceType { get; set; } = "desktop";

    [JsonPropertyName("VaultMode")]
    public string VaultMode { get; set; } = "multi_user_capable";

    [JsonPropertyName("Username")]
    public string Username { get; set; } = string.Empty;

    [JsonPropertyName("GatewayInternalUrl")]
    public string GatewayInternalUrl { get; set; } = string.Empty;

    [JsonPropertyName("WireGuard")]
    public CaiWireGuardSection WireGuard { get; set; } = new();

    [JsonPropertyName("mTLS")]
    public CaiMtlsSection Mtls { get; set; } = new();
}

// ==============================================================================
// SECTION 2: CWE-20 STRICT ALLOW-LIST INPUT VALIDATORS
// ==============================================================================
public static partial class CtsValidate
{
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.-]{2,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex UsernameRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex MachineNameRegex();

    [GeneratedRegex(@"^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256HexRegex();

    [GeneratedRegex(@"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$", RegexOptions.CultureInvariant)]
    private static partial Regex UuidRegex();

    [GeneratedRegex(@"^[A-Za-z0-9+/]{42}[AEIMQUYcgkosw480]=$", RegexOptions.CultureInvariant)]
    private static partial Regex Curve25519Base64Regex();

    public static bool IsValidUsername(string? value) =>
        !string.IsNullOrEmpty(value) && UsernameRegex().IsMatch(value);

    public static bool IsValidMachineName(string? value) =>
        !string.IsNullOrEmpty(value) && MachineNameRegex().IsMatch(value);

    public static bool IsValidSha256Hex(string? value) =>
        !string.IsNullOrEmpty(value) && Sha256HexRegex().IsMatch(value);

    public static bool IsValidUuid(string? value) =>
        !string.IsNullOrEmpty(value) && UuidRegex().IsMatch(value);

    public static bool IsValidWireGuardKey(string? value) =>
        !string.IsNullOrEmpty(value) && Curve25519Base64Regex().IsMatch(value);

    public static bool IsValidSecretBounds(string? value, int minLen = 6, int maxLen = 128) =>
        !string.IsNullOrEmpty(value) && value.Length >= minLen && value.Length <= maxLen;

    public static string SanitiseMachineName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return "CTS_Endpoint";
        }

        var sb = new StringBuilder(Math.Min(rawName.Length, 64));
        foreach (char c in rawName.Trim())
        {
            bool ok = (c >= 'A' && c <= 'Z') ||
                      (c >= 'a' && c <= 'z') ||
                      (c >= '0' && c <= '9') ||
                      c == '_' || c == '-' || c == '.';
            sb.Append(ok ? c : '_');
            if (sb.Length >= 64)
            {
                break;
            }
        }

        string cleaned = sb.ToString();
        return IsValidMachineName(cleaned) ? cleaned : "CTS_Endpoint";
    }
}

// ==============================================================================
// SECTION 3: LIBSODIUM ARGON2ID + XSALSA20-POLY1305 & ECDSA P-256 PKI ENGINE
// ==============================================================================
public static class CaiCrypto
{
    private const int SaltBytes = 16;          // crypto_pwhash_SALTBYTES
    private const int NonceBytes = 24;         // crypto_secretbox_NONCEBYTES
    private const int KeyBytes = 32;           // crypto_secretbox_KEYBYTES
    private const int MacBytes = 16;           // crypto_secretbox_MACBYTES
    private static readonly object InitLock = new();
    private static bool _sodiumInitialised;

    // Direct C ABI bindings to libsodium (shipped cross-platform by Sodium.Core)
    private static class NativeSodium
    {
        private const string LibName = "libsodium";

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sodium_init();

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern nuint crypto_pwhash_opslimit_interactive();

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern nuint crypto_pwhash_memlimit_interactive();

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int crypto_pwhash_alg_argon2id13();

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int crypto_pwhash(
            byte[] derivedKey,
            ulong derivedKeyLen,
            byte[] password,
            ulong passwordLen,
            byte[] salt,
            ulong opsLimit,
            nuint memLimit,
            int algorithm);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int crypto_secretbox_open_easy(
            byte[] plaintext,
            byte[] ciphertext,
            ulong ciphertextLen,
            byte[] nonce,
            byte[] key);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int crypto_scalarmult_base(
            byte[] publicKey,
            byte[] secretKey);
    }

    public static void EnsureInitialised()
    {
        if (_sodiumInitialised)
        {
            return;
        }

        lock (InitLock)
        {
            if (_sodiumInitialised)
            {
                return;
            }

            int rc = NativeSodium.sodium_init();
            if (rc < 0)
            {
                throw new CryptographicException("Fatal: libsodium initialisation failed.");
            }

            _sodiumInitialised = true;
            CtsDiagnostics.Trace("CTS-CRYPTO", "Native libsodium initialised cleanly.");
        }
    }

    /// <summary>
    /// Unpacks and authenticates a Base64-armoured Schema v3 .cai onboarding file
    /// using Argon2id13 (INTERACTIVE limits) + XSalsa20-Poly1305, matching C++20 cts_api.
    /// </summary>
    public static DecryptedCaiPayload DecryptCaiPayload(string armouredBase64, string unlockSecret)
    {
        EnsureInitialised();
        CtsDiagnostics.Trace("CTS-CRYPTO", "Beginning Argon2id13 + XSalsa20-Poly1305 .cai decryption.");

        if (string.IsNullOrWhiteSpace(armouredBase64) || armouredBase64.Length > 262_144)
        {
            throw new ArgumentException("CWE-20 Rejection: .cai payload is empty or exceeds 256 KiB bound.");
        }
        if (!CtsValidate.IsValidSecretBounds(unlockSecret))
        {
            throw new ArgumentException("CWE-20 Rejection: Unlock secret outside permitted 6..128 byte bounds.");
        }

        byte[] wireBlob = Convert.FromBase64String(armouredBase64.Trim());
        if (wireBlob.Length <= SaltBytes + NonceBytes + MacBytes)
        {
            throw new CryptographicException("Malformed .cai binary envelope (truncated header or MAC).");
        }

        byte[] salt = new byte[SaltBytes];
        byte[] nonce = new byte[NonceBytes];
        byte[] ciphertext = new byte[wireBlob.Length - SaltBytes - NonceBytes];

        Buffer.BlockCopy(wireBlob, 0, salt, 0, SaltBytes);
        Buffer.BlockCopy(wireBlob, SaltBytes, nonce, 0, NonceBytes);
        Buffer.BlockCopy(wireBlob, SaltBytes + NonceBytes, ciphertext, 0, ciphertext.Length);

        byte[] secretBytes = Encoding.UTF8.GetBytes(unlockSecret);
        byte[] derivedKey = new byte[KeyBytes];
        byte[] plaintext = new byte[ciphertext.Length - MacBytes];

        try
        {
            ulong opsLimit = (ulong)NativeSodium.crypto_pwhash_opslimit_interactive();
            nuint memLimit = NativeSodium.crypto_pwhash_memlimit_interactive();
            int algArgon2id = NativeSodium.crypto_pwhash_alg_argon2id13();

            CtsDiagnostics.Trace("CTS-CRYPTO", $"Deriving key with Argon2id13 (ops={opsLimit}, mem={memLimit}).");

            int kdfRc = NativeSodium.crypto_pwhash(
                derivedKey,
                (ulong)derivedKey.Length,
                secretBytes,
                (ulong)secretBytes.Length,
                salt,
                opsLimit,
                memLimit,
                algArgon2id);

            if (kdfRc != 0)
            {
                throw new CryptographicException("Argon2id key derivation failed (insufficient memory).");
            }

            int boxRc = NativeSodium.crypto_secretbox_open_easy(
                plaintext,
                ciphertext,
                (ulong)ciphertext.Length,
                nonce,
                derivedKey);

            if (boxRc != 0)
            {
                throw new CryptographicException("Invalid .cai PIN/password or tampered Poly1305 authentication tag.");
            }

            string json = Encoding.UTF8.GetString(plaintext);
            DecryptedCaiPayload? parsed = JsonSerializer.Deserialize<DecryptedCaiPayload>(json);
            if (parsed == null)
            {
                throw new CryptographicException("Decrypted .cai JSON deserialised to null.");
            }

            // CWE-20 Validation of decrypted cryptographic fields before trusting content
            if (!CtsValidate.IsValidUsername(parsed.Username) ||
                !CtsValidate.IsValidWireGuardKey(parsed.WireGuard.PrivateKey) ||
                !CtsValidate.IsValidWireGuardKey(parsed.WireGuard.ServerPublicKey) ||
                string.IsNullOrWhiteSpace(parsed.GatewayInternalUrl) ||
                string.IsNullOrWhiteSpace(parsed.Mtls.RootCaCertPem) ||
                string.IsNullOrWhiteSpace(parsed.Mtls.ClientCertPem) ||
                string.IsNullOrWhiteSpace(parsed.Mtls.ClientKeyPem))
            {
                throw new CryptographicException("CWE-20 Rejection: Decrypted .cai payload failed Schema v3 integrity validation.");
            }

            CtsDiagnostics.Trace("CTS-CRYPTO", $"Successfully unsealed Schema v{parsed.SchemaVersion} .cai for '{parsed.Username}'.");
            return parsed;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secretBytes);
            CryptographicOperations.ZeroMemory(derivedKey);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>
    /// Generates an RFC 7748 clamped Curve25519 WireGuard keypair locally inside the Daemon.
    /// </summary>
    public static (string PrivateKeyBase64, string PublicKeyBase64) GenerateWireGuardKeyPair()
    {
        EnsureInitialised();
        byte[] sk = new byte[32];
        byte[] pk = new byte[32];

        try
        {
            RandomNumberGenerator.Fill(sk);
            sk[0] &= 248;
            sk[31] &= 127;
            sk[31] |= 64;

            if (NativeSodium.crypto_scalarmult_base(pk, sk) != 0)
            {
                throw new CryptographicException("Curve25519 scalar multiplication failed.");
            }

            return (Convert.ToBase64String(sk), Convert.ToBase64String(pk));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(sk);
        }
    }

    /// <summary>
    /// Generates a permanent ECDSA P-256 keypair and PEM X.509 CSR locally inside
    /// the Daemon so the permanent mTLS private key stays on the endpoint.
    /// </summary>
    public static (string PrivateKeyPem, string CsrPem) GenerateDeviceEcdsaCsr(string machineName)
    {
        string safeCn = CtsValidate.SanitiseMachineName(machineName);
        CtsDiagnostics.Trace("CTS-CRYPTO", $"Generating ECDSA P-256 permanent keypair and CSR for CN={safeCn}.");

        using ECDsa ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var subject = new X500DistinguishedName($"CN={safeCn}, O=Cel-Tech-Serv Pty Ltd");
        var csrRequest = new CertificateRequest(subject, ecdsa, HashAlgorithmName.SHA256);

        string csrPem = csrRequest.CreateSigningRequestPem();
        string privateKeyPem = ecdsa.ExportPkcs8PrivateKeyPem();

        return (privateKeyPem, csrPem);
    }

    /// <summary>
    /// Computes lowercase 64-character SHA-256 hex digest of an X.509 PEM certificate's
    /// DER bytes, matching compute_x509_sha256() in C++20 zero_trust_engine.cpp.
    /// </summary>
    public static string ComputeCertificateDerSha256Hex(string certPem)
    {
        using X509Certificate2 cert = X509Certificate2.CreateFromPem(certPem);
        byte[] digest = SHA256.HashData(cert.RawData);
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    /// <summary>
    /// Materialises an X509Certificate2 with private key usable for TLS 1.3 client
    /// authentication across Windows (Schannel CNG PFX round-trip), Linux (OpenSSL),
    /// and macOS (Security.framework).
    /// </summary>
    public static X509Certificate2 MaterialisePlatformMtlsCertificate(string certPem, string privateKeyPem)
    {
        using X509Certificate2 pemCert = X509Certificate2.CreateFromPem(certPem, privateKeyPem);

        if (!OperatingSystem.IsWindows())
        {
            // Linux (OpenSSL) & macOS handle in-memory PEM keys natively
            return X509Certificate2.CreateFromPem(certPem, privateKeyPem);
        }

        // Windows Schannel (lsass.exe) cannot sign TLS 1.3 CertificateVerify frames
        // from an ephemeral PEM key handle unless imported via PKCS#12 into CNG.
        byte[] pfxBytes = pemCert.Export(X509ContentType.Pfx);
        try
        {
            return new X509Certificate2(
                pfxBytes,
                (string?)null,
                X509KeyStorageFlags.Exportable);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfxBytes);
        }
    }
}