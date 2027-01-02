package io.github.suhasdhumal.awc.protocol

import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.DataInputStream
import java.io.OutputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.net.SocketTimeoutException
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.cert.X509Certificate
import java.util.concurrent.Executors
import java.util.concurrent.RejectedExecutionException
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocket
import java.security.cert.CertificateException
import javax.net.ssl.SSLEngine
import javax.net.ssl.X509ExtendedTrustManager
import kotlin.concurrent.thread

/** A computer this tablet has paired with. [fingerprint] pins the computer's TLS certificate. */
class PairedHost(
    val hostId: String,
    val name: String,
    val fingerprint: ByteArray,
    val pairingId: String,
    val token: ByteArray,
)

/** Tablet screen in pixels and rotation in quarter turns, as Android reports it. */
data class ScreenInfo(val width: Int, val height: Int, val rotation: Int)

object PointerAction {
    const val DOWN = 0
    const val MOVE = 1
    const val UP = 2
}

/**
 * The tablet side of AWC protocol 2.
 *
 * Connects over TLS, then checks the computer's certificate fingerprint before sending anything secret:
 *  - a computer it has paired with gets an HMAC proof of the pairing token (resume);
 *  - an unknown computer gets the J-PAKE pairing exchange if [pairingCode] is set, or a polite Bye
 *    and [Listener.onClosed] with code NEEDS_CODE so the UI can ask for the code.
 */
