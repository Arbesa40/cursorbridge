package dev.cursorbridge.protocol

import java.math.BigInteger
import java.nio.charset.StandardCharsets
import java.security.GeneralSecurityException
import java.security.KeyFactory
import java.security.KeyPairGenerator
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.interfaces.ECPrivateKey
import java.security.interfaces.ECPublicKey
import java.security.spec.ECGenParameterSpec
import java.security.spec.ECParameterSpec
import java.security.spec.ECPoint
import java.security.spec.ECPrivateKeySpec
import java.security.spec.ECPublicKeySpec
import javax.crypto.Cipher
import javax.crypto.KeyAgreement
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

object Crypto {
    private val random = SecureRandom()

    fun randomBytes(n: Int): ByteArray = ByteArray(n).also { random.nextBytes(it) }

    fun utf8(s: String): ByteArray = s.toByteArray(StandardCharsets.UTF_8)

    fun sha256(vararg parts: ByteArray): ByteArray {
        val md = MessageDigest.getInstance("SHA-256")
        for (p in parts) md.update(p)
        return md.digest()
    }

    fun hmacSha256(key: ByteArray, vararg parts: ByteArray): ByteArray {
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(if (key.isEmpty()) ByteArray(32) else key, "HmacSHA256"))
        for (p in parts) mac.update(p)
        return mac.doFinal()
    }

    fun hkdf(ikm: ByteArray, salt: ByteArray, info: ByteArray, length: Int): ByteArray {
        require(length in 1..(255 * 32)) { "invalid HKDF length" }
        val prk = hmacSha256(if (salt.isEmpty()) ByteArray(32) else salt, ikm)
        val out = ByteArray(length)
        var t = ByteArray(0)
        var produced = 0
        var counter = 1
        while (produced < length) {
            t = hmacSha256(prk, t, info, byteArrayOf(counter.toByte()))
            val n = minOf(t.size, length - produced)
            System.arraycopy(t, 0, out, produced, n)
            produced += n
            counter++
        }
        return out
    }

    fun constantTimeEquals(a: ByteArray, b: ByteArray): Boolean = MessageDigest.isEqual(a, b)
}

// P256 key pair for the pairing key exchange
class P256KeyPair private constructor(
    private val privateKey: ECPrivateKey,
    val publicKey: ECPublicKey,
) {
    val encodedPublicKey: ByteArray by lazy { encodePoint(publicKey.w) }

    fun agree(peerEncodedPublicKey: ByteArray): ByteArray {
        val peer = decodePublicKey(peerEncodedPublicKey)
        try {
            val ka = KeyAgreement.getInstance("ECDH")
            ka.init(privateKey)
            ka.doPhase(peer, true)
            val secret = ka.generateSecret()
            return leftPad(secret, 32)
        } catch (e: GeneralSecurityException) {
            throw ProtocolException("ECDH failed", e)
        }
    }

    companion object {
        private val P = BigInteger("ffffffff00000001000000000000000000000000ffffffffffffffffffffffff", 16)
        private val A = P.subtract(BigInteger.valueOf(3))
        private val B = BigInteger("5ac635d8aa3a93e7b3ebbd55769886bc651d06b0cc53b0f63bce3c3e27d2604b", 16)

        val curveSpec: ECParameterSpec by lazy {
            val kpg = KeyPairGenerator.getInstance("EC")
            kpg.initialize(ECGenParameterSpec("secp256r1"))
            (kpg.generateKeyPair().public as ECPublicKey).params
        }

        fun generate(): P256KeyPair {
            val kpg = KeyPairGenerator.getInstance("EC")
            kpg.initialize(ECGenParameterSpec("secp256r1"))
            val kp = kpg.generateKeyPair()
            return P256KeyPair(kp.private as ECPrivateKey, kp.public as ECPublicKey)
        }

        fun fromRaw(privateScalar: ByteArray, encodedPublicKey: ByteArray): P256KeyPair {
            val kf = KeyFactory.getInstance("EC")
            val priv = kf.generatePrivate(ECPrivateKeySpec(BigInteger(1, privateScalar), curveSpec)) as ECPrivateKey
            return P256KeyPair(priv, decodePublicKey(encodedPublicKey))
        }

        fun privateScalarOf(pair: P256KeyPair): ByteArray = leftPad(pair.privateKey.s.toByteArray(), 32)

        fun decodePublicKey(encoded: ByteArray): ECPublicKey {
            if (encoded.size != Protocol.PUBLIC_KEY_LENGTH || encoded[0] != 0x04.toByte()) {
                throw ProtocolException("public key must be a 65-byte uncompressed point")
            }
            val x = BigInteger(1, encoded.copyOfRange(1, 33))
            val y = BigInteger(1, encoded.copyOfRange(33, 65))
            if (x >= P || y >= P) throw ProtocolException("public key coordinate out of range")
            val lhs = y.multiply(y).mod(P)
            val rhs = x.multiply(x).multiply(x).add(A.multiply(x)).add(B).mod(P)
            if (lhs != rhs) throw ProtocolException("public key is not on P-256")
            try {
                return KeyFactory.getInstance("EC").generatePublic(ECPublicKeySpec(ECPoint(x, y), curveSpec)) as ECPublicKey
            } catch (e: GeneralSecurityException) {
                throw ProtocolException("invalid public key", e)
            }
        }

        private fun encodePoint(p: ECPoint): ByteArray =
            byteArrayOf(0x04) + leftPad(p.affineX.toByteArray(), 32) + leftPad(p.affineY.toByteArray(), 32)

        internal fun leftPad(raw: ByteArray, size: Int): ByteArray {
            var start = 0
            while (start < raw.size - size && raw[start] == 0.toByte()) start++
            val trimmed = raw.copyOfRange(start, raw.size)
            require(trimmed.size <= size) { "integer too large" }
            return ByteArray(size - trimmed.size) + trimmed
        }
    }
}

