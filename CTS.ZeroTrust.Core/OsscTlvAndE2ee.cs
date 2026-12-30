// ==============================================================================
// CTS ZERO TRUST ENGINE - OSSC BINARY TLV CODEC & X25519 + CHACHA20-POLY1305 E2EE
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================
using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CTS.ZeroTrust.Core;

public enum OsscTlvType : ushort
{
    ServerHello   = 0x0001,
    KeepalivePing = 0x0002,
    KeepalivePong = 0x0003,
    SessionOffer  = 0x0010,
    SessionAccept = 0x0011,
    SessionReject = 0x0012,
    SessionClose  = 0x0014,
    RelayCipher   = 0x0020
}

public sealed class OsscTlvFrame
{
    public OsscTlvType Type { get; init; }
    public ushort Flags { get; init; }
    public uint SequenceId { get; init; }
    public byte[] Payload { get; init; } = Array.Empty<byte>();
    public string PayloadUtf8 => Payload.Length == 0 ? string.Empty : Encoding.UTF8.GetString(Payload);
}

public static class OsscTlvCodec
{
    public const int HeaderBytes = 16;
    public const int MaxPayloadBytes = 2 * 1024 * 1024; // 2 MiB CWE-20 cap

    public static byte[] EncodeFrame(OsscTlvType type, uint seqId, ReadOnlySpan<byte> payload, ushort flags = 0)
    {
        if (payload.Length > MaxPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(payload), "TLV payload exceeds 2 MiB ceiling.");
        }

        byte[] frame = new byte[HeaderBytes + payload.Length];
        frame[0] = (byte)'O';
        frame[1] = (byte)'S';
        frame[2] = (byte)'S';
        frame[3] = (byte)'C';
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4, 2), (ushort)type);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(6, 2), flags);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(8, 4), seqId);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(12, 4), (uint)payload.Length);

        if (!payload.IsEmpty)
        {
            payload.CopyTo(frame.AsSpan(HeaderBytes));
        }

        return frame;
    }

    public static byte[] EncodeJsonFrame(OsscTlvType type, uint seqId, string json) =>
        EncodeFrame(type, seqId, Encoding.UTF8.GetBytes(json));

    public static async Task<OsscTlvFrame?> ReadFrameAsync(Stream stream, CancellationToken ct = default)
    {
        byte[] hdr = new byte[HeaderBytes];
        int gotHeader = await ReadExactOrEofAsync(stream, hdr, ct).ConfigureAwait(false);
        if (gotHeader == 0)
        {
            return null; // Clean EOF
        }
        if (gotHeader < HeaderBytes ||
            hdr[0] != (byte)'O' || hdr[1] != (byte)'S' || hdr[2] != (byte)'S' || hdr[3] != (byte)'C')
        {
            throw new InvalidDataException("Invalid or truncated OSSC binary TLV frame header.");
        }

        ushort rawType = BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(4, 2));
        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(6, 2));
        uint seq = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(8, 4));
        uint len = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(12, 4));

        if (len > MaxPayloadBytes)
        {
            throw new InvalidDataException($"CWE-20 Rejection: TLV frame length {len} exceeds 2 MiB.");
        }

        byte[] payload = len == 0 ? Array.Empty<byte>() : new byte[len];
        if (len > 0)
        {
            int gotBody = await ReadExactOrEofAsync(stream, payload, ct).ConfigureAwait(false);
            if (gotBody < (int)len)
            {
                throw new EndOfStreamException("Unexpected EOF inside OSSC binary TLV payload.");
            }
        }

        return new OsscTlvFrame
        {
            Type = (OsscTlvType)rawType,
            Flags = flags,
            SequenceId = seq,
            Payload = payload
        };
    }

    private static async Task<int> ReadExactOrEofAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (n == 0)
            {
                return total;
            }
            total += n;
        }
        return total;
    }
}

/// <summary>
/// Ephemeral X25519 ECDH + HKDF-SHA256 + libsodium IETF ChaCha20-Poly1305 AEAD
/// session box (works identically across Gentoo Linux, all Windows 10 builds, and macOS).
/// </summary>
public sealed class OsscCipherBox : IDisposable
{
    private const int KeyBytes = 32;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int MaxPacketBytes = 2 * 1024 * 1024;

    private readonly object _txLock = new();
    private readonly object _rxLock = new();
    private readonly byte[] _txKey;
    private readonly byte[] _rxKey;
    private readonly byte[] _txNoncePrefix; // 4 bytes
    private readonly byte[] _rxNoncePrefix; // 4 bytes
    private readonly byte[] _aadBytes;

    private ulong _txSeq;
    private ulong _highestRxSeq;
    private bool _rxSeenAny;
    private bool _disposed;

    public string SessionId { get; }
    public string SasFingerprint { get; }

