// Adapted from windows-bt-proxy-for-ha (https://github.com/rubenwe/windows-bt-proxy-for-ha, MIT licence in
// WinUIAppKit/EspHome/LICENSE-windows-bt-proxy-for-ha.txt,
// Copyright (c) 2026 Ruben W.), Crypto/CipherState.cs: ported from .NET's ChaCha20Poly1305 to BouncyCastle's.
using System.Buffers.Binary;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto;
using BcChaCha20Poly1305 = Org.BouncyCastle.Crypto.Modes.ChaCha20Poly1305;
using Org.BouncyCastle.Crypto.Parameters;

namespace WinUIAppKit.EspHome;

/// <summary>
/// A Noise CipherState (Noise spec rev 34, section 5.1) for ChaChaPoly: ChaCha20-Poly1305 with one key and a 64-bit
/// message counter as the nonce (four zero bytes, then the counter little-endian). Each successful call advances the
/// counter. BouncyCastle rather than .NET's ChaCha20Poly1305, which needs Windows 10 build 20142 or later while the app
/// also supports 22H2 (19045). Not thread-safe: one user per direction.
/// </summary>
internal sealed class NoiseCipher : IDisposable
{
    public const int KeySize = 32;
    public const int TagSize = 16;

    readonly byte[] _key;
    ulong _nonce;

    public NoiseCipher(ReadOnlySpan<byte> key)
    {
        if (key.Length != KeySize)
        {
            throw new ArgumentException($"A ChaChaPoly key is {KeySize} bytes.", nameof(key));
        }

        _key = key.ToArray();
    }

    /// <summary>Encrypts with empty associated data; returns the ciphertext followed by the 16-byte tag.</summary>
    public byte[] Encrypt(ReadOnlySpan<byte> plaintext) => EncryptWithAd([], plaintext);

    /// <summary>Decrypts ciphertext-and-tag with empty associated data. Throws <see cref="CryptographicException"/> if it does not authenticate.</summary>
    public byte[] Decrypt(ReadOnlySpan<byte> ciphertext) => DecryptWithAd([], ciphertext);

    public byte[] EncryptWithAd(ReadOnlySpan<byte> associatedData, ReadOnlySpan<byte> plaintext)
    {
        var aead = Create(forEncryption: true, associatedData);
        var output = new byte[aead.GetOutputSize(plaintext.Length)];
        int written = aead.ProcessBytes(plaintext.ToArray(), 0, plaintext.Length, output, 0);
        aead.DoFinal(output, written);
        _nonce++;
        return output;
    }

    public byte[] DecryptWithAd(ReadOnlySpan<byte> associatedData, ReadOnlySpan<byte> ciphertext)
    {
        if (ciphertext.Length < TagSize)
        {
            throw new CryptographicException("Ciphertext is shorter than the authentication tag.");
        }

        var aead = Create(forEncryption: false, associatedData);
        var output = new byte[aead.GetOutputSize(ciphertext.Length)];
        try
        {
            int written = aead.ProcessBytes(ciphertext.ToArray(), 0, ciphertext.Length, output, 0);
            aead.DoFinal(output, written);
        }
        catch (InvalidCipherTextException ex)
        {
            // The counter is left unchanged on a failure, as the spec requires.
            throw new CryptographicException("The message did not authenticate.", ex);
        }

        _nonce++;
        return output;
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(_key);

    BcChaCha20Poly1305 Create(bool forEncryption, ReadOnlySpan<byte> associatedData)
    {
        // 2^64-1 is reserved (spec 5.1); refusing it also means the counter can never wrap and reuse a nonce.
        if (_nonce == ulong.MaxValue)
        {
            throw new CryptographicException("Noise nonce exhausted; the session must be re-established.");
        }

        var nonce = new byte[12];
        BinaryPrimitives.WriteUInt64LittleEndian(nonce.AsSpan(4), _nonce);
        var aead = new BcChaCha20Poly1305();
        aead.Init(forEncryption, new AeadParameters(new KeyParameter(_key), TagSize * 8, nonce, associatedData.ToArray()));
        return aead;
    }
}
