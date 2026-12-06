// The handshake and frame layout follow ESPHome's api_frame_helper_noise.cpp and aioesphomeapi's _frame_helper/noise.py;
// the structure is adapted from windows-bt-proxy-for-ha (https://github.com/rubenwe/windows-bt-proxy-for-ha, MIT licence in
// WinUIAppKit/EspHome/LICENSE-windows-bt-proxy-for-ha.txt,
// Copyright (c) 2026 Ruben W.), Api/Framing/NoiseServerHandshake.cs and NoiseFrameCodec.cs.
using System.Security.Cryptography;
using System.Text;

namespace WinUIAppKit.EspHome;

/// <summary>The client's Noise handshake did not authenticate: it is using a different encryption key.</summary>
internal sealed class NoiseAuthenticationException(string message, Exception inner) : Exception(message, inner);

/// <summary>The client spoke plaintext; it was told the device needs encryption.</summary>
internal sealed class PlaintextRefusedException() : Exception("The client used the plaintext protocol; this device requires encryption.");

/// <summary>
/// The encrypted transport for one connection. Outer frame: <c>0x01</c>, a 16-bit big-endian length, the payload.
/// After the handshake each payload decrypts to the message id (2 bytes), its length (2 bytes) and the protobuf.
/// <see cref="ReadAsync"/> has a single reader and <see cref="WriteAsync"/> a single writer (the connection's send
/// loop), so the nonces in each direction stay in order without locking. Any failure means the connection is dead.
/// </summary>
internal sealed class NoiseTransport : IDisposable
{
    const byte Indicator = 0x01;
    const byte ChosenProtocol = 0x01;   // Noise_NNpsk0_25519_ChaChaPoly_SHA256
    const byte HandshakeOk = 0x00, HandshakeReject = 0x01;
    const int InnerHeaderSize = 4;
    const int MaxFrameLength = ushort.MaxValue;

    /// <summary>The largest frame accepted before the handshake completes, as in ESPHome.</summary>
    const int MaxHandshakeFrameLength = 128;

    /// <summary>
    /// The exact text Home Assistant recognises as a wrong encryption key: it then asks the user for the key instead of
    /// reporting a generic connection error.
    /// </summary>
    public const string WrongKeyReason = "Handshake MAC failure";

    /// <summary>The frame sent to a plaintext client: aioesphomeapi reports it as "requires encryption".</summary>
    static readonly byte[] RequiresEncryptionFrame = [Indicator, 0x00, 0x00];

    readonly Stream _stream;
    readonly NoiseCipher _send, _receive;

    NoiseTransport(Stream stream, NoiseCipher send, NoiseCipher receive)
    {
        _stream = stream;
        _send = send;
        _receive = receive;
    }

    /// <summary>
    /// Runs the server side of the connection setup:
    /// <list type="number">
    /// <item>client hello frame (normally empty) → server hello <c>0x01</c>, name, <c>\0</c>, device id, <c>\0</c>;</item>
    /// <item>handshake frame <c>0x00</c> + message A → <c>0x00</c> + message B, or the reject frame <c>0x01</c> + a reason.</item>
    /// </list>
    /// Throws <see cref="PlaintextRefusedException"/>, <see cref="NoiseAuthenticationException"/> (wrong key),
    /// <see cref="InvalidDataException"/> or an I/O exception; the caller closes the connection on any of them and
    /// bounds the whole exchange with a timeout.
    /// </summary>
    public static async Task<NoiseTransport> AcceptAsync(Stream stream, ReadOnlyMemory<byte> psk, EspHomeIdentity identity, CancellationToken ct)
    {
        // 1. The first byte picks the protocol. A plaintext client gets the frame that makes it report "requires encryption".
        var first = await ReadByteAsync(stream, ct) ?? throw new EndOfStreamException("The client closed before its hello.");
        if (first == 0x00)
        {
            await stream.WriteAsync(RequiresEncryptionFrame, ct);
            await stream.FlushAsync(ct);
            throw new PlaintextRefusedException();
        }

        if (first != Indicator)
        {
            throw new InvalidDataException($"First byte 0x{first:X2} is neither the plaintext (0x00) nor the Noise (0x01) preamble.");
        }

        // 2. Client hello → server hello. The hello's bytes are part of the prologue both sides hash.
        var clientHello = await ReadHandshakeBodyAsync(stream, ct);
        await WriteFrameAsync(stream, ServerHello(identity), ct);

        // 3. Message A → message B.
        var indicator = await ReadByteAsync(stream, ct) ?? throw new EndOfStreamException("The client closed before its handshake.");
        if (indicator != Indicator)
        {
            throw new InvalidDataException($"Expected the Noise preamble 0x01, got 0x{indicator:X2}.");
        }

        var frame = await ReadHandshakeBodyAsync(stream, ct);
        if (frame.Length == 0 || frame[0] != HandshakeOk)
        {
            await RejectAsync(stream, "Bad handshake error byte", ct);
            throw new InvalidDataException("The Noise handshake frame does not start with 0x00.");
        }

        using var handshake = new NoiseHandshake(psk.Span, Prologue(clientHello));
        try
        {
            handshake.ReadMessageA(frame.AsSpan(1));
        }
        catch (CryptographicException ex)
        {
            await RejectAsync(stream, WrongKeyReason, ct);
            throw new NoiseAuthenticationException("The client's handshake did not authenticate (a different encryption key).", ex);
        }
        catch (InvalidDataException)
        {
            await RejectAsync(stream, "Handshake error", ct);
            throw;
        }

        byte[] messageB;
        try
        {
            messageB = handshake.WriteMessageB();
        }
        catch (InvalidOperationException ex)
        {
            // BouncyCastle refuses an all-zero shared secret (a low-order public key): a broken or hostile client.
            await RejectAsync(stream, "Handshake error", ct);
            throw new InvalidDataException("The client's ephemeral key is not usable.", ex);
        }

        var (clientToServer, serverToClient) = handshake.Split();
        await WriteFrameAsync(stream, [HandshakeOk, .. messageB], ct);
        return new NoiseTransport(stream, send: serverToClient, receive: clientToServer);
    }