    private static class NativeAead
    {
        private const string LibName = "libsodium";

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int crypto_scalarmult_base(byte[] publicKey, byte[] secretKey);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int crypto_scalarmult(byte[] sharedSecret, byte[] mySecretKey, byte[] peerPublicKey);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int crypto_aead_chacha20poly1305_ietf_encrypt(
            byte[] ciphertext,
            out ulong ciphertextLen,
            byte[] message,
            ulong messageLen,
            byte[] ad,
            ulong adLen,
            IntPtr nsec,
            byte[] npub,
            byte[] key);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int crypto_aead_chacha20poly1305_ietf_decrypt(
            byte[] message,
            out ulong messageLen,
            IntPtr nsec,
            byte[] ciphertext,
            ulong ciphertextLen,
            byte[] ad,
            ulong adLen,
            byte[] npub,
            byte[] key);
    }

    private OsscCipherBox(
        string sessionId,
        byte[] txKey,
        byte[] rxKey,
        byte[] txNoncePrefix,
        byte[] rxNoncePrefix,
        string sasFingerprint)
    {
        SessionId = sessionId;
        _txKey = txKey;
        _rxKey = rxKey;
        _txNoncePrefix = txNoncePrefix;
        _rxNoncePrefix = rxNoncePrefix;
        _aadBytes = Encoding.UTF8.GetBytes($"CTS-OSSC-E2EE-AAD-V1|{sessionId}");
        SasFingerprint = sasFingerprint;
    }

    public static (byte[] PrivateKey, string PublicKeyBase64) GenerateEphemeralX25519KeyPair()
    {
        CaiCrypto.EnsureInitialised();
        byte[] sk = new byte[KeyBytes];
        byte[] pk = new byte[KeyBytes];
        RandomNumberGenerator.Fill(sk);
        sk[0] &= 248;
        sk[31] &= 127;
        sk[31] |= 64;

        if (NativeAead.crypto_scalarmult_base(pk, sk) != 0)
        {
            CryptographicOperations.ZeroMemory(sk);
            throw new CryptographicException("X25519 ephemeral key generation failed.");
        }

        return (sk, Convert.ToBase64String(pk));
    }

    public static OsscCipherBox DeriveFromX25519(
        string sessionId,
        byte[] myPrivateKey,
        string myPublicKeyBase64,
        string peerPublicKeyBase64,
        bool isInitiator)
    {
        CaiCrypto.EnsureInitialised();
        byte[] peerPk = Convert.FromBase64String(peerPublicKeyBase64.Trim());
        if (peerPk.Length != KeyBytes || myPrivateKey.Length != KeyBytes)
        {
            throw new CryptographicException("Invalid X25519 key length during E2EE derivation.");
        }

        byte[] rawShared = new byte[KeyBytes];
        try
        {
            if (NativeAead.crypto_scalarmult(rawShared, myPrivateKey, peerPk) != 0)
            {
                throw new CryptographicException("Rejected invalid or low-order peer X25519 public key.");
            }

            string initiatorPub = isInitiator ? myPublicKeyBase64.Trim() : peerPublicKeyBase64.Trim();
            string targetPub = isInitiator ? peerPublicKeyBase64.Trim() : myPublicKeyBase64.Trim();

            byte[] salt = Encoding.UTF8.GetBytes($"CTS-OSSC-E2EE-SALT-V1|{sessionId}|{initiatorPub}|{targetPub}");
            byte[] i2tMaterial = HKDF.DeriveKey(
                HashAlgorithmName.SHA256, rawShared, 36, salt, Encoding.UTF8.GetBytes("initiator->target"));
            byte[] t2iMaterial = HKDF.DeriveKey(
                HashAlgorithmName.SHA256, rawShared, 36, salt, Encoding.UTF8.GetBytes("target->initiator"));
            byte[] sasBytes = HKDF.DeriveKey(
                HashAlgorithmName.SHA256, rawShared, 4, salt, Encoding.UTF8.GetBytes("sas-pin-v1"));

            try
            {
                byte[] txKey = isInitiator ? i2tMaterial[..32] : t2iMaterial[..32];
                byte[] rxKey = isInitiator ? t2iMaterial[..32] : i2tMaterial[..32];
                byte[] txPrefix = isInitiator ? i2tMaterial[32..36] : t2iMaterial[32..36];
                byte[] rxPrefix = isInitiator ? t2iMaterial[32..36] : i2tMaterial[32..36];
                string sasHex = Convert.ToHexString(sasBytes).ToLowerInvariant();

                return new OsscCipherBox(sessionId, txKey, rxKey, txPrefix, rxPrefix, sasHex);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(i2tMaterial);
                CryptographicOperations.ZeroMemory(t2iMaterial);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(rawShared);
        }
    }

    /// <summary>
    /// Encrypts plaintext into [8-byte big-endian sequence || ChaCha20-Poly1305 ciphertext+tag].
    /// </summary>
    public byte[] SealPacket(byte[] plaintext)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (plaintext.Length > MaxPacketBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(plaintext));
        }

