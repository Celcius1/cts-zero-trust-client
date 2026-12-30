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
    public int SchemaVersion { get; set; } = 4;
    public ulong VaultGeneration { get; set; } = 1;
    public string HardwareBindingId { get; set; } = string.Empty;
    public string PinnedAuthorityEd25519PubKey { get; set; } = string.Empty;
    public string AuthorityPinSignature { get; set; } = string.Empty;
    public List<string> ConsumedUnlockNonces { get; set; } = new();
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

public sealed class MachineVaultService : IDisposable
{
    private const int AesKeyBytes = 32;
    private const int AesNonceBytes = 12;
    private const int AesTagBytes = 16;

    private static readonly byte[] VaultAadV3 = Encoding.UTF8.GetBytes("Cel-Tech-Serv-ZTE-MachineVault-v3");
    private static readonly byte[] VaultAadV4 = Encoding.UTF8.GetBytes("Cel-Tech-Serv-ZTE-MachineVault-v4");
    private static readonly byte[] GenCounterAadV4 = Encoding.UTF8.GetBytes("Cel-Tech-Serv-ZTE-VaultGen-v4");
    private static readonly byte[] KeyMagicV4 = Encoding.ASCII.GetBytes("CTSK4");

    private readonly SemaphoreSlim _vaultLock = new(1, 1);
    private readonly VaultKernelLock _kernelLock = new();
    private readonly string _vaultDir;
    private readonly string _keyPath;
    private readonly string _vaultPath;
    private readonly string _genPath;
    private readonly string _decommissionLeasePath;
    private readonly string _localHardwareIdHex;

    private MachineVaultState? _cachedState;
    private DateTimeOffset? _unlockedUntilUtc;

    public MachineVaultService()
    {
        _vaultDir = ResolvePrivilegedVaultDirectory();
        _keyPath = Path.Combine(_vaultDir, "machine.master.key");
        _vaultPath = Path.Combine(_vaultDir, "machine.cai.vault");
        _genPath = Path.Combine(_vaultDir, "machine.vault.gen");
        _decommissionLeasePath = Path.Combine(_vaultDir, "machine.decommission.lease");
        _localHardwareIdHex = HardwarePlatformBinding.ComputeLocalHardwareIdHex();
    }

    public bool IsKernelImmutableLocked => _kernelLock.IsImmutableActive;

    public DateTimeOffset? DecommissionUnlockedUntilUtc =>
        _unlockedUntilUtc is { } exp && exp > DateTimeOffset.UtcNow ? exp : null;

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
    /// Loads, hardware-verifies, and caches the decrypted machine vault. Automatically
    /// upgrades Schema v3 vaults to Schema v4 + kernel immutable lock on first boot.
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

            var (effectiveKey, keyWasLegacyV3) = await LoadOrCreateMasterKeyLockedAsync(createIfMissing: false, ct).ConfigureAwait(false);
            byte[] envelope = await File.ReadAllBytesAsync(_vaultPath, ct).ConfigureAwait(false);

            if (envelope.Length <= AesNonceBytes + AesTagBytes)
            {
                CryptographicOperations.ZeroMemory(effectiveKey);
                throw new CryptographicException("Machine vault envelope is truncated or corrupted.");
            }

            byte[] nonce = new byte[AesNonceBytes];
            byte[] tag = new byte[AesTagBytes];
            byte[] ciphertext = new byte[envelope.Length - AesNonceBytes - AesTagBytes];

            Buffer.BlockCopy(envelope, 0, nonce, 0, AesNonceBytes);
            Buffer.BlockCopy(envelope, AesNonceBytes, tag, 0, AesTagBytes);
            Buffer.BlockCopy(envelope, AesNonceBytes + AesTagBytes, ciphertext, 0, ciphertext.Length);

            byte[] plaintext = new byte[ciphertext.Length];
            bool migratedFromV3 = false;

