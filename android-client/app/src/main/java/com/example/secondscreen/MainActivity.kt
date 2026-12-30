package com.example.secondscreen

import android.app.Activity
import android.graphics.Bitmap
import android.os.Bundle
import android.view.MotionEvent
import android.view.View
import android.view.ViewGroup
import android.view.WindowManager
import android.view.inputmethod.InputMethodManager
import android.widget.Button
import android.widget.EditText
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.TextView

class MainActivity : Activity() {

    private companion object {
        const val PORT = 7878
        const val PREFS = "secondscreen"
        const val KEY_HOST = "host"
    }

    private lateinit var controls: View
    private lateinit var hostInput: EditText
    private lateinit var statusView: TextView
    private lateinit var screen: ImageView

    private var client: FrameClient? = null
    @Volatile private var lastFrame: Bitmap? = null

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)

        val prefs = getSharedPreferences(PREFS, MODE_PRIVATE)

        hostInput = EditText(this).apply {
            hint = "PC IP address, or 127.0.0.1 over USB"
            setSingleLine(true)
            setText(prefs.getString(KEY_HOST, ""))
        }
        val connectButton = Button(this).apply { text = "Connect" }
        statusView = TextView(this).apply { text = "Not connected" }
        screen = ImageView(this).apply {
            scaleType = ImageView.ScaleType.FIT_CENTER
            setBackgroundColor(0xFF000000.toInt())
            setOnTouchListener { _, ev -> onTouch(ev) }
        }

        controls = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            addView(hostInput, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT))
            addView(connectButton, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT))
            addView(statusView, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT))
        }
        val root = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            addView(controls, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT))
            addView(screen, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f))
        }
        setContentView(root)

        connectButton.setOnClickListener {
            val host = hostInput.text.toString().trim()
            if (host.isEmpty()) {
                statusView.text = "Enter the PC's IP address"
                return@setOnClickListener
            }
            prefs.edit().putString(KEY_HOST, host).apply()
            connect(host)
        }
    }

    private fun connect(host: String) {
        client?.stop()
        statusView.text = "Connecting to $host..."
        lateinit var current: FrameClient
        current = FrameClient(
            host = host,
            port = PORT,
            onFrame = { bmp ->
                lastFrame = bmp
                runOnUiThread { screen.setImageBitmap(bmp) }
            },
            onStatus = { connected, msg ->
                runOnUiThread {
                    if (client === current) {       // ignore a connection we already replaced
                        statusView.text = msg
                        setFullScreen(connected)
                    }
                }
            },
        )
        client = current
        current.start()
    }

    /** Connected: the stream gets the whole tablet. Otherwise: the connect controls are visible. */
    @Suppress("DEPRECATION") // The replacement API needs Android 11; minSdk is 8.
    private fun setFullScreen(on: Boolean) {
        controls.visibility = if (on) View.GONE else View.VISIBLE
        window.decorView.systemUiVisibility = if (on) {
            View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY or View.SYSTEM_UI_FLAG_FULLSCREEN or View.SYSTEM_UI_FLAG_HIDE_NAVIGATION
        } else {
            View.SYSTEM_UI_FLAG_VISIBLE
        }
        if (on) {
            getSystemService(InputMethodManager::class.java).hideSoftInputFromWindow(hostInput.windowToken, 0)
        }
    }

    /** Back leaves the stream first, then the app. */
    @Deprecated("Deprecated in Java")
    override fun onBackPressed() {
        if (controls.visibility == View.VISIBLE) {
            @Suppress("DEPRECATION")
            super.onBackPressed()
            return
        }
        client?.stop()
        client = null
        statusView.text = "Not connected"
        setFullScreen(false)
    }

    /** Maps a touch on the letterboxed image to normalized coordinates of the virtual monitor. */
    private fun onTouch(ev: MotionEvent): Boolean {
        val bmp = lastFrame ?: return true
        val action = when (ev.actionMasked) {
            MotionEvent.ACTION_DOWN -> "down"
            MotionEvent.ACTION_MOVE -> "move"
            MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> "up"
            else -> return true
        }

        val viewW = screen.width.toFloat()
        val viewH = screen.height.toFloat()
        if (viewW <= 0f || viewH <= 0f) return true

        val scale = minOf(viewW / bmp.width, viewH / bmp.height)
        val dispW = bmp.width * scale
        val dispH = bmp.height * scale
        val offX = (viewW - dispW) / 2f
        val offY = (viewH - dispH) / 2f

        val nx = ((ev.x - offX) / dispW).coerceIn(0f, 1f)
        val ny = ((ev.y - offY) / dispH).coerceIn(0f, 1f)
        client?.sendTouch(nx, ny, action)
        return true
    }

    override fun onDestroy() {
        client?.stop()
        super.onDestroy()
    }
}
