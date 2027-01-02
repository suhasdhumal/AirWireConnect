package io.github.suhasdhumal.awc

import android.annotation.SuppressLint
import android.app.Activity
import android.app.AlertDialog
import android.content.Intent
import android.content.res.Configuration
import android.net.Uri
import android.net.wifi.WifiManager
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.provider.Settings
import android.text.InputFilter
import android.text.InputType
import android.view.Gravity
import android.view.KeyEvent
import android.view.View
import android.view.WindowInsets
import android.view.WindowInsetsController
import android.view.WindowManager
import android.view.animation.OvershootInterpolator
import android.view.inputmethod.EditorInfo
import android.widget.Button
import android.widget.EditText
import android.widget.ImageButton
import android.widget.ImageView
import android.widget.PopupMenu
import android.widget.ProgressBar
import android.widget.TextView
import android.widget.Toast
import android.window.OnBackInvokedCallback
import android.window.OnBackInvokedDispatcher
import io.github.suhasdhumal.awc.protocol.AwcClient
import io.github.suhasdhumal.awc.protocol.AwcException
import io.github.suhasdhumal.awc.protocol.Discovery
import io.github.suhasdhumal.awc.protocol.FoundHost
import io.github.suhasdhumal.awc.protocol.PairedHost
import io.github.suhasdhumal.awc.protocol.ScreenInfo
import io.github.suhasdhumal.awc.protocol.TabletBeacon
import io.github.suhasdhumal.awc.protocol.Wire
import java.net.URLEncoder
import kotlin.concurrent.thread

/**
 * One screen: the AWC card with a single Connect button. Connect finds the computer by itself
 * (USB first, then Wi-Fi), asks for the computer's code only the first time, then hands the whole
 * tablet to the stream. When the stream ends for any reason the picture is cleared and the card
 * comes back.
 */
class MainActivity : Activity() {

    private lateinit var stream: StreamView
    private lateinit var cardScroll: View
    private lateinit var logo: ImageView
    private lateinit var status: TextView
    private lateinit var progress: ProgressBar
    private lateinit var connect: Button
    private lateinit var paired: PairedHosts

    private val ui = Handler(Looper.getMainLooper())
    private var client: AwcClient? = null
    private var streaming = false
    private var busy = false
    private var lastTarget: Target? = null
    private var retries = 0
    private var lastBack = 0L
    private var backCallback: Any? = null
    private var beacon: TabletBeacon? = null
    private var wifiLock: WifiManager.MulticastLock? = null
    private var codeDialog: AlertDialog? = null
    private var ignoreInvitesUntil = 0L

    /** Where to connect: an address and the computer's name if discovery told us. */
    private data class Target(val address: String, val port: Int, val name: String?)

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        paired = PairedHosts(this)

        stream = findViewById(R.id.stream)
        cardScroll = findViewById(R.id.cardScroll)
        logo = findViewById(R.id.logo)
        status = findViewById(R.id.status)
        progress = findViewById(R.id.progress)
        connect = findViewById(R.id.connect)

        connect.setOnClickListener { if (!busy) findAndConnect() }
        findViewById<ImageButton>(R.id.more).setOnClickListener(::showMenu)
        stream.onPointer = { action, x, y -> client?.sendPointer(action, x, y) }