            try
            {
                bool hasV4GenFile = File.Exists(_genPath);
                try
                {
                    using var aesV4 = new AesGcm(effectiveKey, AesTagBytes);
                    aesV4.Decrypt(nonce, ciphertext, tag, plaintext, VaultAadV4);
                }
                catch (CryptographicException)
                {
                    if (hasV4GenFile)
                    {
                        throw new CryptographicException(
                            "Tamper Alert: Rejected Schema v3 downgrade or foreign hardware vault swap.");
                    }

                    using var aesV3 = new AesGcm(effectiveKey, AesTagBytes);
                    aesV3.Decrypt(nonce, ciphertext, tag, plaintext, VaultAadV3);
                    migratedFromV3 = true;
                }

                string json = Encoding.UTF8.GetString(plaintext);
                MachineVaultState parsed = JsonSerializer.Deserialize<MachineVaultState>(json)
                    ?? throw new CryptographicException("Machine vault deserialised to null.");

                if (!string.IsNullOrWhiteSpace(parsed.HardwareBindingId) &&
                    !string.Equals(parsed.HardwareBindingId, _localHardwareIdHex, StringComparison.OrdinalIgnoreCase))
                {
                    throw new CryptographicException("Hardware Binding Violation: Vault does not belong to this machine.");
                }

                // Enforce monotonic anti-rollback generation counter
                if (File.Exists(_genPath))
                {
                    ulong minGen = await ReadAuthenticatedGenerationLockedAsync(effectiveKey, ct).ConfigureAwait(false);
                    if (parsed.VaultGeneration < minGen)
                    {
                        throw new CryptographicException(
                            $"Rollback Tamper Alert: Vault generation {parsed.VaultGeneration} is older than sealed generation {minGen}.");
                    }
                }

                // Enforce asymmetric Ed25519 Server Authority signature once pinned
                if (!string.IsNullOrWhiteSpace(parsed.PinnedAuthorityEd25519PubKey))
                {
                    bool sigValid = VaultAttestation.VerifyServerPinSignature(
                        parsed.PinnedAuthorityEd25519PubKey,
                        parsed.AuthorityPinSignature,
                        parsed.DeviceId,
                        parsed.AssignedVpnIp,
                        parsed.PinnedVpnServerPublicKey,
                        parsed.PinnedRootCaSha256,
                        parsed.ClientCertSha256);

                    if (!sigValid)
                    {
                        throw new CryptographicException(
                            "Asymmetric Pin Violation: Machine vault failed Ed25519 Enrolling Authority verification.");
                    }
                }

                if (migratedFromV3 || keyWasLegacyV3 || parsed.SchemaVersion < 4)
                {
                    CtsDiagnostics.Info("CTS-VAULT", "Upgrading local MachineVaultState from Schema v3 to hardware-bound Schema v4...");
                    parsed.SchemaVersion = 4;
                    parsed.HardwareBindingId = _localHardwareIdHex;
                    parsed.VaultGeneration = Math.Max(parsed.VaultGeneration, 1UL);
                    await PersistVaultStateCoreLockedAsync(parsed, forceKeyResealV4: keyWasLegacyV3, ct).ConfigureAwait(false);
                }
                else
                {
                    _kernelLock.EngageLocks(_vaultPath, _keyPath, _genPath);
                }

                _cachedState = parsed;
                CtsDiagnostics.Trace("CTS-VAULT",
                    $"Loaded Schema v{_cachedState.SchemaVersion} Gen #{_cachedState.VaultGeneration} vault for DeviceID={_cachedState.DeviceId}.");
                return _cachedState;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(effectiveKey);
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
    /// pins unless an active Ed25519-signed decommission unlock lease is open.
    /// </summary>
    public async Task EnforceImmutableServerPinAsync(DecryptedCaiPayload incomingCai, CancellationToken ct = default)
    {
        MachineVaultState? existing = await GetStateAsync(ct).ConfigureAwait(false);
        if (existing == null)
        {
            return;
        }

        if (DecommissionUnlockedUntilUtc != null)
        {
            CtsDiagnostics.Info("CTS-VAULT", "Authorised Ed25519 decommission lease active; permitting server repointing.");
            return;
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
                "Security Lock Violation: This endpoint is pinned to another CTS Zero Trust server (requires signed --unlock-vault token).");
        }
    }

