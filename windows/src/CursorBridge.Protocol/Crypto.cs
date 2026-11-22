using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace CursorBridge.Protocol;

// Hashing and key derivation helpers
public static class CryptoUtil
{
    public static byte[] RandomBytes(int n) => RandomNumberGenerator.GetBytes(n);

    public static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    public static byte[] Concat(params byte[][] parts)
    {
        var total = 0;
        foreach (var p in parts) total += p.Length;
        var out_ = new byte[total];
        var pos = 0;
        foreach (var p in parts)
        {
            Buffer.BlockCopy(p, 0, out_, pos, p.Length);
            pos += p.Length;
        }
        return out_;
    }

    public static byte[] Sha256(params byte[][] parts) => SHA256.HashData(Concat(parts));

    public static byte[] HmacSha256(byte[] key, params byte[][] parts) => HMACSHA256.HashData(key, Concat(parts));

    public static byte[] Hkdf(byte[] ikm, byte[] salt, byte[] info, int length) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, length, salt.Length == 0 ? new byte[32] : salt, info);

    public static bool FixedTimeEquals(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) => CryptographicOperations.FixedTimeEquals(a, b);
}

// P256 key pair for the pairing key exchange
public sealed class P256KeyPair : IDisposable
{
    private static readonly BigInteger P = BigInteger.Parse("0ffffffff00000001000000000000000000000000ffffffffffffffffffffffff", NumberStyles.HexNumber);
    private static readonly BigInteger B = BigInteger.Parse("05ac635d8aa3a93e7b3ebbd55769886bc651d06b0cc53b0f63bce3c3e27d2604b", NumberStyles.HexNumber);

    private readonly ECDiffieHellman _ecdh;

    public byte[] EncodedPublicKey { get; }

    private P256KeyPair(ECDiffieHellman ecdh)
    {
        _ecdh = ecdh;
        var q = ecdh.ExportParameters(false).Q;
        EncodedPublicKey = CryptoUtil.Concat(new byte[] { 0x04 }, LeftPad(q.X!), LeftPad(q.Y!));
    }

    public static P256KeyPair Generate() => new(ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256));

    public static P256KeyPair FromRaw(byte[] privateScalar, byte[] encodedPublicKey)
    {
        ValidatePoint(encodedPublicKey);
        var parameters = new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = privateScalar,
            Q = new ECPoint { X = encodedPublicKey[1..33], Y = encodedPublicKey[33..65] },
        };
        return new P256KeyPair(ECDiffieHellman.Create(parameters));
    }

    public byte[] Agree(byte[] peerEncodedPublicKey)
    {
        ValidatePoint(peerEncodedPublicKey);
        try
        {
            using var peer = ECDiffieHellman.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = peerEncodedPublicKey[1..33], Y = peerEncodedPublicKey[33..65] },
            });
            return LeftPad(_ecdh.DeriveRawSecretAgreement(peer.PublicKey));
        }
        catch (CryptographicException e)
        {
            throw new ProtocolException("ECDH failed", e);
        }
    }

    public static void ValidatePoint(byte[] encoded)
    {
        if (encoded.Length != ProtocolConstants.PublicKeyLength || encoded[0] != 0x04)
            throw new ProtocolException("public key must be a 65-byte uncompressed point");
        var x = new BigInteger(encoded.AsSpan(1, 32), isUnsigned: true, isBigEndian: true);
        var y = new BigInteger(encoded.AsSpan(33, 32), isUnsigned: true, isBigEndian: true);
        if (x >= P || y >= P) throw new ProtocolException("public key coordinate out of range");
        var lhs = BigInteger.ModPow(y, 2, P);
        var rhs = ((BigInteger.ModPow(x, 3, P) - 3 * x + B) % P + P) % P;
        if (lhs != rhs) throw new ProtocolException("public key is not on P-256");
    }

    private static byte[] LeftPad(byte[] v)
    {
        if (v.Length == 32) return v;
        if (v.Length > 32) throw new ProtocolException("coordinate too large");
        var o = new byte[32];
        Buffer.BlockCopy(v, 0, o, 32 - v.Length, v.Length);
        return o;
    }

    public void Dispose() => _ecdh.Dispose();
}