class AwcClient(
    private val address: String,
    private val port: Int,
    private val deviceName: String,
    private val appVersion: String,
    @Volatile private var screen: ScreenInfo,
    private val pairingCode: String?,
    private val findPaired: (fingerprint: ByteArray) -> PairedHost?,
    private val listener: Listener,
    private val connectTimeoutMs: Int = 5000,
    private val readTimeoutMs: Int = 8000,
) {
    interface Listener {
        /** A new computer accepted the code. Store [host]; it is needed for every later connection. */
        fun onPaired(host: PairedHost)
        fun onConnected(hostName: String)
        fun onVideoConfig(width: Int, height: Int, codec: String)
        /** One encoded frame. Called on the reader thread. */
        fun onFrame(data: ByteArray)
        /** The session ended. [error] is null after [stop]. NEEDS_CODE means: ask for the computer's code. */
        fun onClosed(error: AwcException?, hostName: String?)
    }

    @Volatile private var running = false
    @Volatile private var socket: Socket? = null
    @Volatile private var out: OutputStream? = null
    @Volatile private var hostName: String? = null

    /** SHA-256 of the computer's certificate, once the TLS handshake is done. */
    @Volatile var peerFingerprint: ByteArray? = null
        private set
    private val sender = Executors.newSingleThreadExecutor()

    fun start() {
        running = true
        thread(isDaemon = true, name = "awc-reader") { run() }
    }

    fun stop() {
        running = false
        try { socket?.close() } catch (_: Exception) { }
        sender.shutdown()
    }

    fun sendPointer(action: Int, x: Float, y: Float) = send(Msg.POINTER, Wire.pointer(action, x, y))

    fun sendScreen(s: ScreenInfo) {
        screen = s
        send(Msg.CLIENT_SCREEN, KvMessage().set("sw", s.width).set("sh", s.height).set("rot", s.rotation).toBytes())
    }

    private fun send(type: Int, payload: ByteArray) {
        val o = out ?: return
        try {
            sender.execute {
                try {
                    synchronized(o) { Wire.write(o, type, payload) }
                } catch (_: Exception) {
                    // The connection is gone; the reader reports it.
                }
            }
        } catch (_: RejectedExecutionException) {
            // stop() ran in between.
        }
    }

    private fun run() {
        var error: AwcException? = null
        try {
            session()
        } catch (e: AwcException) {
            error = e
        } catch (e: SocketTimeoutException) {
            error = AwcException("TIMEOUT", "The computer stopped answering.")
        } catch (e: Exception) {
            error = AwcException("NETWORK", e.message ?: e.javaClass.simpleName)
        } finally {
            val wasRunning = running
            running = false
            out = null
            try { socket?.close() } catch (_: Exception) { }
            sender.shutdown()
            listener.onClosed(if (wasRunning) error else null, hostName)
        }
    }

    private fun session() {
        val trust = PinningTrustManager { fp -> findPaired(fp) != null || pairingCode != null }
        val ctx = SSLContext.getInstance("TLS")
        ctx.init(null, arrayOf(trust), SecureRandom())

        val raw = Socket()
        socket = raw
        if (!running) return
        raw.tcpNoDelay = true
        raw.connect(InetSocketAddress(address, port), connectTimeoutMs)
        raw.soTimeout = readTimeoutMs
        val ssl = ctx.socketFactory.createSocket(raw, address, port, true) as SSLSocket
        socket = ssl
        ssl.enabledProtocols = ssl.supportedProtocols.filter { it == "TLSv1.3" || it == "TLSv1.2" }.toTypedArray()
        // Ask for endpoint identification. Computers have self-signed certificates and are reached by IP,
        // so PinningTrustManager does the identification itself, by certificate fingerprint. Because it is
        // an X509ExtendedTrustManager, the platform hands this check to it instead of matching host names.
        val params = ssl.sslParameters
        params.endpointIdentificationAlgorithm = "HTTPS"
        ssl.sslParameters = params
        try {
            ssl.startHandshake()
        } catch (e: javax.net.ssl.SSLException) {
            // A computer we have not paired with, and no code yet: stop before anything else is sent.
            if (trust.rejectedUnknown) throw AwcException("NEEDS_CODE", "Enter the code shown on the computer.")
            throw e
        }

        val fingerprint = trust.fingerprint ?: throw AwcException("NETWORK", "The computer sent no certificate.")
        peerFingerprint = fingerprint
        val paired = findPaired(fingerprint)

        val o = BufferedOutputStream(ssl.outputStream, 64 * 1024)
        val input = DataInputStream(BufferedInputStream(ssl.inputStream, 64 * 1024))

        val s = screen
        Wire.write(o, Msg.HELLO, KvMessage().set("v", Wire.PROTOCOL_VERSION).set("device", deviceName)
            .set("app", appVersion).set("sw", s.width).set("sh", s.height).set("rot", s.rotation))
        val hello = KvMessage.parse(Wire.expect(input, Msg.SERVER_HELLO).payload)
        if (hello.int("v") != Wire.PROTOCOL_VERSION) throw AwcException("VERSION", "Update AWC on the computer.")
        hostName = hello.str("name")
        val nonce = hello.bytes("nonce")
        val hostId = hello.str("host") ?: ""

        when {
            paired != null -> {
                Wire.write(o, Msg.AUTH, KvMessage().set("pid", paired.pairingId)
                    .set("proof", PairingParty.authProof(paired.token, nonce, fingerprint)))
                expectOk(input)
            }
            pairingCode != null -> {
                val party = PairingParty(isHost = false, code = pairingCode)
                Wire.write(o, Msg.PAIR_ROUND1, party.round1())
                party.receiveRound1(KvMessage.parse(Wire.expect(input, Msg.PAIR_ROUND1).payload))
                val myRound2 = party.round2()
                Wire.write(o, Msg.PAIR_ROUND2, myRound2)
                party.receiveRound2(KvMessage.parse(Wire.expect(input, Msg.PAIR_ROUND2).payload))
                val key = party.deriveKey(nonce)
                Wire.write(o, Msg.PAIR_CONFIRM, KvMessage().set("mac", PairingParty.confirmMac(key, false, fingerprint, nonce)))
                val confirm = KvMessage.parse(Wire.expect(input, Msg.PAIR_CONFIRM).payload)
                val expected = PairingParty.confirmMac(key, true, fingerprint, nonce)
                if (!MessageDigest.isEqual(expected, confirm.bytes("mac"))) {
                    throw AwcException("BAD_CODE", "The computer could not prove it knows the code.")
                }
                expectOk(input)
                listener.onPaired(PairedHost(hostId, hostName ?: "Computer", fingerprint,
                    confirm.str("pid") ?: throw AwcException("NETWORK", "No pairing id"), PairingParty.token(key)))
            }
            else -> {
                Wire.write(o, Msg.BYE, KvMessage().set("reason", "needs-code"))
                throw AwcException(if (hello.bool("pairing")) "NEEDS_CODE" else "PAIRING_CLOSED",
                    "Enter the code shown on the computer.")
            }
        }

        out = o
        listener.onConnected(hostName ?: "Computer")

        // Keep-alive: the computer drops a tablet it hasn't heard from in 15 s.
        thread(isDaemon = true, name = "awc-ping") {
            while (running && out === o) {
                try { Thread.sleep(3000) } catch (_: InterruptedException) { break }
                send(Msg.PING, ByteArray(0))
            }
        }

        while (running) {
            val f = Wire.read(input) ?: break
            when (f.type) {
                Msg.VIDEO_CONFIG -> {
                    val m = KvMessage.parse(f.payload)
                    listener.onVideoConfig(m.int("w"), m.int("h"), m.str("codec") ?: "jpeg")
                }
                Msg.VIDEO_FRAME -> listener.onFrame(f.payload)
                Msg.BYE -> throw AwcException("BYE", KvMessage.parse(f.payload).str("message") ?: "The computer stopped sharing.")
                Msg.RESULT -> {
                    val m = KvMessage.parse(f.payload)
                    if (!m.bool("ok")) throw AwcException(m.str("error") ?: "ERROR", m.str("message") ?: "Disconnected.")
                }
            }
        }
        if (running) throw AwcException("CLOSED", "The computer stopped sharing.")
    }

    private fun expectOk(input: DataInputStream) {
        val m = KvMessage.parse(Wire.expect(input, Msg.RESULT).payload)
        if (!m.bool("ok")) throw AwcException(m.str("error") ?: "ERROR", m.str("message") ?: "The computer refused the connection.")
    }

    /**
     * Checks the computer's certificate by its SHA-256 fingerprint (computers use self-signed certificates,
     * so there is no CA to ask). A pinned computer passes. An unknown computer passes only when the user has
     * entered a pairing code; the J-PAKE confirmation then binds the code to this exact certificate, so a
     * relay in the middle fails. Anything else is refused during the handshake.
     */
    private class PinningTrustManager(private val allowed: (ByteArray) -> Boolean) : X509ExtendedTrustManager() {
        @Volatile var fingerprint: ByteArray? = null
        @Volatile var rejectedUnknown = false

        private fun check(chain: Array<X509Certificate>) {
            if (chain.isEmpty()) throw CertificateException("No certificate")
            val fp = MessageDigest.getInstance("SHA-256").digest(chain[0].encoded)
            if (!allowed(fp)) {
                rejectedUnknown = true
                throw CertificateException("Unknown computer")
            }
            fingerprint = fp
        }

        override fun checkServerTrusted(chain: Array<X509Certificate>, authType: String) = check(chain)
        override fun checkServerTrusted(chain: Array<X509Certificate>, authType: String, socket: Socket?) = check(chain)
        override fun checkServerTrusted(chain: Array<X509Certificate>, authType: String, engine: SSLEngine?) = check(chain)

        override fun checkClientTrusted(chain: Array<X509Certificate>, authType: String) = refuseClient()
        override fun checkClientTrusted(chain: Array<X509Certificate>, authType: String, socket: Socket?) = refuseClient()
        override fun checkClientTrusted(chain: Array<X509Certificate>, authType: String, engine: SSLEngine?) = refuseClient()
        private fun refuseClient(): Nothing = throw CertificateException("AWC tablets don't accept connections")

        override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
    }

    companion object {
        fun hex(b: ByteArray) = b.joinToString("") { "%02x".format(it) }
        fun hostIdOf(fingerprint: ByteArray) = hex(fingerprint.copyOf(8))
    }
}