        setStatus(idleText(), working = false)
        if (savedInstanceState == null) {
            playIntro()
            autoConnect()
        }
    }

    /** Opened again from the home screen, or by AWC on the computer over USB. */
    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        autoConnect()
    }

    // Computers can see this tablet by name only while the app is on screen.
    override fun onStart() {
        super.onStart()
        // Without this lock some tablets drop broadcasts to save power.
        wifiLock = (applicationContext.getSystemService(WIFI_SERVICE) as? WifiManager)
            ?.createMulticastLock("awc-beacon")?.apply { setReferenceCounted(false); acquire() }
        beacon = TabletBeacon(deviceName(), { paired.byHostId(it) != null }, { host -> ui.post { onInvite(host) } }).also { it.start() }
    }

    override fun onStop() {
        beacon?.stop()
        beacon = null
        wifiLock?.release()
        wifiLock = null
        super.onStop()
    }

    private fun idle() = !busy && !streaming && client == null && codeDialog?.isShowing != true

    private fun idleText() = getString(R.string.status_idle, deviceName())

    /** Someone clicked this tablet in AWC on a computer. */
    private fun onInvite(host: FoundHost) {
        if (isFinishing || !idle()) return
        // After Cancel, a computer this tablet doesn't know can't keep bringing the question back.
        if (paired.byHostId(host.hostId) == null && System.currentTimeMillis() < ignoreInvitesUntil) return
        retries = 0
        connectTo(Target(host.address, host.port, host.name), code = null)
    }

    /** On opening: join the USB computer, or one this tablet already knows. Otherwise wait quietly. */
    private fun autoConnect() {
        if (!idle()) return
        thread(name = "awc-auto") {
            val target = if (Discovery.usbTunnelOpen()) {
                Target("127.0.0.1", Wire.DEFAULT_PORT, null)
            } else {
                val found = try { Discovery.find() } catch (_: Exception) { emptyList() }
                found.firstOrNull { paired.byHostId(it.hostId) != null }?.let { Target(it.address, it.port, it.name) }
            } ?: return@thread
            ui.post { if (!isFinishing && idle()) { retries = 0; connectTo(target, code = null) } }
        }
    }

    // ---------- Look ----------

    private fun playIntro() {
        val card = findViewById<View>(R.id.card)
        card.alpha = 0f
        card.scaleX = 0.96f
        card.scaleY = 0.96f
        logo.scaleX = 0.5f
        logo.scaleY = 0.5f
        card.animate().alpha(1f).scaleX(1f).scaleY(1f).setDuration(350).start()
        logo.animate().scaleX(1f).scaleY(1f).setStartDelay(120).setDuration(650)
            .setInterpolator(OvershootInterpolator(2.2f)).start()
    }

    private fun setStatus(text: String, working: Boolean, error: Boolean = false) {
        status.text = text
        status.setTextColor(getColor(if (error) R.color.awc_error else R.color.awc_muted))
        progress.visibility = if (working) View.VISIBLE else View.INVISIBLE
        busy = working
        connect.isEnabled = !working
    }

    private fun showStream(on: Boolean) {
        streaming = on
        stream.visibility = if (on) View.VISIBLE else View.GONE
        cardScroll.visibility = if (on) View.GONE else View.VISIBLE
        setFullScreenMode(on)
        if (!on) stream.clear()
        interceptBack(on)
    }

    /** While streaming, Back needs a second press. Android 13+ delivers Back through a callback. */
    private fun interceptBack(on: Boolean) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU) return
        val existing = backCallback as OnBackInvokedCallback?
        if (on && existing == null) {
            val cb = OnBackInvokedCallback { onStreamBack() }
            onBackInvokedDispatcher.registerOnBackInvokedCallback(OnBackInvokedDispatcher.PRIORITY_DEFAULT, cb)
            backCallback = cb
        } else if (!on && existing != null) {
            onBackInvokedDispatcher.unregisterOnBackInvokedCallback(existing)
            backCallback = null
        }
    }

    private fun onStreamBack() {
        // A stray swipe shouldn't end the session: ask for a second press.
        val now = System.currentTimeMillis()
        if (now - lastBack < 2000) {
            client?.stop()
        } else {
            lastBack = now
            Toast.makeText(this, R.string.back_again, Toast.LENGTH_SHORT).show()
        }
    }

    @Suppress("DEPRECATION")
    private fun setFullScreenMode(on: Boolean) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            val c = window.insetsController ?: return
            if (on) {
                c.hide(WindowInsets.Type.systemBars())
                c.systemBarsBehavior = WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
            } else {
                c.show(WindowInsets.Type.systemBars())
            }
        } else {
            window.decorView.systemUiVisibility = if (on) {
                View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY or View.SYSTEM_UI_FLAG_FULLSCREEN or
                    View.SYSTEM_UI_FLAG_HIDE_NAVIGATION or View.SYSTEM_UI_FLAG_LAYOUT_STABLE
            } else {
                View.SYSTEM_UI_FLAG_VISIBLE
            }
        }
    }

    // ---------- Connect ----------

    /** USB first (adb reverse makes the computer reachable at 127.0.0.1), then Wi-Fi discovery. */
    private fun findAndConnect() {
        retries = 0
        setStatus(getString(R.string.status_searching), working = true)
        thread(name = "awc-find") {
            if (Discovery.usbTunnelOpen()) {
                ui.post { connectTo(Target("127.0.0.1", Wire.DEFAULT_PORT, null), code = null) }
                return@thread
            }
            val found = try { Discovery.find() } catch (_: Exception) { emptyList() }
            ui.post { chooseHost(found) }
        }
    }

    private fun chooseHost(found: List<FoundHost>) {
        if (isFinishing) return
        val known = found.firstOrNull { paired.byHostId(it.hostId) != null }
        when {
            known != null -> connectTo(Target(known.address, known.port, known.name), code = null)
            found.size == 1 -> connectTo(Target(found[0].address, found[0].port, found[0].name), code = null)
            found.size > 1 -> {
                setStatus(getString(R.string.choose_computer), working = false)
                AlertDialog.Builder(this, R.style.Theme_AWC_Dialog)
                    .setTitle(R.string.choose_computer)
                    .setItems(found.map { "${it.name}  (${it.address})" }.toTypedArray()) { _, i ->
                        connectTo(Target(found[i].address, found[i].port, found[i].name), code = null)
                    }
                    .setNegativeButton(R.string.cancel, null)
                    .show()
            }
            else -> setStatus(getString(R.string.status_not_found), working = false, error = true)
        }
    }

    private fun connectTo(target: Target, code: String?) {
        client?.stop()
        lastTarget = target
        setStatus(getString(R.string.status_connecting, target.name ?: getString(R.string.your_computer)), working = true)
        lateinit var c: AwcClient
        c = AwcClient(
            address = target.address,
            port = target.port,
            deviceName = deviceName(),
            appVersion = "android-${BuildConfig.VERSION_NAME}",
            screen = screenInfo(),
            pairingCode = code,
            findPaired = { fp -> paired.byFingerprint(fp) },
            listener = object : AwcClient.Listener {
                override fun onPaired(host: PairedHost) = paired.save(host)

                override fun onConnected(hostName: String) = ui.post {
                    if (client !== c) return@post
                    retries = 0
                    busy = false
                    showStream(true)
                }.let { }

                override fun onVideoConfig(width: Int, height: Int, codec: String) {}

                override fun onFrame(data: ByteArray) {
                    if (client === c) stream.render(data)
                }

                override fun onClosed(error: AwcException?, hostName: String?) = ui.post {
                    if (client !== c) return@post
                    client = null
                    val wasStreaming = streaming
                    showStream(false)
                    onEnded(target, error, hostName, wasStreaming, c.peerFingerprint)
                }.let { }
            },
        )
        client = c
        c.start()
    }

    private fun onEnded(target: Target, e: AwcException?, hostName: String?, wasStreaming: Boolean, fp: ByteArray?) {
        if (e == null) {
            setStatus(getString(R.string.status_ended), working = false)
            return
        }
        val name = hostName ?: target.name ?: getString(R.string.your_computer)
        when (e.code) {
            "NEEDS_CODE" -> askCode(target, name, closed = false)
            "PAIRING_CLOSED" -> askCode(target, name, closed = true)
            "BAD_CODE", "BUSY" -> {
                setStatus(e.message ?: "", working = false, error = true)
                askCode(target, name, closed = false)
            }
            "UNKNOWN_DEVICE", "BAD_PROOF" -> {
                // The computer forgot this tablet: drop our side too and pair again.
                fp?.let(paired::forget)
                askCode(target, name, closed = false)
            }
            "TIMEOUT", "NETWORK", "CLOSED" -> {
                if (wasStreaming && retries < 3) {
                    retries++
                    setStatus(getString(R.string.status_reconnecting), working = true)
                    ui.postDelayed({ if (!streaming && client == null) connectTo(target, null) }, 1500L)
                } else {
                    setStatus(friendly(e), working = false, error = true)
                }
            }
            else -> setStatus(e.message ?: e.code, working = false, error = true)
        }
    }

    private fun friendly(e: AwcException): String = when (e.code) {
        "TIMEOUT" -> "The computer stopped answering. Check that AWC is still connected there, then tap Connect."
        "NETWORK" -> "Couldn't reach the computer. Check that AWC is switched on there, then tap Connect."
        else -> e.message ?: e.code
    }

    private fun askCode(target: Target, hostName: String, closed: Boolean) {
        setStatus(getString(if (closed) R.string.pair_closed else R.string.pair_message), working = false)
        val input = EditText(this).apply {
            inputType = InputType.TYPE_CLASS_NUMBER
            filters = arrayOf(InputFilter.LengthFilter(7))
            gravity = Gravity.CENTER
            textSize = 32f
            letterSpacing = 0.3f
            hint = "000000"
            imeOptions = EditorInfo.IME_ACTION_DONE
            setBackgroundResource(R.drawable.bg_code)
            setPadding(24, 24, 24, 24)
        }
        val dialog = AlertDialog.Builder(this, R.style.Theme_AWC_Dialog)
            .setTitle(getString(R.string.pair_title, hostName))
            .setMessage(if (closed) R.string.pair_closed else R.string.pair_message)
            .setView(input)
            .setPositiveButton(R.string.pair_button) { _, _ ->
                val code = input.text.toString().filter(Char::isDigit)
                if (code.length == 6) connectTo(target, code)
            }
            .setNegativeButton(R.string.cancel) { _, _ -> declineCode() }
            .setOnCancelListener { declineCode() }
            .create()
        input.setOnEditorActionListener { _, _, _ ->
            dialog.getButton(AlertDialog.BUTTON_POSITIVE).performClick()
            true
        }
        codeDialog?.dismiss()
        codeDialog = dialog
        dialog.show()
        input.requestFocus()
    }

    private fun declineCode() {
        ignoreInvitesUntil = System.currentTimeMillis() + 30_000
        setStatus(idleText(), working = false)
    }

    // ---------- Menu ----------

    private fun showMenu(anchor: View) {
        val m = PopupMenu(this, anchor)
        m.menu.add(0, 1, 0, R.string.menu_address)
        if (paired.all().isNotEmpty()) m.menu.add(0, 2, 1, R.string.menu_forget)
        m.menu.add(0, 3, 2, R.string.menu_feedback)
        m.menu.add(0, 4, 3, R.string.menu_about)
        m.setOnMenuItemClickListener {
            when (it.itemId) {
                1 -> askAddress()
                2 -> { paired.forgetAll(); Toast.makeText(this, R.string.forgot, Toast.LENGTH_LONG).show() }
                3 -> sendFeedback()
                4 -> AlertDialog.Builder(this, R.style.Theme_AWC_Dialog)
                    .setMessage(getString(R.string.about_text, BuildConfig.VERSION_NAME))
                    .setPositiveButton(android.R.string.ok, null).show()
            }
            true
        }
        m.show()
    }

    private fun askAddress() {
        val prefs = getSharedPreferences("awc", MODE_PRIVATE)
        val input = EditText(this).apply {
            hint = getString(R.string.address_hint)
            setSingleLine(true)
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_URI
            setText(prefs.getString("address", ""))
        }
        AlertDialog.Builder(this, R.style.Theme_AWC_Dialog)
            .setTitle(R.string.address_title)
            .setView(input)
            .setPositiveButton(R.string.connect) { _, _ ->
                val a = input.text.toString().trim()
                if (a.isNotEmpty()) {
                    prefs.edit().putString("address", a).apply()
                    connectTo(Target(a, Wire.DEFAULT_PORT, null), code = null)
                }
            }
            .setNegativeButton(R.string.cancel, null)
            .show()
    }

    /** Opens a prefilled GitHub issue. Sends only the app version and the Android version. */
    private fun sendFeedback() {
        val q = listOf(
            "template" to "bug_report.yml",
            "component" to "Android app",
            "version" to BuildConfig.VERSION_NAME,
            "platform" to "Android ${Build.VERSION.RELEASE}",
        ).joinToString("&") { (k, v) -> "$k=${URLEncoder.encode(v, "UTF-8")}" }
        try {
            startActivity(Intent(Intent.ACTION_VIEW, Uri.parse("https://github.com/suhasdhumal/AirWireConnect/issues/new?$q")))
        } catch (_: Exception) {
            Toast.makeText(this, "https://github.com/suhasdhumal/AirWireConnect/issues", Toast.LENGTH_LONG).show()
        }
    }

    // ---------- Device ----------

    private fun deviceName(): String =
        Settings.Global.getString(contentResolver, Settings.Global.DEVICE_NAME)?.takeIf { it.isNotBlank() }
            ?: "${Build.MANUFACTURER} ${Build.MODEL}".trim()

    @Suppress("DEPRECATION")
    private fun screenInfo(): ScreenInfo {
        val rotation = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) display?.rotation ?: 0
        else windowManager.defaultDisplay.rotation
        val (w, h) = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            val b = windowManager.maximumWindowMetrics.bounds
            b.width() to b.height()
        } else {
            val m = android.util.DisplayMetrics()
            windowManager.defaultDisplay.getRealMetrics(m)
            m.widthPixels to m.heightPixels
        }
        return ScreenInfo(w, h, rotation)
    }

    override fun onConfigurationChanged(newConfig: Configuration) {
        super.onConfigurationChanged(newConfig)
        // Tell the computer, so it can turn its AWC screen to match the tablet.
        client?.sendScreen(screenInfo())
    }

    /** Android 12 and older deliver Back as a key; Android 13+ uses the callback registered in interceptBack. */
    @SuppressLint("GestureBackNavigation")
    override fun onKeyDown(keyCode: Int, event: KeyEvent): Boolean {
        if (keyCode == KeyEvent.KEYCODE_BACK && streaming && Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU) {
            onStreamBack()
            return true
        }
        return super.onKeyDown(keyCode, event)
    }

    override fun onDestroy() {
        codeDialog?.dismiss()
        client?.stop()
        client = null
        super.onDestroy()
    }
}