// AES GCM with direction and counter nonces
public sealed class AeadCipher : IDisposable
{
    private readonly AesGcm _aes;
    private readonly int _directionLabel;
    private readonly object _lock = new();

    public AeadCipher(byte[] key, int directionLabel)
    {
        if (key.Length != 32) throw new ArgumentException("AES-256 key required", nameof(key));
        _aes = new AesGcm(key, ProtocolConstants.AeadTagLength);
        _directionLabel = directionLabel;
    }

    private void Nonce(long counter, Span<byte> nonce)
    {
        BinaryPrimitives.WriteInt32BigEndian(nonce, _directionLabel);
        BinaryPrimitives.WriteInt64BigEndian(nonce[4..], counter);
    }

    public byte[] Seal(long counter, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> plaintext)
    {
        var output = new byte[plaintext.Length + ProtocolConstants.AeadTagLength];
        Span<byte> nonce = stackalloc byte[12];
        Nonce(counter, nonce);
        lock (_lock)
        {
            _aes.Encrypt(nonce, plaintext, output.AsSpan(0, plaintext.Length), output.AsSpan(plaintext.Length), aad);
        }
        return output;
    }

    public byte[] Open(long counter, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> data)
    {
        if (data.Length < ProtocolConstants.AeadTagLength) throw new AuthenticationException("ciphertext shorter than tag");
        var ptLen = data.Length - ProtocolConstants.AeadTagLength;
        var plaintext = new byte[ptLen];
        Span<byte> nonce = stackalloc byte[12];
        Nonce(counter, nonce);
        try
        {
            lock (_lock)
            {
                _aes.Decrypt(nonce, data[..ptLen], data[ptLen..], plaintext, aad);
            }
        }
        catch (CryptographicException e)
        {
            throw new AuthenticationException("AEAD authentication failed", e);
        }
        return plaintext;
    }

    public void Dispose() => _aes.Dispose();
}

// Per session traffic keys for each channel and direction
public sealed record SessionKeys(byte[] ControlHostToPhone, byte[] ControlPhoneToHost, byte[] RealtimeHostToPhone, byte[] RealtimePhoneToHost)
{
    public static SessionKeys Derive(byte[] psk, byte[] phoneNonce, byte[] hostNonce, byte[] deviceId, byte[] hostId)
    {
        var okm = CryptoUtil.Hkdf(psk, CryptoUtil.Concat(phoneNonce, hostNonce),
            CryptoUtil.Concat(CryptoUtil.Utf8(Labels.Session), deviceId, hostId), 128);
        return new SessionKeys(okm[0..32], okm[32..64], okm[64..96], okm[96..128]);
    }
}

// Pure functions of the pairing protocol
public static class PairingMath
{
    public static byte[] Transcript(byte[] deviceId, byte[] hostId, byte[] phoneNonce, byte[] hostNonce, byte[] phonePublicKey, byte[] hostPublicKey) =>
        CryptoUtil.Sha256(CryptoUtil.Utf8(Labels.Pair), deviceId, hostId, phoneNonce, hostNonce, phonePublicKey, hostPublicKey);

    public static byte[] Commitment(byte[] hostPublicKey) => CryptoUtil.Sha256(CryptoUtil.Utf8(Labels.Commit), hostPublicKey);

    public static string Sas(byte[] transcript)
    {
        var h = CryptoUtil.Sha256(CryptoUtil.Utf8(Labels.Sas), transcript);
        var v = BinaryPrimitives.ReadUInt32BigEndian(h);
        return (v % 1_000_000u).ToString("D6", CultureInfo.InvariantCulture);
    }

    public static byte[] Psk(byte[] sharedSecret, byte[] transcript) =>
        CryptoUtil.Hkdf(sharedSecret, transcript, CryptoUtil.Utf8(Labels.Psk), ProtocolConstants.PskLength);

    public static byte[] PhoneConfirmMac(byte[] psk, byte[] transcript) =>
        CryptoUtil.HmacSha256(psk, CryptoUtil.Utf8(Labels.PhoneConfirm), transcript);

    public static byte[] HostConfirmMac(byte[] psk, byte[] transcript) =>
        CryptoUtil.HmacSha256(psk, CryptoUtil.Utf8(Labels.HostConfirm), transcript);
}
