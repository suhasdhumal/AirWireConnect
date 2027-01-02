package io.github.suhasdhumal.awc.protocol

import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import org.junit.Before
import org.junit.Test
import java.io.BufferedReader
import java.io.InputStreamReader
import java.io.Writer
import java.util.concurrent.CountDownLatch
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import kotlin.concurrent.thread

/**
 * Runs the tablet's protocol code against the real .NET host code (windows/Awc.TestHost).
 * Skipped unless AWC_TESTHOST holds the command that starts the test host.
 */
class InteropTest {
    private val port = 17000 + (System.nanoTime() % 900).toInt()
    private val code = "482915"
    private lateinit var proc: Process
    private lateinit var stdin: Writer
    private val lines = LinkedBlockingQueue<String>()

    @Before
    fun startHost() {
        val cmd = System.getenv("AWC_TESTHOST").orEmpty()
        assumeTrue("AWC_TESTHOST not set", cmd.isNotBlank())
        proc = ProcessBuilder(cmd.split(" ") + listOf("--port", "$port", "--code", code))
            .redirectErrorStream(true).start()
        stdin = proc.outputStream.writer()
        thread(isDaemon = true) {
            BufferedReader(InputStreamReader(proc.inputStream)).forEachLine { println("host: $it"); lines.add(it) }
        }
        waitFor("READY")
    }

    @After
    fun stopHost() {
        if (::proc.isInitialized) {
            try { stdin.close() } catch (_: Exception) { }
            if (!proc.waitFor(5, TimeUnit.SECONDS)) proc.destroyForcibly()
        }
    }

    private fun waitFor(prefix: String, seconds: Long = 20): String {
        val deadline = System.currentTimeMillis() + seconds * 1000
        while (System.currentTimeMillis() < deadline) {
            val l = lines.poll(200, TimeUnit.MILLISECONDS) ?: continue
            if (l.startsWith(prefix)) return l
        }
        throw AssertionError("Host never printed $prefix")
    }

    private class Recorder : AwcClient.Listener {
        val closed = CountDownLatch(1)
        val frames = CountDownLatch(3)
        @Volatile var paired: PairedHost? = null
        @Volatile var connected = false
        @Volatile var error: AwcException? = null
        @Volatile var width = 0
        override fun onPaired(host: PairedHost) { paired = host }
        override fun onConnected(hostName: String) { connected = true }
        override fun onVideoConfig(width: Int, height: Int, codec: String) { this.width = width }
        override fun onFrame(data: ByteArray) { frames.countDown() }
        override fun onClosed(error: AwcException?, hostName: String?) { this.error = error; closed.countDown() }
    }

    private fun client(code: String?, store: List<PairedHost>, r: Recorder) = AwcClient(
        "127.0.0.1", port, "Test tablet", "test", ScreenInfo(2000, 1200, 0), code,
        { fp -> store.firstOrNull { it.fingerprint.contentEquals(fp) } }, r,
    )

    @Test
    fun pairsResumesAndRejectsWrongCode() {
        // Unknown computer and no code: the client must stop and ask for the code.
        val ask = Recorder()
        client(null, emptyList(), ask).start()
        assertTrue(ask.closed.await(20, TimeUnit.SECONDS))
        assertEquals("NEEDS_CODE", ask.error?.code)

        // Wrong code is refused.
        val wrong = Recorder()
        client("000000", emptyList(), wrong).start()
        assertTrue(wrong.closed.await(30, TimeUnit.SECONDS))
        assertEquals("BAD_CODE", wrong.error?.code)

        // Right code pairs and streams.
        val first = Recorder()
        val c1 = client(code, emptyList(), first)
        c1.start()
        assertTrue("no frames after pairing", first.frames.await(30, TimeUnit.SECONDS))
        val host = assertNotNull(first.paired).let { first.paired!! }
        assertEquals(320, first.width)
        c1.sendPointer(PointerAction.DOWN, 0.25f, 0.5f)
        c1.sendScreen(ScreenInfo(1200, 2000, 1))
        waitFor("POINTER Down 0.25 0.5")
        waitFor("SCREEN 1200x2000 rot1")
        c1.stop()
        assertTrue(first.closed.await(10, TimeUnit.SECONDS))
        assertEquals(null, first.error)

        // Later connection with the stored pairing, no code.
        val again = Recorder()
        val c2 = client(null, listOf(host), again)
        c2.start()
        assertTrue("no frames on resume", again.frames.await(20, TimeUnit.SECONDS))
        assertTrue(again.connected)
        c2.stop()

        // The computer forgets the tablet: resume must fail cleanly.
        stdin.write("forget\n"); stdin.flush()
        waitFor("FORGOT")
        val forgotten = Recorder()
        client(null, listOf(host), forgotten).start()
        assertTrue(forgotten.closed.await(20, TimeUnit.SECONDS))
        assertEquals("UNKNOWN_DEVICE", forgotten.error?.code)
    }

    @Test
    fun computerFindsTabletByNameAndInvitesIt() {
        val invites = LinkedBlockingQueue<FoundHost>()
        var knows = false
        val beacon = TabletBeacon("Test tablet", { knows }, invites::add)
        assertTrue(beacon.start())
        try {
            stdin.write("find\n"); stdin.flush()
            assertEquals("FOUND Test tablet known=False", waitFor("FOUND"))
            waitFor("FOUND_END 1")
            knows = true
            stdin.write("find\n"); stdin.flush()
            assertEquals("FOUND Test tablet known=True", waitFor("FOUND"))

            stdin.write("invite\n"); stdin.flush()
            val host = invites.poll(5, TimeUnit.SECONDS)
            assertNotNull("no invitation", host)
            assertEquals(port, host!!.port)
            assertEquals("TestHost", host.name)
            assertEquals("the same invitation arrived twice", null, invites.poll(1, TimeUnit.SECONDS))

            // The invitation leads into the normal, authenticated connection.
            val r = Recorder()
            val c = AwcClient(host.address, host.port, "Test tablet", "test", ScreenInfo(2000, 1200, 0), code, { null }, r)
            c.start()
            assertTrue(r.frames.await(30, TimeUnit.SECONDS))
            c.stop()
        } finally {
            beacon.stop()
        }
        stdin.write("find\n"); stdin.flush()
        waitFor("FOUND_END 0")
    }

    @Test
    fun staysConnectedPastSeveralPings() {
        val r = Recorder()
        val c = client(code, emptyList(), r)
        c.start()
        assertTrue(r.frames.await(20, TimeUnit.SECONDS))
        val closed = r.closed.await(7, TimeUnit.SECONDS)
        assertEquals("closed: ${r.error?.code} ${r.error?.message}", false, closed)
        c.stop()
    }
}