/** A computer that answered a discovery probe. */
data class FoundHost(val address: String, val port: Int, val hostId: String, val name: String, val pairingOpen: Boolean)

object Discovery {
    /**
     * Broadcasts a probe on every IPv4 network the tablet is on and collects answers for [timeoutMs].
     * Computers answer only while AWC is switched on there.
     */
    fun find(timeoutMs: Int = 1500): List<FoundHost> {
        val nonce = ByteArray(16).also { SecureRandom().nextBytes(it) }
        val probe = KvMessage().set("q", "awc").set("v", Wire.PROTOCOL_VERSION).set("nonce", nonce).toBytes()
        val found = LinkedHashMap<String, FoundHost>()
        java.net.DatagramSocket().use { sock ->
            sock.broadcast = true
            sock.soTimeout = 250
            val targets = broadcastAddresses()
            val deadline = System.currentTimeMillis() + timeoutMs
            var nextSend = 0L
            val buf = ByteArray(1024)
            while (System.currentTimeMillis() < deadline) {
                if (System.currentTimeMillis() >= nextSend) {
                    for (t in targets) {
                        try { sock.send(java.net.DatagramPacket(probe, probe.size, t, Wire.DISCOVERY_PORT)) } catch (_: Exception) { }
                    }
                    nextSend = System.currentTimeMillis() + 500
                }
                val pkt = java.net.DatagramPacket(buf, buf.size)
                try { sock.receive(pkt) } catch (_: SocketTimeoutException) { continue }
                try {
                    val m = KvMessage.parse(buf.copyOf(pkt.length))
                    if (m.int("awc") != Wire.PROTOCOL_VERSION || !MessageDigest.isEqual(m.bytes("nonce"), nonce)) continue
                    val h = FoundHost(pkt.address.hostAddress ?: continue, m.int("port", Wire.DEFAULT_PORT),
                        m.str("host") ?: "", (m.str("name") ?: "Computer").take(40), m.bool("pairing"))
                    found.putIfAbsent(h.hostId + "@" + h.address, h)
                } catch (_: Exception) { }
            }
        }
        return found.values.toList()
    }