    /// <summary>
    /// Atomically increments VaultGeneration, seals MachineVaultState v4, and engages
    /// OS kernel / handle locks.
    /// </summary>
    public async Task SaveStateAsync(MachineVaultState newState, CancellationToken ct = default)
    {
        await _vaultLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            newState.SchemaVersion = 4;
            newState.HardwareBindingId = _localHardwareIdHex;
            ulong prevGen = _cachedState?.VaultGeneration ?? 0UL;
            newState.VaultGeneration = Math.Max(newState.VaultGeneration, prevGen + 1UL);

            if (!string.IsNullOrWhiteSpace(newState.PinnedAuthorityEd25519PubKey))
            {
                bool ok = VaultAttestation.VerifyServerPinSignature(
                    newState.PinnedAuthorityEd25519PubKey,
                    newState.AuthorityPinSignature,
                    newState.DeviceId,
                    newState.AssignedVpnIp,
                    newState.PinnedVpnServerPublicKey,
                    newState.PinnedRootCaSha256,
                    newState.ClientCertSha256);

                if (!ok)
                {
                    throw new CryptographicException("Refused saving vault with invalid Ed25519 authority pin signature.");
                }
            }

            await PersistVaultStateCoreLockedAsync(newState, forceKeyResealV4: false, ct).ConfigureAwait(false);
            _cachedState = newState;
        }
        finally
        {
            _vaultLock.Release();
        }
    }

    /// <summary>
    /// Verifies a stateless Ed25519 server unlock token ("CTSU4.&lt;payload&gt;.&lt;sig&gt;")
    /// and either opens a 15-minute decommission/uninstall window or zero-wipes the vault.
    /// </summary>
    public async Task<(bool Success, string Message)> UnlockOrDecommissionVaultAsync(
        string rawToken,
        bool wipeVaultNow,
        CancellationToken ct = default)
    {
        MachineVaultState? current = await GetStateAsync(ct).ConfigureAwait(false);
        if (current == null)
        {
            return (false, "Endpoint has no sealed vault to unlock.");
        }

        if (!VaultAttestation.TryVerifyUnlockToken(
                rawToken,
                current.PinnedAuthorityEd25519PubKey,
                current.DeviceId,
                current.AssignedVpnIp,
                out VerifiedUnlockLease? lease,
                out string verifyErr) || lease == null)
        {
            CtsDiagnostics.Warn("CTS-VAULT", $"Rejected --unlock-vault attempt: {verifyErr}");
            return (false, verifyErr);
        }

        await _vaultLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (current.ConsumedUnlockNonces.Contains(lease.Nonce))
            {
                return (false, "Replay Rejected: This single-use unlock token has already been consumed.");
            }

            if (wipeVaultNow)
            {
                _kernelLock.ReleaseForAuthorisedMutation(_vaultPath, _keyPath, _genPath);
                await ZeroWipeFileIfPresentAsync(_vaultPath, ct).ConfigureAwait(false);
                await ZeroWipeFileIfPresentAsync(_keyPath, ct).ConfigureAwait(false);
                await ZeroWipeFileIfPresentAsync(_genPath, ct).ConfigureAwait(false);
                await ZeroWipeFileIfPresentAsync(_decommissionLeasePath, ct).ConfigureAwait(false);

                _cachedState = null;
                _unlockedUntilUtc = null;
                CtsDiagnostics.Info("CTS-VAULT", "Authorised Ed25519 decommission complete; machine vault zero-wiped.");
                return (true, "Endpoint vault unlocked and zero-wiped cleanly.");
            }

            current.ConsumedUnlockNonces.Add(lease.Nonce);
            if (current.ConsumedUnlockNonces.Count > 32)
            {
                current.ConsumedUnlockNonces.RemoveAt(0);
            }
            current.VaultGeneration += 1UL;

            DateTimeOffset leaseExp = DateTimeOffset.FromUnixTimeSeconds(
                Math.Min(lease.ExpiresUnix, DateTimeOffset.UtcNow.AddMinutes(15).ToUnixTimeSeconds()));
            _unlockedUntilUtc = leaseExp;

            await PersistVaultStateCoreLockedAsync(current, forceKeyResealV4: false, ct).ConfigureAwait(false);
            _kernelLock.ReleaseForAuthorisedMutation(_vaultPath, _keyPath, _genPath);

            byte[] leaseMarker = Encoding.UTF8.GetBytes(leaseExp.ToUnixTimeSeconds().ToString());
            await WriteRestrictedFileBytesAsync(_decommissionLeasePath, leaseMarker, ct).ConfigureAwait(false);

            _cachedState = current;
            return (true, $"Vault unlocked until {leaseExp:u} (uninstall or repoint permitted during window).");
        }
        finally
        {
            _vaultLock.Release();
        }
    }

    private async Task PersistVaultStateCoreLockedAsync(
        MachineVaultState stateToSave,
        bool forceKeyResealV4,
        CancellationToken ct)
    {
        EnsureLockedDirectoryExists();
        _kernelLock.ReleaseForAuthorisedMutation(_vaultPath, _keyPath, _genPath);

        var (masterKey, _) = await LoadOrCreateMasterKeyLockedAsync(
            createIfMissing: true,
            ct,
            forceResealV4: forceKeyResealV4).ConfigureAwait(false);

        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(stateToSave);
        byte[] nonce = new byte[AesNonceBytes];
        byte[] tag = new byte[AesTagBytes];
        byte[] ciphertext = new byte[plaintext.Length];
        RandomNumberGenerator.Fill(nonce);

        try
        {
            using (var aes = new AesGcm(masterKey, AesTagBytes))
            {
                aes.Encrypt(nonce, plaintext, ciphertext, tag, VaultAadV4);
            }

            byte[] envelope = new byte[AesNonceBytes + AesTagBytes + ciphertext.Length];
            Buffer.BlockCopy(nonce, 0, envelope, 0, AesNonceBytes);
            Buffer.BlockCopy(tag, 0, envelope, AesNonceBytes, AesTagBytes);
            Buffer.BlockCopy(ciphertext, 0, envelope, AesNonceBytes + AesTagBytes, ciphertext.Length);

            string tmpPath = $"{_vaultPath}.tmp.{Environment.ProcessId}";
            await WriteRestrictedFileBytesAsync(tmpPath, envelope, ct).ConfigureAwait(false);
            File.Move(tmpPath, _vaultPath, overwrite: true);

            await WriteAuthenticatedGenerationLockedAsync(masterKey, stateToSave.VaultGeneration, ct).ConfigureAwait(false);

            if (File.Exists(_decommissionLeasePath) && DecommissionUnlockedUntilUtc == null)
            {
                File.Delete(_decommissionLeasePath);
            }

            CtsDiagnostics.Info("CTS-VAULT",
                $"Sealed Vault v4 Gen #{stateToSave.VaultGeneration} ({stateToSave.EnrolledOperators.Count} operator(s)).");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(masterKey);
            CryptographicOperations.ZeroMemory(plaintext);

            if (DecommissionUnlockedUntilUtc == null)
            {
                _kernelLock.EngageLocks(_vaultPath, _keyPath, _genPath);
            }
        }
    }

    private async Task WriteAuthenticatedGenerationLockedAsync(byte[] masterKey, ulong generation, CancellationToken ct)
    {
        byte[] plainGen = BitConverter.GetBytes(generation);
        byte[] nonce = new byte[AesNonceBytes];
        byte[] tag = new byte[AesTagBytes];
        byte[] cipher = new byte[plainGen.Length];
        RandomNumberGenerator.Fill(nonce);

        using var aes = new AesGcm(masterKey, AesTagBytes);
        aes.Encrypt(nonce, plainGen, cipher, tag, GenCounterAadV4);

        byte[] blob = new byte[AesNonceBytes + AesTagBytes + cipher.Length];
        Buffer.BlockCopy(nonce, 0, blob, 0, AesNonceBytes);
        Buffer.BlockCopy(tag, 0, blob, AesNonceBytes, AesTagBytes);
        Buffer.BlockCopy(cipher, 0, blob, AesNonceBytes + AesTagBytes, cipher.Length);

        string tmpGen = $"{_genPath}.tmp.{Environment.ProcessId}";
        await WriteRestrictedFileBytesAsync(tmpGen, blob, ct).ConfigureAwait(false);
        File.Move(tmpGen, _genPath, overwrite: true);
    }

    private async Task<ulong> ReadAuthenticatedGenerationLockedAsync(byte[] masterKey, CancellationToken ct)
    {
        byte[] blob = await File.ReadAllBytesAsync(_genPath, ct).ConfigureAwait(false);
        if (blob.Length != AesNonceBytes + AesTagBytes + sizeof(ulong))
        {
            throw new CryptographicException("Vault generation counter file is corrupted.");
        }

        byte[] nonce = new byte[AesNonceBytes];
        byte[] tag = new byte[AesTagBytes];
        byte[] cipher = new byte[sizeof(ulong)];
        byte[] plain = new byte[sizeof(ulong)];

        Buffer.BlockCopy(blob, 0, nonce, 0, AesNonceBytes);
        Buffer.BlockCopy(blob, AesNonceBytes, tag, 0, AesTagBytes);
        Buffer.BlockCopy(blob, AesNonceBytes + AesTagBytes, cipher, 0, sizeof(ulong));

        using var aes = new AesGcm(masterKey, AesTagBytes);
        aes.Decrypt(nonce, cipher, tag, plain, GenCounterAadV4);
        return BitConverter.ToUInt64(plain, 0);
    }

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
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

            security.AddAccessRule(new FileSystemAccessRule(
                systemSid,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));

            bool runningAsSystem = WindowsIdentity.GetCurrent().IsSystem;
            FileSystemRights adminRights = runningAsSystem
                ? (FileSystemRights.ReadAndExecute | FileSystemRights.ListDirectory)
                : FileSystemRights.FullControl;

            security.AddAccessRule(new FileSystemAccessRule(
                adminsSid,
                adminRights,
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

    private async Task<(byte[] EffectiveKey, bool WasLegacyV3)> LoadOrCreateMasterKeyLockedAsync(
        bool createIfMissing,
        CancellationToken ct,
        bool forceResealV4 = false)
    {
        if (File.Exists(_keyPath))
        {
            byte[] stored = await File.ReadAllBytesAsync(_keyPath, ct).ConfigureAwait(false);
            bool isV4Envelope = stored.Length > KeyMagicV4.Length &&
                                stored.AsSpan(0, KeyMagicV4.Length).SequenceEqual(KeyMagicV4);

            if (isV4Envelope)
            {
                byte[] wrappedPayload = stored[KeyMagicV4.Length..];
                byte[] rawSeed = OperatingSystem.IsWindows()
                    ? ProtectedData.Unprotect(wrappedPayload, VaultAadV4, DataProtectionScope.LocalMachine)
                    : wrappedPayload;

                try
                {
                    if (rawSeed.Length != AesKeyBytes)
                    {
                        throw new CryptographicException("Invalid v4 master seed length.");
                    }
                    byte[] derived = HardwarePlatformBinding.DeriveHardwareBoundAesKey(rawSeed, _localHardwareIdHex);
                    return (derived, false);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(rawSeed);
                }
            }

            // Legacy Schema v3 key format: unwrap cleanly and optionally reseal into v4 hardware-bound format
            byte[] legacyKey = OperatingSystem.IsWindows()
                ? ProtectedData.Unprotect(stored, VaultAadV3, DataProtectionScope.LocalMachine)
                : stored;

            if (legacyKey.Length != AesKeyBytes)
            {
                CryptographicOperations.ZeroMemory(legacyKey);
                throw new CryptographicException("Invalid master key length in privileged vault.");
            }

            if (forceResealV4)
            {
                try
                {
                    await PersistV4MasterSeedLockedAsync(legacyKey, ct).ConfigureAwait(false);
                    byte[] upgradedKey = HardwarePlatformBinding.DeriveHardwareBoundAesKey(legacyKey, _localHardwareIdHex);
                    return (upgradedKey, false);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(legacyKey);
                }
            }

            return (legacyKey, true);
        }

        if (!createIfMissing)
        {
            throw new FileNotFoundException("Privileged master key does not exist.");
        }

        byte[] newSeed = new byte[AesKeyBytes];
        RandomNumberGenerator.Fill(newSeed);
        try
        {
            await PersistV4MasterSeedLockedAsync(newSeed, ct).ConfigureAwait(false);
            byte[] effective = HardwarePlatformBinding.DeriveHardwareBoundAesKey(newSeed, _localHardwareIdHex);
            return (effective, false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(newSeed);
        }
    }

    private async Task PersistV4MasterSeedLockedAsync(byte[] rawSeed, CancellationToken ct)
    {
        byte[] body = OperatingSystem.IsWindows()
            ? ProtectedData.Protect(rawSeed, VaultAadV4, DataProtectionScope.LocalMachine)
            : rawSeed;

        byte[] envelope = new byte[KeyMagicV4.Length + body.Length];
        Buffer.BlockCopy(KeyMagicV4, 0, envelope, 0, KeyMagicV4.Length);
        Buffer.BlockCopy(body, 0, envelope, KeyMagicV4.Length, body.Length);

        string tmpKey = $"{_keyPath}.tmp.{Environment.ProcessId}";
        await WriteRestrictedFileBytesAsync(tmpKey, envelope, ct).ConfigureAwait(false);
        File.Move(tmpKey, _keyPath, overwrite: true);
    }

    private static async Task ZeroWipeFileIfPresentAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            return;
        }

        long len = Math.Max(new FileInfo(path).Length, 64L);
        byte[] zeros = new byte[len];
        await File.WriteAllBytesAsync(path, zeros, ct).ConfigureAwait(false);
        File.Delete(path);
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

    public void Dispose()
    {
        _kernelLock.Dispose();
        _vaultLock.Dispose();
    }
}