        ulong seq;
        byte[] nonce = new byte[NonceBytes];
        lock (_txLock)
        {
            seq = ++_txSeq;
            Buffer.BlockCopy(_txNoncePrefix, 0, nonce, 0, 4);
            BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4, 8), seq);
        }

        byte[] cipherAndTag = new byte[plaintext.Length + TagBytes];
        int rc = NativeAead.crypto_aead_chacha20poly1305_ietf_encrypt(
            cipherAndTag,
            out ulong writtenLen,
            plaintext,
            (ulong)plaintext.Length,
            _aadBytes,
            (ulong)_aadBytes.Length,
            IntPtr.Zero,
            nonce,
            _txKey);

        if (rc != 0 || writtenLen != (ulong)cipherAndTag.Length)
        {
            throw new CryptographicException("ChaCha20-Poly1305 E2EE packet encryption failed.");
        }

        byte[] wire = new byte[8 + cipherAndTag.Length];
        BinaryPrimitives.WriteUInt64BigEndian(wire.AsSpan(0, 8), seq);
        Buffer.BlockCopy(cipherAndTag, 0, wire, 8, cipherAndTag.Length);
        return wire;
    }

    public byte[] OpenPacket(byte[] wirePacket)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (wirePacket.Length < 8 + TagBytes || wirePacket.Length > 8 + MaxPacketBytes + TagBytes)
        {
            throw new CryptographicException("Malformed or oversized E2EE wire packet.");
        }

        ulong seq = BinaryPrimitives.ReadUInt64BigEndian(wirePacket.AsSpan(0, 8));
        byte[] nonce = new byte[NonceBytes];
        Buffer.BlockCopy(_rxNoncePrefix, 0, nonce, 0, 4);
        BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4, 8), seq);

        int cipherLen = wirePacket.Length - 8;
        byte[] cipherAndTag = new byte[cipherLen];
        Buffer.BlockCopy(wirePacket, 8, cipherAndTag, 0, cipherLen);

        byte[] plain = new byte[cipherLen - TagBytes];
        int rc = NativeAead.crypto_aead_chacha20poly1305_ietf_decrypt(
            plain,
            out ulong plainLen,
            IntPtr.Zero,
            cipherAndTag,
            (ulong)cipherLen,
            _aadBytes,
            (ulong)_aadBytes.Length,
            nonce,
            _rxKey);

        if (rc != 0 || plainLen != (ulong)plain.Length)
        {
            throw new CryptographicException("ChaCha20-Poly1305 authentication tag failed on E2EE packet.");
        }

        lock (_rxLock)
        {
            if (seq == 0 || (_rxSeenAny && seq <= _highestRxSeq))
            {
                CryptographicOperations.ZeroMemory(plain);
                throw new CryptographicException("Replay Rejected: Out-of-order or duplicate E2EE sequence counter.");
            }
            _rxSeenAny = true;
            _highestRxSeq = seq;
        }

        return plain;
    }

    public static async Task WriteLengthPrefixedPacketAsync(Stream stream, byte[] packet, CancellationToken ct)
    {
        byte[] lenPrefix = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenPrefix, packet.Length);
        await stream.WriteAsync(lenPrefix, ct).ConfigureAwait(false);
        await stream.WriteAsync(packet, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<byte[]?> ReadLengthPrefixedPacketAsync(Stream stream, CancellationToken ct)
    {
        byte[] lenPrefix = new byte[4];
        int readHdr = 0;
        while (readHdr < 4)
        {
            int n = await stream.ReadAsync(lenPrefix.AsMemory(readHdr, 4 - readHdr), ct).ConfigureAwait(false);
            if (n == 0) return null;
            readHdr += n;
        }

        int len = BinaryPrimitives.ReadInt32BigEndian(lenPrefix);
        if (len <= 0 || len > MaxPacketBytes + 64)
        {
            throw new InvalidDataException("Invalid length-prefixed E2EE packet size.");
        }

        byte[] body = new byte[len];
        int got = 0;
        while (got < len)
        {
            int n = await stream.ReadAsync(body.AsMemory(got, len - got), ct).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException("Unexpected EOF reading E2EE packet.");
            got += n;
        }

        return body;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CryptographicOperations.ZeroMemory(_txKey);
        CryptographicOperations.ZeroMemory(_rxKey);
        CryptographicOperations.ZeroMemory(_txNoncePrefix);
        CryptographicOperations.ZeroMemory(_rxNoncePrefix);
    }
}