    /// <summary>Reads and decrypts one message; null when the client closed cleanly between messages.</summary>
    public async Task<(int Id, byte[] Payload)?> ReadAsync(CancellationToken ct)
    {
        var indicator = await ReadByteAsync(_stream, ct);
        if (indicator == null)
        {
            return null;
        }

        if (indicator != Indicator)
        {
            throw new InvalidDataException($"Expected the Noise preamble 0x01, got 0x{indicator:X2}.");
        }

        var plaintext = _receive.Decrypt(await ReadBodyAsync(_stream, ct));
        if (plaintext.Length < InnerHeaderSize)
        {
            throw new InvalidDataException("A decrypted message is shorter than its header.");
        }

        int id = (plaintext[0] << 8) | plaintext[1];
        int length = (plaintext[2] << 8) | plaintext[3];
        if (length > plaintext.Length - InnerHeaderSize)
        {
            throw new InvalidDataException($"Message {id} declares {length} bytes but carries {plaintext.Length - InnerHeaderSize}.");
        }

        return (id, plaintext.AsSpan(InnerHeaderSize, length).ToArray());
    }

    /// <summary>Encrypts and sends one message.</summary>
    public async Task WriteAsync(ApiMessage message, CancellationToken ct)
    {
        int size = message.Payload.Length;
        if (InnerHeaderSize + size + NoiseCipher.TagSize > MaxFrameLength)
        {
            throw new ArgumentException($"Message {message.Id} of {size} bytes does not fit one Noise frame.", nameof(message));
        }

        byte[] plaintext = [(byte)(message.Id >> 8), (byte)message.Id, (byte)(size >> 8), (byte)size, .. message.Payload];
        await WriteFrameAsync(_stream, _send.Encrypt(plaintext), ct);
    }

    public void Dispose()
    {
        _send.Dispose();
        _receive.Dispose();
    }

    /// <summary>"NoiseAPIInit", then the client hello's length (2 bytes, big-endian) and bytes, as ESPHome builds it.</summary>
    static byte[] Prologue(byte[] clientHello) =>
        [.. "NoiseAPIInit"u8, (byte)(clientHello.Length >> 8), (byte)clientHello.Length, .. clientHello];

    static byte[] ServerHello(EspHomeIdentity identity) =>
        [ChosenProtocol, .. Encoding.UTF8.GetBytes(identity.Name), 0x00, .. Encoding.ASCII.GetBytes(identity.MacHex), 0x00];

    /// <summary>A handshake-phase frame body; a longer one than ESPHome accepts gets its reject and is never read.</summary>
    static async Task<byte[]> ReadHandshakeBodyAsync(Stream stream, CancellationToken ct)
    {
        int length = await ReadLengthAsync(stream, ct);
        if (length > MaxHandshakeFrameLength)
        {
            await RejectAsync(stream, "Bad handshake packet len", ct);
            throw new InvalidDataException($"A handshake frame of {length} bytes is over the {MaxHandshakeFrameLength} byte limit.");
        }

        var body = new byte[length];
        await stream.ReadExactlyAsync(body, ct);
        return body;
    }

    static async Task<byte[]> ReadBodyAsync(Stream stream, CancellationToken ct)
    {
        var body = new byte[await ReadLengthAsync(stream, ct)];
        await stream.ReadExactlyAsync(body, ct);
        return body;
    }

    static async Task<int> ReadLengthAsync(Stream stream, CancellationToken ct)
    {
        var length = new byte[2];
        await stream.ReadExactlyAsync(length, ct);
        return (length[0] << 8) | length[1];
    }

    /// <summary>One byte, or null at a clean end of stream.</summary>
    static async Task<byte?> ReadByteAsync(Stream stream, CancellationToken ct)
    {
        var one = new byte[1];
        return await stream.ReadAsync(one, ct) == 0 ? null : one[0];
    }

    static async Task WriteFrameAsync(Stream stream, byte[] payload, CancellationToken ct)
    {
        byte[] frame = [Indicator, (byte)(payload.Length >> 8), (byte)payload.Length, .. payload];
        await stream.WriteAsync(frame, ct);
        await stream.FlushAsync(ct);
    }

    /// <summary>Best effort: if the client has already gone, the exception the caller throws next is what matters.</summary>
    static async Task RejectAsync(Stream stream, string reason, CancellationToken ct)
    {
        try
        {
            await WriteFrameAsync(stream, [HandshakeReject, .. Encoding.ASCII.GetBytes(reason)], ct);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
    }
}
