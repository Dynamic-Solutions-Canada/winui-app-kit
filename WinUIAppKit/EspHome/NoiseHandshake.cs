// Adapted from windows-bt-proxy-for-ha (https://github.com/rubenwe/windows-bt-proxy-for-ha, MIT licence in
// WinUIAppKit/EspHome/LICENSE-windows-bt-proxy-for-ha.txt,
// Copyright (c) 2026 Ruben W.), Crypto/SymmetricState.cs and Crypto/NoiseHandshake.cs: X25519 ported from .NET 11's
// X25519DiffieHellman to BouncyCastle's, since .NET 10 has none.
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace WinUIAppKit.EspHome;

/// <summary>
/// Noise SymmetricState (spec rev 34, section 5.2) for <c>Noise_NNpsk0_25519_ChaChaPoly_SHA256</c>: chaining key,
/// handshake hash and the handshake cipher.
/// </summary>
internal sealed class NoiseSymmetricState : IDisposable
{
    public const string ProtocolName = "Noise_NNpsk0_25519_ChaChaPoly_SHA256";
    const int HashLen = 32;

    readonly byte[] _ck = new byte[HashLen];
    readonly byte[] _h = new byte[HashLen];
    NoiseCipher? _k;

    public NoiseSymmetricState(ReadOnlySpan<byte> prologue)
    {
        // The 36-byte name is longer than HASHLEN, so h = HASH(name); ck = h; no key yet.
        SHA256.HashData(Encoding.ASCII.GetBytes(ProtocolName), _h);
        _h.CopyTo(_ck, 0);
        MixHash(prologue);
    }

