package dev.cursorbridge.protocol

import java.math.BigInteger

// Textbook P256 math used only to derive fixed test keys
object P256Reference {
    private val p = BigInteger("ffffffff00000001000000000000000000000000ffffffffffffffffffffffff", 16)
    private val a = p.subtract(BigInteger.valueOf(3))
    private val gx = BigInteger("6b17d1f2e12c4247f8bce6e563a440f277037d812deb33a0f4a13945d898c296", 16)
    private val gy = BigInteger("4fe342e2fe1a7f9b8ee7eb4a7c0f9e162bce33576b315ececbb6406837bf51f5", 16)

    private class Pt(val x: BigInteger, val y: BigInteger)

    private fun add(P: Pt?, Q: Pt?): Pt? {
        if (P == null) return Q
        if (Q == null) return P
        val lambda = if (P.x == Q.x) {
            if (P.y != Q.y || P.y.signum() == 0) return null
            P.x.pow(2).multiply(BigInteger.valueOf(3)).add(a).multiply(P.y.shiftLeft(1).modInverse(p)).mod(p)
        } else {
            Q.y.subtract(P.y).multiply(Q.x.subtract(P.x).modInverse(p)).mod(p)
        }
        val x = lambda.pow(2).subtract(P.x).subtract(Q.x).mod(p)
        val y = lambda.multiply(P.x.subtract(x)).subtract(P.y).mod(p)
        return Pt(x, y)
    }

    fun publicKeyFor(privateScalarHex: String): ByteArray {
        val d = BigInteger(privateScalarHex, 16)
        var result: Pt? = null
        var addend: Pt? = Pt(gx, gy)
        for (i in 0 until d.bitLength()) {
            if (d.testBit(i)) result = add(result, addend)
            addend = add(addend, addend)
        }
        val r = result ?: error("point at infinity")
        return byteArrayOf(0x04) + P256KeyPair.leftPad(r.x.toByteArray(), 32) + P256KeyPair.leftPad(r.y.toByteArray(), 32)
    }
}