    private fun broadcastAddresses(): List<java.net.InetAddress> {
        val out = LinkedHashSet<java.net.InetAddress>()
        try {
            for (ni in java.net.NetworkInterface.getNetworkInterfaces()) {
                if (!ni.isUp || ni.isLoopback) continue
                for (ia in ni.interfaceAddresses) ia.broadcast?.let(out::add)
            }
        } catch (_: Exception) { }
        out.add(java.net.InetAddress.getByName("255.255.255.255"))
        return out.toList()
    }

    /** True if something accepts TCP on the tablet's own port 7878, which over USB means `adb reverse` is set up. */
    fun usbTunnelOpen(port: Int = Wire.DEFAULT_PORT, timeoutMs: Int = 300): Boolean = try {
        Socket().use { it.connect(InetSocketAddress("127.0.0.1", port), timeoutMs); true }
    } catch (_: Exception) { false }
}

/**
 * Lets computers see this tablet by name while the app is open, and ask it to connect.
 *
 * Answers a computer's broadcast on UDP [Wire.TABLET_PORT] with the tablet's name. An invitation is only
 * a hint where to connect: the sender's address is used, and everything that matters (pinned certificate
 * or pairing code) is checked in the TLS connection that follows.
 */
class TabletBeacon(
    private val tabletName: String,
    private val isPaired: (hostId: String) -> Boolean,
    private val onInvite: (FoundHost) -> Unit,
    private val port: Int = Wire.TABLET_PORT,
) {
    @Volatile private var socket: java.net.DatagramSocket? = null

    /** Starts answering. Returns false if the port is taken, in which case computers just don't list this tablet. */
    fun start(): Boolean {
        if (socket != null) return true
        val s = try {
            java.net.DatagramSocket(null).also { it.reuseAddress = true; it.bind(InetSocketAddress(port)) }
        } catch (_: Exception) { return false }
        socket = s
        thread(isDaemon = true, name = "awc-beacon") { run(s) }
        return true
    }

    fun stop() {
        socket?.close()
        socket = null
    }

    private fun run(s: java.net.DatagramSocket) {
        val buf = ByteArray(513)
        var lastInvite = ByteArray(0)
        while (!s.isClosed) {
            val pkt = java.net.DatagramPacket(buf, buf.size)
            try {
                s.receive(pkt)
                if (pkt.length > 512) continue
                val m = KvMessage.parse(buf.copyOf(pkt.length))
                if (m.int("v") != Wire.PROTOCOL_VERSION) continue
                val nonce = m.bytes("nonce")
                val hostId = m.str("host") ?: continue
                if (nonce.size != 16) continue
                when (m.str("q")) {
                    "awc-tablet" -> {
                        val reply = KvMessage().set("awc", Wire.PROTOCOL_VERSION).set("tablet", tabletName.take(40))
                            .set("paired", isPaired(hostId)).set("nonce", nonce).toBytes()
                        s.send(java.net.DatagramPacket(reply, reply.size, pkt.socketAddress))
                    }
                    "awc-connect" -> {
                        if (nonce.contentEquals(lastInvite)) continue       // sent more than once in case one is lost
                        lastInvite = nonce
                        val hostPort = m.int("port", Wire.DEFAULT_PORT)
                        if (hostPort !in 1..65535) continue
                        onInvite(FoundHost(pkt.address.hostAddress ?: continue, hostPort, hostId,
                            (m.str("name") ?: "Computer").take(40), pairingOpen = false))
                    }
                }
            } catch (_: Exception) {
                // Closed, or not one of our messages.
                if (!s.isClosed) try { Thread.sleep(20) } catch (_: InterruptedException) { }
            }
        }
    }
}