    /// <summary>h = HASH(h || data).</summary>
    public void MixHash(ReadOnlySpan<byte> data)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(_h);
        hash.AppendData(data);
        hash.GetHashAndReset(_h);
    }

    /// <summary>ck, k = HKDF(ck, ikm, 2).</summary>
    public void MixKey(ReadOnlySpan<byte> inputKeyMaterial)
    {
        Span<byte> output = stackalloc byte[2 * HashLen];
        try
        {
            Hkdf(inputKeyMaterial, output);
            output[..HashLen].CopyTo(_ck);
            InitializeKey(output[HashLen..]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(output);
        }
    }

    /// <summary>ck, tempH, k = HKDF(ck, ikm, 3); MixHash(tempH). Used for the psk token.</summary>
    public void MixKeyAndHash(ReadOnlySpan<byte> inputKeyMaterial)
    {
        Span<byte> output = stackalloc byte[3 * HashLen];
        try
        {
            Hkdf(inputKeyMaterial, output);
            output[..HashLen].CopyTo(_ck);
            MixHash(output.Slice(HashLen, HashLen));
            InitializeKey(output[(2 * HashLen)..]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(output);
        }
    }

    /// <summary>Encrypts with ad = h once a key is set (plaintext passes through otherwise), then mixes the result into h.</summary>
    public byte[] EncryptAndHash(ReadOnlySpan<byte> plaintext)
    {
        var ciphertext = _k is null ? plaintext.ToArray() : _k.EncryptWithAd(_h, plaintext);
        MixHash(ciphertext);
        return ciphertext;
    }

    /// <summary>The inverse of <see cref="EncryptAndHash"/>; throws <see cref="CryptographicException"/> if the tag does not verify.</summary>
    public byte[] DecryptAndHash(ReadOnlySpan<byte> ciphertext)
    {
        var plaintext = _k is null ? ciphertext.ToArray() : _k.DecryptWithAd(_h, ciphertext);
        MixHash(ciphertext);
        return plaintext;
    }

    /// <summary>The two transport ciphers: (initiator to responder, responder to initiator).</summary>
    public (NoiseCipher InitiatorToResponder, NoiseCipher ResponderToInitiator) Split()
    {
        Span<byte> output = stackalloc byte[2 * HashLen];
        try
        {
            Hkdf([], output);
            return (new NoiseCipher(output[..HashLen]), new NoiseCipher(output[HashLen..]));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(output);
        }
    }

    public void Dispose()
    {
        _k?.Dispose();
        _k = null;
        CryptographicOperations.ZeroMemory(_ck);
        CryptographicOperations.ZeroMemory(_h);
    }

    void InitializeKey(ReadOnlySpan<byte> key)
    {
        _k?.Dispose();
        _k = new NoiseCipher(key);
    }

    /// <summary>
    /// The spec's HKDF (section 4.3), written out with HMAC-SHA256: temp = HMAC(ck, ikm), then output block i =
    /// HMAC(temp, block i-1 || i). Not .NET's <see cref="HKDF"/>, which on Linux (OpenSSL) refuses the empty input
    /// key material that Split uses, and the harness runs there.
    /// </summary>
    void Hkdf(ReadOnlySpan<byte> inputKeyMaterial, Span<byte> output)
    {
        Span<byte> temp = stackalloc byte[HashLen];
        Span<byte> block = stackalloc byte[HashLen];
        try
        {
            HMACSHA256.HashData(_ck, inputKeyMaterial, temp);
            int blocks = output.Length / HashLen;
            for (int i = 1; i <= blocks; i++)
            {
                byte[] input = i == 1 ? [(byte)i] : [.. block, (byte)i];
                HMACSHA256.HashData(temp, input, block);
                block.CopyTo(output.Slice((i - 1) * HashLen, HashLen));
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(temp);
            CryptographicOperations.ZeroMemory(block);
        }
    }
}

/// <summary>
/// The <c>Noise_NNpsk0_25519_ChaChaPoly_SHA256</c> handshake ESPHome's native API uses: <c>-&gt; psk, e</c> then
/// <c>&lt;- e, ee</c>, with empty payloads. In a PSK handshake the <c>e</c> token also mixes the public key into the
/// key (spec 9.2), so both messages are a 32-byte ephemeral key and a 16-byte tag. One instance runs one handshake,
/// as either side (the initiator side exists for the tests).
/// </summary>
internal sealed class NoiseHandshake : IDisposable
{
    public const int PskSize = 32;
    public const int KeySize = 32;
    public const int MessageSize = KeySize + NoiseCipher.TagSize;

    readonly NoiseSymmetricState _symmetric;
    readonly byte[] _psk;
    readonly X25519PrivateKeyParameters _ephemeral = new(new SecureRandom());
    byte[]? _remoteEphemeral;

    /// <param name="psk">The 32-byte pre-shared key (the encryption key the user pastes into Home Assistant).</param>
    /// <param name="prologue">"NoiseAPIInit", the client hello's length (2 bytes, big-endian) and its bytes.</param>
    public NoiseHandshake(ReadOnlySpan<byte> psk, ReadOnlySpan<byte> prologue)
    {
        if (psk.Length != PskSize)
        {
            throw new ArgumentException($"The Noise pre-shared key is {PskSize} bytes.", nameof(psk));
        }

        _psk = psk.ToArray();
        _symmetric = new NoiseSymmetricState(prologue);
    }

    /// <summary>Message A, initiator side: psk, e, then an empty encrypted payload.</summary>
    public byte[] WriteMessageA()
    {
        _symmetric.MixKeyAndHash(_psk);
        var e = WriteEphemeral();
        return [.. e, .. _symmetric.EncryptAndHash([])];
    }

    /// <summary>Message A, responder side. Throws <see cref="CryptographicException"/> when it does not authenticate (a wrong key).</summary>
    public void ReadMessageA(ReadOnlySpan<byte> message)
    {
        CheckLength(message);
        _symmetric.MixKeyAndHash(_psk);
        ReadEphemeral(message[..KeySize]);
        _symmetric.DecryptAndHash(message[KeySize..]);   // any payload is accepted, but it must authenticate
    }

    /// <summary>Message B, responder side: e, ee, then an empty encrypted payload.</summary>
    public byte[] WriteMessageB()
    {
        var e = WriteEphemeral();
        MixEphemeralEphemeral();
        return [.. e, .. _symmetric.EncryptAndHash([])];
    }

    /// <summary>Message B, initiator side.</summary>
    public void ReadMessageB(ReadOnlySpan<byte> message)
    {
        CheckLength(message);
        ReadEphemeral(message[..KeySize]);
        MixEphemeralEphemeral();
        _symmetric.DecryptAndHash(message[KeySize..]);
    }

    /// <summary>The transport ciphers once both messages are done: (initiator to responder, responder to initiator).</summary>
    public (NoiseCipher InitiatorToResponder, NoiseCipher ResponderToInitiator) Split() => _symmetric.Split();

    public void Dispose()
    {
        _symmetric.Dispose();
        CryptographicOperations.ZeroMemory(_psk);
    }

    byte[] WriteEphemeral()
    {
        var publicKey = _ephemeral.GeneratePublicKey().GetEncoded();
        _symmetric.MixHash(publicKey);
        _symmetric.MixKey(publicKey);
        return publicKey;
    }

    void ReadEphemeral(ReadOnlySpan<byte> publicKey)
    {
        _remoteEphemeral = publicKey.ToArray();
        _symmetric.MixHash(publicKey);
        _symmetric.MixKey(publicKey);
    }

    void MixEphemeralEphemeral()
    {
        var shared = new byte[KeySize];
        try
        {
            var remote = new X25519PublicKeyParameters(_remoteEphemeral ?? throw new InvalidOperationException("No remote ephemeral key."), 0);
            _ephemeral.GenerateSecret(remote, shared, 0);
            _symmetric.MixKey(shared);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
        }
    }

    static void CheckLength(ReadOnlySpan<byte> message)
    {
        if (message.Length < MessageSize)
        {
            throw new InvalidDataException($"Noise handshake message is {message.Length} bytes; at least {MessageSize} expected.");
        }
    }
}
