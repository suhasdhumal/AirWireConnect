package io.github.suhasdhumal.awc.protocol

import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.nio.ByteBuffer

/** Message types of AWC protocol version 2. Mirrors windows/Awc.Protocol/Wire.cs. */
object Msg {
    const val HELLO = 0x01
    const val SERVER_HELLO = 0x02
    const val AUTH = 0x03
    const val PAIR_ROUND1 = 0x10
    const val PAIR_ROUND2 = 0x11
    const val PAIR_CONFIRM = 0x12
    const val RESULT = 0x20
    const val VIDEO_CONFIG = 0x30
    const val VIDEO_FRAME = 0x31
    const val POINTER = 0x40
    const val CLIENT_SCREEN = 0x41
    const val PING = 0x50
    const val PONG = 0x51
    const val BYE = 0x5F
}

object Wire {
    const val PROTOCOL_VERSION = 2
    const val DEFAULT_PORT = 7878
    const val DISCOVERY_PORT = 7879
    /** UDP on the tablet: computers looking for tablets. */
    const val TABLET_PORT = 7880
    const val MAX_CONTROL = 64 * 1024
    const val MAX_VIDEO = 16 * 1024 * 1024

    class Frame(val type: Int, val payload: ByteArray)

    fun write(out: OutputStream, type: Int, payload: ByteArray, offset: Int = 0, length: Int = payload.size) {
        val header = ByteBuffer.allocate(5).put(type.toByte()).putInt(length).array()
        out.write(header)
        out.write(payload, offset, length)
        out.flush()
    }

    fun write(out: OutputStream, type: Int, msg: KvMessage) = write(out, type, msg.toBytes())

    /** Reads one frame, or returns null at a clean end of stream. */
    fun read(input: DataInputStream): Frame? {
        val type = input.read()
        if (type < 0) return null
        val len = input.readInt()
        val max = if (type == Msg.VIDEO_FRAME) MAX_VIDEO else MAX_CONTROL
        if (len < 0 || len > max) throw IOException("Message $type too long ($len bytes)")
        val payload = ByteArray(len)
        input.readFully(payload)
        return Frame(type, payload)
    }

    fun expect(input: DataInputStream, vararg types: Int): Frame {
        val f = read(input) ?: throw EOFException("Connection closed")
        if (f.type == Msg.RESULT && Msg.RESULT !in types) {
            val m = KvMessage.parse(f.payload)
            throw AwcException(m.str("error") ?: "ERROR", m.str("message") ?: "The computer refused the connection.")
        }
        if (f.type !in types) throw IOException("Unexpected message ${f.type}")
        return f
    }

    fun pointer(action: Int, x: Float, y: Float): ByteArray =
        ByteBuffer.allocate(9).put(action.toByte()).putFloat(x).putFloat(y).array()
}

/** Error reported by the computer, or found by the tablet, with a code the UI can act on. */
class AwcException(val code: String, message: String) : IOException(message)

/**
 * Key-value message: u16 count, then per entry u16 key length, UTF-8 key, u32 value length, value bytes.
 * Mirrors KvMessage in windows/Awc.Protocol/Wire.cs.
 */
class KvMessage {
    private val values = LinkedHashMap<String, ByteArray>()

    fun set(key: String, value: String) = apply { values[key] = value.toByteArray(Charsets.UTF_8) }
    fun set(key: String, value: ByteArray) = apply { values[key] = value }
    fun set(key: String, value: Int) = set(key, value.toString())
    fun set(key: String, value: Boolean) = set(key, if (value) "1" else "0")

    fun has(key: String) = values.containsKey(key)
    fun bytes(key: String): ByteArray = values[key] ?: throw IOException("Missing field $key")
    fun str(key: String): String? = values[key]?.toString(Charsets.UTF_8)
    fun int(key: String, fallback: Int = 0): Int = str(key)?.toIntOrNull() ?: fallback
    fun bool(key: String) = str(key) == "1"

    fun toBytes(): ByteArray {
        val out = ByteArrayOutputStream()
        val b = ByteBuffer.allocate(4)
        out.write(b.clear().putShort(values.size.toShort()).array(), 0, 2)
        for ((k, v) in values) {
            val kb = k.toByteArray(Charsets.UTF_8)
            out.write(b.clear().putShort(kb.size.toShort()).array(), 0, 2)
            out.write(kb)
            out.write(b.clear().putInt(v.size).array(), 0, 4)
            out.write(v)
        }
        return out.toByteArray()
    }

    companion object {
        fun parse(data: ByteArray): KvMessage {
            val m = KvMessage()
            val buf = ByteBuffer.wrap(data)
            fun need(n: Int) { if (buf.remaining() < n) throw IOException("Truncated message") }
            need(2)
            val count = buf.short.toInt() and 0xFFFF
            repeat(count) {
                need(2)
                val kl = buf.short.toInt() and 0xFFFF
                need(kl)
                val key = ByteArray(kl).also { buf.get(it) }.toString(Charsets.UTF_8)
                need(4)
                val vl = buf.int
                if (vl < 0) throw IOException("Truncated message")
                need(vl)
                m.values[key] = ByteArray(vl).also { buf.get(it) }
            }
            if (buf.hasRemaining()) throw IOException("Trailing bytes in message")
            return m
        }
    }
}

internal fun InputStream.data() = DataInputStream(this)