// AES GCM with direction and counter nonces
class AeadCipher(key: ByteArray, private val directionLabel: Int) {
    private val keySpec = SecretKeySpec(key.copyOf(), "AES")
    private val cipher: Cipher = Cipher.getInstance("AES/GCM/NoPadding")

    init {
        require(key.size == 32) { "AES-256 key required" }
    }

    private fun nonce(counter: Long): ByteArray = WireWriter(12).u32(directionLabel).u64(counter).toByteArray()

    @Synchronized
    fun seal(counter: Long, aad: ByteArray, plaintext: ByteArray): ByteArray {
        cipher.init(Cipher.ENCRYPT_MODE, keySpec, GCMParameterSpec(128, nonce(counter)))
        cipher.updateAAD(aad)
        return cipher.doFinal(plaintext)
    }

    @Synchronized
    fun open(counter: Long, aad: ByteArray, data: ByteArray, offset: Int = 0, length: Int = data.size - offset): ByteArray {
        if (length < Protocol.AEAD_TAG_LENGTH) throw AuthenticationException("ciphertext shorter than tag")
        try {
            cipher.init(Cipher.DECRYPT_MODE, keySpec, GCMParameterSpec(128, nonce(counter)))
            cipher.updateAAD(aad)
            return cipher.doFinal(data, offset, length)
        } catch (e: GeneralSecurityException) {
            throw AuthenticationException("AEAD authentication failed", e)
        }
    }
}

// Per session traffic keys for each channel and direction
class SessionKeys(
    val controlHostToPhone: ByteArray,
    val controlPhoneToHost: ByteArray,
    val realtimeHostToPhone: ByteArray,
    val realtimePhoneToHost: ByteArray,
) {
    companion object {
        fun derive(psk: ByteArray, phoneNonce: ByteArray, hostNonce: ByteArray, deviceId: ByteArray, hostId: ByteArray): SessionKeys {
            val okm = Crypto.hkdf(
                ikm = psk,
                salt = phoneNonce + hostNonce,
                info = Crypto.utf8(Labels.SESSION) + deviceId + hostId,
                length = 128,
            )
            return SessionKeys(
                okm.copyOfRange(0, 32), okm.copyOfRange(32, 64),
                okm.copyOfRange(64, 96), okm.copyOfRange(96, 128),
            )
        }
    }
}

// Pure functions of the pairing protocol
object PairingMath {
    fun transcript(
        deviceId: ByteArray, hostId: ByteArray,
        phoneNonce: ByteArray, hostNonce: ByteArray,
        phonePublicKey: ByteArray, hostPublicKey: ByteArray,
    ): ByteArray = Crypto.sha256(
        Crypto.utf8(Labels.PAIR), deviceId, hostId, phoneNonce, hostNonce, phonePublicKey, hostPublicKey,
    )

    fun commitment(hostPublicKey: ByteArray): ByteArray = Crypto.sha256(Crypto.utf8(Labels.COMMIT), hostPublicKey)

    fun sas(transcript: ByteArray): String {
        val h = Crypto.sha256(Crypto.utf8(Labels.SAS), transcript)
        val v = WireReader(h).u32().toLong() and 0xFFFFFFFFL
        return String.format(java.util.Locale.ROOT, "%06d", v % 1_000_000L)
    }

    fun psk(sharedSecret: ByteArray, transcript: ByteArray): ByteArray =
        Crypto.hkdf(sharedSecret, transcript, Crypto.utf8(Labels.PSK), Protocol.PSK_LENGTH)

    fun phoneConfirmMac(psk: ByteArray, transcript: ByteArray): ByteArray =
        Crypto.hmacSha256(psk, Crypto.utf8(Labels.PHONE_CONFIRM), transcript)

    fun hostConfirmMac(psk: ByteArray, transcript: ByteArray): ByteArray =
        Crypto.hmacSha256(psk, Crypto.utf8(Labels.HOST_CONFIRM), transcript)
}
