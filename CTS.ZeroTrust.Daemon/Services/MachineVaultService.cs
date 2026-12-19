// ==============================================================================
// CTS ZERO TRUST ENGINE - PRIVILEGED MACHINE VAULT & IMMUTABLE SERVER PINNING
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================
// SECURITY RATIONALE:
// Stores all endpoint cryptographic keys (WireGuard Curve25519 + permanent mTLS
// ECDSA P-256 private key) and the enrolling server's Root CA + WireGuard pins
// inside a root/SYSTEM-owned AES-256-GCM encrypted vault. Userspace apps and
// unprivileged operators never touch raw private keys and cannot repoint the
// endpoint or Open Source Secure Central (OSSC) agent to another server.
// ==============================================================================

using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using CTS.ZeroTrust.Core;

namespace CTS.ZeroTrust.Daemon.Services;

public sealed class MachineVaultState
{
    public int SchemaVersion { get; set; } = 3;
    public string DeviceId { get; set; } = string.Empty;
    public string MachineName { get; set; } = string.Empty;
    public string DeviceType { get; set; } = "desktop";
    public string AssignedVpnIp { get; set; } = string.Empty;

    // Permanent WireGuard Tunnel Credentials
    public string WireGuardPrivateKey { get; set; } = string.Empty;
    public string WireGuardPublicKey { get; set; } = string.Empty;

    // Immutable Enrolling-Server Pins (Anti-Repointing Lock for ZTE & OSSC)
    public string PinnedVpnEndpoint { get; set; } = string.Empty;
    public string PinnedVpnServerPublicKey { get; set; } = string.Empty;
    public string PinnedGatewayInternalUrl { get; set; } = string.Empty;
    public string PinnedRootCaPem { get; set; } = string.Empty;
    public string PinnedRootCaSha256 { get; set; } = string.Empty;

    // Permanent Endpoint mTLS 1.3 Identity
    public string ClientCertPem { get; set; } = string.Empty;
    public string ClientPrivateKeyPem { get; set; } = string.Empty;
    public string ClientCertSha256 { get; set; } = string.Empty;

    // Operators Enrolled into this Desktop's Multi-User Vault
    public List<EnrolledOperatorSummary> EnrolledOperators { get; set; } = new();
}

public sealed class MachineVaultService
{
    private const int AesKeyBytes = 32;
    private const int AesNonceBytes = 12;
    private const int AesTagBytes = 16;

    // Associated Authenticated Data binding ciphertext strictly to Cel-Tech-Serv ZTE
    private static readonly byte[] VaultAad = Encoding.UTF8.GetBytes("Cel-Tech-Serv-ZTE-MachineVault-v3");

    private readonly SemaphoreSlim _vaultLock = new(1, 1);
    private readonly string _vaultDir;
    private readonly string _keyPath;
    private readonly string _vaultPath;
    private MachineVaultState? _cachedState;

    public MachineVaultService()
    {
        _vaultDir = ResolvePrivilegedVaultDirectory();
        _keyPath = Path.Combine(_vaultDir, "machine.master.key");
        _vaultPath = Path.Combine(_vaultDir, "machine.cai.vault");
    }

    private static string ResolvePrivilegedVaultDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            string commonAppData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            return Path.Combine(commonAppData, "Cel-Tech-Serv", "ZTE");
        }

        if (OperatingSystem.IsMacOS())
        {
            return "/Library/Application Support/Cel-Tech-Serv/ZTE";
        }

        return "/var/lib/cts-zte";
    }

    /// <summary>
    /// Loads and caches the decrypted machine vault if this endpoint has completed
    /// .cai adoption; returns null on an unprovisioned factory endpoint.
    /// </summary>
    public async Task<MachineVaultState?> GetStateAsync(CancellationToken ct = default)
    {
        await _vaultLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_cachedState != null)
            {
                return _cachedState;
            }

            if (!File.Exists(_vaultPath) || !File.Exists(_keyPath))
            {
                CtsDiagnostics.Trace("CTS-VAULT", $"No provisioned machine vault at {_vaultPath}.");
                return null;
            }

            byte[] masterKey = await LoadOrCreateMasterKeyLockedAsync(createIfMissing: false, ct).ConfigureAwait(false);
            byte[] envelope = await File.ReadAllBytesAsync(_vaultPath, ct).ConfigureAwait(false);

            if (envelope.Length <= AesNonceBytes + AesTagBytes)
            {
                throw new CryptographicException("Machine vault envelope is truncated or corrupted.");
            }

            byte[] nonce = new byte[AesNonceBytes];
            byte[] tag = new byte[AesTagBytes];
            byte[] ciphertext = new byte[envelope.Length - AesNonceBytes - AesTagBytes];

            Buffer.BlockCopy(envelope, 0, nonce, 0, AesNonceBytes);
            Buffer.BlockCopy(envelope, AesNonceBytes, tag, 0, AesTagBytes);
            Buffer.BlockCopy(envelope, AesNonceBytes + AesTagBytes, ciphertext, 0, ciphertext.Length);

            byte[] plaintext = new byte[ciphertext.Length];
            try
            {
                using var aes = new AesGcm(masterKey, AesTagBytes);
                aes.Decrypt(nonce, ciphertext, tag, plaintext, VaultAad);

                string json = Encoding.UTF8.GetString(plaintext);
                _cachedState = JsonSerializer.Deserialize<MachineVaultState>(json)
                               ?? throw new CryptographicException("Machine vault deserialised to null.");

                CtsDiagnostics.Trace("CTS-VAULT", $"Loaded locked vault for DeviceID={_cachedState.DeviceId} ({_cachedState.AssignedVpnIp}).");
                return _cachedState;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(masterKey);
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        finally
        {
            _vaultLock.Release();
        }
    }

    /// <summary>
    /// Verifies that an incoming .cai payload matches the immutable enrolling server
    /// pins if this machine is already provisioned. Blocks repointing attacks.
    /// </summary>
    public async Task EnforceImmutableServerPinAsync(DecryptedCaiPayload incomingCai, CancellationToken ct = default)
    {
        MachineVaultState? existing = await GetStateAsync(ct).ConfigureAwait(false);
        if (existing == null)
        {
            return; // First-time adoption on unprovisioned endpoint
        }

        string incomingCaSha256 = CaiCrypto.ComputeCertificateDerSha256Hex(incomingCai.Mtls.RootCaCertPem);

        byte[] pinnedCaBytes = Encoding.ASCII.GetBytes(existing.PinnedRootCaSha256.ToLowerInvariant());
        byte[] incomingCaBytes = Encoding.ASCII.GetBytes(incomingCaSha256.ToLowerInvariant());

        byte[] pinnedWgBytes = Encoding.ASCII.GetBytes(existing.PinnedVpnServerPublicKey);
        byte[] incomingWgBytes = Encoding.ASCII.GetBytes(incomingCai.WireGuard.ServerPublicKey);

        bool caMatches = CryptographicOperations.FixedTimeEquals(pinnedCaBytes, incomingCaBytes);
        bool wgMatches = CryptographicOperations.FixedTimeEquals(pinnedWgBytes, incomingWgBytes);

        if (!caMatches || !wgMatches)
        {
            CtsDiagnostics.Error("CTS-VAULT", "SECURITY ALERT: Rejected .cai repointing attempt against locked Secure Central endpoint!");
            throw new CryptographicException(
                "Security Lock Violation: This endpoint is immutably pinned to another CTS Zero Trust server.");
        }
    }

    /// <summary>
    /// Atomically seals and writes the updated MachineVaultState to disk with
    /// root/SYSTEM-only permissions.
    /// </summary>
    public async Task SaveStateAsync(MachineVaultState newState, CancellationToken ct = default)
    {
        await _vaultLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureLockedDirectoryExists();
            byte[] masterKey = await LoadOrCreateMasterKeyLockedAsync(createIfMissing: true, ct).ConfigureAwait(false);

            byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(newState);
            byte[] nonce = new byte[AesNonceBytes];
            byte[] tag = new byte[AesTagBytes];
            byte[] ciphertext = new byte[plaintext.Length];
            RandomNumberGenerator.Fill(nonce);

            try
            {
                using var aes = new AesGcm(masterKey, AesTagBytes);
                aes.Encrypt(nonce, plaintext, ciphertext, tag, VaultAad);

                byte[] envelope = new byte[AesNonceBytes + AesTagBytes + ciphertext.Length];
                Buffer.BlockCopy(nonce, 0, envelope, 0, AesNonceBytes);
                Buffer.BlockCopy(tag, 0, envelope, AesNonceBytes, AesTagBytes);
                Buffer.BlockCopy(ciphertext, 0, envelope, AesNonceBytes + AesTagBytes, ciphertext.Length);

                string tmpPath = $"{_vaultPath}.tmp.{Environment.ProcessId}";
                await WriteRestrictedFileBytesAsync(tmpPath, envelope, ct).ConfigureAwait(false);
                File.Move(tmpPath, _vaultPath, overwrite: true);

                _cachedState = newState;
                CtsDiagnostics.Info("CTS-VAULT", $"Machine vault sealed atomically ({newState.EnrolledOperators.Count} enrolled operator(s)).");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(masterKey);
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        finally
        {
            _vaultLock.Release();
        }
    }

    // --------------------------------------------------------------------------
    // PLATFORM KEY WRAPPING & DIRECTORY HARDENING HELPERS
    // --------------------------------------------------------------------------
    private void EnsureLockedDirectoryExists()
    {
        if (!Directory.Exists(_vaultDir))
        {
            Directory.CreateDirectory(_vaultDir);
        }

        if (OperatingSystem.IsWindows())
        {
            var dirInfo = new DirectoryInfo(_vaultDir);
            var security = new DirectorySecurity();
            // Disable inheritance and strip any inherited standard Users read ACEs
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

            security.AddAccessRule(new FileSystemAccessRule(
                systemSid,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));

            security.AddAccessRule(new FileSystemAccessRule(
                adminsSid,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));

            dirInfo.SetAccessControl(security);
        }
        else
        {
            File.SetUnixFileMode(_vaultDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private async Task<byte[]> LoadOrCreateMasterKeyLockedAsync(bool createIfMissing, CancellationToken ct)
    {
        if (File.Exists(_keyPath))
        {
            byte[] stored = await File.ReadAllBytesAsync(_keyPath, ct).ConfigureAwait(false);
            if (OperatingSystem.IsWindows())
            {
                return ProtectedData.Unprotect(stored, VaultAad, DataProtectionScope.LocalMachine);
            }

            if (stored.Length != AesKeyBytes)
            {
                throw new CryptographicException("Invalid master key length in privileged vault.");
            }
            return stored;
        }

        if (!createIfMissing)
        {
            throw new FileNotFoundException("Privileged master key does not exist.");
        }

        byte[] rawKey = new byte[AesKeyBytes];
        RandomNumberGenerator.Fill(rawKey);

        byte[] bytesToPersist = OperatingSystem.IsWindows()
            ? ProtectedData.Protect(rawKey, VaultAad, DataProtectionScope.LocalMachine)
            : rawKey;

        string tmpKey = $"{_keyPath}.tmp.{Environment.ProcessId}";
        await WriteRestrictedFileBytesAsync(tmpKey, bytesToPersist, ct).ConfigureAwait(false);
        File.Move(tmpKey, _keyPath, overwrite: true);

        return rawKey;
    }

    private static async Task WriteRestrictedFileBytesAsync(string path, byte[] content, CancellationToken ct)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None
        };

        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        await using var fs = new FileStream(path, options);
        await fs.WriteAsync(content.AsMemory(), ct).ConfigureAwait(false);
        await fs.FlushAsync(ct).ConfigureAwait(false);
    }
}