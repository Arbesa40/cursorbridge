package dev.cursorbridge.protocol

import java.io.Closeable
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.InetSocketAddress
import java.net.Socket

// Connected byte stream to the host over TCP or Bluetooth
interface Link : Closeable {
    val input: InputStream
    val output: OutputStream
    val realtimeAddress: InetSocketAddress?
    val description: String

    fun setReadTimeout(millis: Int) {}
}

fun interface LinkFactory {
    @Throws(IOException::class)
    fun open(): Link
}

class TcpLinkFactory(private val endpoint: HostEndpoint) : LinkFactory {
    override fun open(): Link {
        val s = Socket()
        try {
            s.tcpNoDelay = true
            s.keepAlive = true
            runCatching { s.trafficClass = 0x10 }
            s.connect(InetSocketAddress(endpoint.address, endpoint.controlPort), Protocol.CONNECT_TIMEOUT_MS)
        } catch (e: IOException) {
            runCatching { s.close() }
            throw e
        }
        val socketIn = s.getInputStream()
        val socketOut = s.getOutputStream()
        return object : Link {
            override val input: InputStream = socketIn
            override val output: OutputStream = socketOut
            override val realtimeAddress: InetSocketAddress? = InetSocketAddress(endpoint.address, endpoint.realtimePort)
            override val description: String = endpoint.toString()
            override fun setReadTimeout(millis: Int) {
                s.soTimeout = millis
            }

            override fun close() {
                s.close()
            }
        }
    }
}
