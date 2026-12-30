// ==============================================================================
// CTS ZERO TRUST ENGINE - ED25519 VAULT v4 ATTESTATION & HARDWARE KEY BINDING
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CTS.ZeroTrust.Core;

public sealed class VerifiedUnlockLease
{
    [JsonPropertyName("v")]
    public int Version { get; set; }

    [JsonPropertyName("act")]
    public string Action { get; set; } = string.Empty;

    [JsonPropertyName("dev")]
    public string DeviceId { get; set; } = string.Empty;

    [JsonPropertyName("ip")]
    public string AssignedIp { get; set; } = string.Empty;

    [JsonPropertyName("exp")]
    public long ExpiresUnix { get; set; }

    [JsonPropertyName("nonce")]
    public string Nonce { get; set; } = string.Empty;
}

public static class VaultAttestation
{
    private const int Ed25519PubKeyBytes = 32;
    private const int Ed25519SigBytes = 64;

    private static class NativeEd25519
    {
        private const string LibName = "libsodium";

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int crypto_sign_verify_detached(
            byte[] sig,
            byte[] msg,
            ulong msgLen,
            byte[] pk);
    }

    public static bool IsValidEd25519PublicKeyBase64(string? pubKeyB64)
    {
        if (string.IsNullOrWhiteSpace(pubKeyB64) || pubKeyB64.Length > 64)
        {
            return false;
        }

        try
        {
            return Convert.FromBase64String(pubKeyB64.Trim()).Length == Ed25519PubKeyBytes;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Verifies the ZTE Enrolling Authority's detached Ed25519 signature over the
    /// immutable endpoint identity and server Root CA + WireGuard pin tuple.
    /// </summary>
    public static bool VerifyServerPinSignature(
        string? authorityPubKeyBase64,
        string? signatureBase64,
        string deviceId,
        string assignedVpnIp,
        string serverWgPubKey,
        string rootCaSha256Hex,
        string clientCertSha256Hex)
    {
        CaiCrypto.EnsureInitialised();

        if (string.IsNullOrWhiteSpace(authorityPubKeyBase64) ||
            string.IsNullOrWhiteSpace(signatureBase64))
        {
            return false;
        }

        try
        {
            byte[] pk = Convert.FromBase64String(authorityPubKeyBase64.Trim());
            byte[] sig = Convert.FromBase64String(signatureBase64.Trim());
            if (pk.Length != Ed25519PubKeyBytes || sig.Length != Ed25519SigBytes)
            {
                return false;
            }

            string transcript =
                $"CTS-VAULT-PIN-V4|{deviceId.Trim()}|{assignedVpnIp.Trim()}|{serverWgPubKey.Trim()}|" +
                $"{rootCaSha256Hex.Trim().ToLowerInvariant()}|{clientCertSha256Hex.Trim().ToLowerInvariant()}";

            byte[] msgBytes = Encoding.UTF8.GetBytes(transcript);
            return NativeEd25519.crypto_sign_verify_detached(sig, msgBytes, (ulong)msgBytes.Length, pk) == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Validates a single-use stateless Ed25519 unlock token ("CTSU4.&lt;payload&gt;.&lt;sig&gt;")
    /// strictly bound to this endpoint's DeviceId, AssignedIp, and live expiry window.
    /// </summary>
    public static bool TryVerifyUnlockToken(
        string? rawToken,
        string? pinnedAuthorityPubKeyBase64,
        string expectedDeviceId,
        string expectedVpnIp,
        out VerifiedUnlockLease? outLease,
        out string errorMessage)
    {
        outLease = null;
        errorMessage = string.Empty;
        CaiCrypto.EnsureInitialised();

        if (string.IsNullOrWhiteSpace(rawToken) || rawToken.Length > 2048)
        {
            errorMessage = "CWE-20 Rejection: Unlock token is empty or exceeds maximum length.";
            return false;
        }

        if (!IsValidEd25519PublicKeyBase64(pinnedAuthorityPubKeyBase64))
        {
            errorMessage = "Vault does not yet hold an Ed25519 Enrolling Authority pin; connect tunnel once to upgrade.";
            return false;
        }

        string[] parts = rawToken.Trim().Split('.');
        if (parts.Length != 3 || !string.Equals(parts[0], "CTSU4", StringComparison.Ordinal))
        {
            errorMessage = "Malformed token prefix (expected CTSU4.<payload>.<signature>).";
            return false;
        }

        try
        {
            byte[] pk = Convert.FromBase64String(pinnedAuthorityPubKeyBase64!.Trim());
            byte[] payloadBytes = DecodeBase64Url(parts[1]);
            byte[] sigBytes = DecodeBase64Url(parts[2]);

            if (sigBytes.Length != Ed25519SigBytes)
            {
                errorMessage = "Invalid Ed25519 signature byte length.";
                return false;
            }

            VerifiedUnlockLease? lease = JsonSerializer.Deserialize<VerifiedUnlockLease>(payloadBytes);
            if (lease == null ||
                lease.Version != 4 ||
                !string.Equals(lease.Action, "unlock_decommission", StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(lease.Nonce) ||
                lease.Nonce.Length != 32)
            {
                errorMessage = "Unlock token payload failed Schema v4 field validation.";
                return false;
            }

            string transcript =
                $"CTS-UNLOCK-V4|{lease.Action}|{lease.DeviceId}|{lease.AssignedIp}|{lease.ExpiresUnix}|{lease.Nonce}";
            byte[] msgBytes = Encoding.UTF8.GetBytes(transcript);

            if (NativeEd25519.crypto_sign_verify_detached(sigBytes, msgBytes, (ulong)msgBytes.Length, pk) != 0)
            {
                errorMessage = "Ed25519 signature verification FAILED (token not signed by this endpoint's server).";
                return false;
            }

            if (!string.Equals(lease.DeviceId, expectedDeviceId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(lease.AssignedIp, expectedVpnIp, StringComparison.OrdinalIgnoreCase))
            {
                errorMessage = "Unlock token was minted for a different endpoint DeviceID or VPN IP.";
                return false;
            }

            long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (lease.ExpiresUnix < nowUnix || lease.ExpiresUnix > nowUnix + 86_460)
            {
                errorMessage = "Unlock token has expired or carries an out-of-bounds expiry timestamp.";
                return false;
            }

            outLease = lease;
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"Failed decoding unlock token: {ex.Message}";
            return false;
        }
    }

    private static byte[] DecodeBase64Url(string b64Url)
    {
        string std = b64Url.Replace('-', '+').Replace('_', '/');
        switch (std.Length % 4)
        {
            case 2: std += "=="; break;
            case 3: std += "="; break;
        }
        return Convert.FromBase64String(std);
    }
}

public static class HardwarePlatformBinding
{
    private const uint HkeyLocalMachine = 0x80000002;
    private const uint RrfRtRegSz = 0x00000002;
    private const uint KeyWow6464Key = 0x00010000;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegGetValueW(
        nuint hkey,
        string lpSubKey,
        string lpValue,
        uint dwFlags,
        out uint pdwType,
        StringBuilder pvData,
        ref uint pcbData);

    /// <summary>
    /// Computes a deterministic 64-hex SHA-256 fingerprint of local machine
    /// SMBIOS / OS installation identifiers so copied vault files cannot unseal
    /// on cloned or external hardware.
    /// </summary>
    public static string ComputeLocalHardwareIdHex()
    {
        var sb = new StringBuilder("CTS-HW-BIND-V4");

        if (OperatingSystem.IsWindows())
        {
            string winGuid = ReadWindowsMachineGuid();
            sb.Append('|').Append(string.IsNullOrWhiteSpace(winGuid) ? Environment.MachineName : winGuid);
        }
        else if (OperatingSystem.IsLinux())
        {
            AppendTrimmedFileIfPresent(sb, "/sys/class/dmi/id/product_uuid");
            AppendTrimmedFileIfPresent(sb, "/var/lib/dbus/machine-id");
            AppendTrimmedFileIfPresent(sb, "/etc/machine-id");
        }
        else if (OperatingSystem.IsMacOS())
        {
            AppendTrimmedFileIfPresent(sb, "/var/db/SystemKey");
            sb.Append('|').Append(RuntimeInformation.OSArchitecture);
        }

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    public static byte[] DeriveHardwareBoundAesKey(byte[] rawMasterSeed, string hardwareBindingIdHex)
    {
        byte[] salt = Encoding.UTF8.GetBytes($"CTS-ZTE-HW-SALT-V4|{hardwareBindingIdHex.ToLowerInvariant()}");
        byte[] info = Encoding.UTF8.GetBytes("Cel-Tech-Serv-MachineVault-AES256GCM-Key-v4");
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, rawMasterSeed, 32, salt, info);
    }

    private static void AppendTrimmedFileIfPresent(StringBuilder sb, string path)
    {
        try
        {
            if (File.Exists(path))
            {
                string val = File.ReadAllText(path).Trim();
                if (!string.IsNullOrEmpty(val))
                {
                    sb.Append('|').Append(val);
                }
            }
        }
        catch
        {
            // Ignore unreadable DMI paths on non-x86 / container kernels
        }
    }

    private static string ReadWindowsMachineGuid()
    {
        try
        {
            uint sizeBytes = 256;
            var buf = new StringBuilder(128);
            int rc = RegGetValueW(
                HkeyLocalMachine,
                @"SOFTWARE\Microsoft\Cryptography",
                "MachineGuid",
                RrfRtRegSz | KeyWow6464Key,
                out _,
                buf,
                ref sizeBytes);

            return rc == 0 ? buf.ToString().Trim() : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }
}