package com.example.secondscreen

import android.graphics.Bitmap
import android.graphics.BitmapFactory
import java.io.BufferedInputStream
import java.io.DataInputStream
import java.io.OutputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.util.Locale
import java.util.concurrent.Executors
import java.util.concurrent.RejectedExecutionException
import kotlin.concurrent.thread

/**
 * Talks to SecondScreenHost over TCP.
 *
 * Protocol:
 *  - host -> client: "SSDK", int32 width, int32 height (big-endian)
 *  - host -> client: repeated [int32 length][JPEG bytes]
 *  - client -> host: text lines "nx ny down|move|up\n" (normalized 0..1)
 */
class FrameClient(
    private val host: String,
    private val port: Int,
    private val onFrame: (Bitmap) -> Unit,
    /** connected, message */
    private val onStatus: (Boolean, String) -> Unit,
) {
    @Volatile private var running = false
    @Volatile private var socket: Socket? = null
    @Volatile private var out: OutputStream? = null

    // Touch events are sent from a single thread so they keep their order.
    private val sender = Executors.newSingleThreadExecutor()

    fun start() {
        running = true
        thread(isDaemon = true, name = "frame-reader") { readLoop() }
    }

    fun stop() {
        running = false
        try { socket?.close() } catch (_: Exception) { }
        sender.shutdown()
    }

    fun sendTouch(nx: Float, ny: Float, action: String) {
        val o = out ?: return
        val line = String.format(Locale.US, "%.5f %.5f %s\n", nx, ny, action)
        try {
            sender.execute {
                try {
                    o.write(line.toByteArray(Charsets.US_ASCII))
                    o.flush()
                } catch (_: Exception) {
                    // Connection is gone; the read loop reports it.
                }
            }
        } catch (_: RejectedExecutionException) {
            // stop() was called between the touch and here.
        }
    }

    private fun readLoop() {
        try {
            val s = Socket()
            socket = s                      // before connect(), so stop() can cancel it
            if (!running) return
            s.tcpNoDelay = true
            s.connect(InetSocketAddress(host, port), 5000)
            out = s.getOutputStream()

            val input = DataInputStream(BufferedInputStream(s.getInputStream(), 1 shl 16))

            val magic = ByteArray(4)
            input.readFully(magic)
            require(String(magic, Charsets.US_ASCII) == "SSDK") { "Not a SecondScreen host" }

            val w = input.readInt()
            val h = input.readInt()
            onStatus(true, "Connected: ${w}x${h}")

            while (running) {
                val len = input.readInt()
                require(len in 1..16_000_000) { "Bad frame size $len" }
                val buf = ByteArray(len)
                input.readFully(buf)
                BitmapFactory.decodeByteArray(buf, 0, len)?.let(onFrame)
            }
        } catch (e: Exception) {
            if (running) onStatus(false, "Disconnected: ${e.message ?: e.javaClass.simpleName}")
        } finally {
            out = null
            try { socket?.close() } catch (_: Exception) { }
            running = false
            sender.shutdown()
        }
    }
}
