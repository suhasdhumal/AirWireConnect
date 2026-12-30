package io.github.suhasdhumal.awc

import android.content.Context
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.Color
import android.graphics.Paint
import android.graphics.RectF
import android.util.AttributeSet
import android.view.MotionEvent
import android.view.SurfaceHolder
import android.view.SurfaceView

/**
 * Shows the computer's screen. Frames are decoded and drawn on the network thread straight onto the
 * surface, so nothing is shared with the UI thread except the size used to map touches.
 * [clear] paints it black, so a dropped connection never leaves an old picture behind.
 */
class StreamView @JvmOverloads constructor(context: Context, attrs: AttributeSet? = null) :
    SurfaceView(context, attrs), SurfaceHolder.Callback {

    /** Called with normalized 0..1 coordinates on the computer's screen. */
    var onPointer: ((action: Int, x: Float, y: Float) -> Unit)? = null

    @Volatile private var ready = false
    @Volatile private var frameW = 0
    @Volatile private var frameH = 0
    private val lock = Any()
    private val paint = Paint(Paint.FILTER_BITMAP_FLAG)
    private val dst = RectF()

    // Two bitmaps in turn: one is decoded into while the other may still be on screen.
    private val buffers = arrayOfNulls<Bitmap>(2)
    private var next = 0

    init {
        holder.addCallback(this)
        isFocusable = true
    }

    override fun surfaceCreated(holder: SurfaceHolder) { ready = true; paintBlack() }
    override fun surfaceChanged(holder: SurfaceHolder, format: Int, width: Int, height: Int) { paintBlack() }
    override fun surfaceDestroyed(holder: SurfaceHolder) { synchronized(lock) { ready = false } }

    /** Decodes and draws one JPEG frame. Call from the network thread. */
    fun render(jpeg: ByteArray) {
        synchronized(lock) {
            if (!ready) return
            val bmp = decode(jpeg) ?: return
            frameW = bmp.width
            frameH = bmp.height
            val canvas = try { holder.surface.lockHardwareCanvas() } catch (_: Exception) { null } ?: return
            try {
                canvas.drawColor(Color.BLACK)
                fit(bmp.width, bmp.height, canvas.width.toFloat(), canvas.height.toFloat())
                canvas.drawBitmap(bmp, null, dst, paint)
            } finally {
                holder.surface.unlockCanvasAndPost(canvas)
            }
        }
    }

    /** Forgets the last picture and paints the surface black. */
    fun clear() {
        frameW = 0
        frameH = 0
        paintBlack()
    }

    private fun paintBlack() {
        synchronized(lock) {
            if (!ready) return
            val canvas = try { holder.surface.lockHardwareCanvas() } catch (_: Exception) { null } ?: return
            try { canvas.drawColor(Color.BLACK) } finally { holder.surface.unlockCanvasAndPost(canvas) }
        }
    }

    private fun decode(jpeg: ByteArray): Bitmap? {
        val opts = BitmapFactory.Options().apply {
            inJustDecodeBounds = true
        }
        BitmapFactory.decodeByteArray(jpeg, 0, jpeg.size, opts)
        if (opts.outWidth <= 0 || opts.outHeight <= 0) return null
        var reuse = buffers[next]
        if (reuse == null || reuse.width != opts.outWidth || reuse.height != opts.outHeight) {
            reuse?.recycle()
            reuse = Bitmap.createBitmap(opts.outWidth, opts.outHeight, Bitmap.Config.ARGB_8888)
            buffers[next] = reuse
        }
        val decoded = try {
            BitmapFactory.decodeByteArray(jpeg, 0, jpeg.size, BitmapFactory.Options().apply {
                inMutable = true
                inBitmap = reuse
            })
        } catch (_: IllegalArgumentException) {
            BitmapFactory.decodeByteArray(jpeg, 0, jpeg.size)
        }
        next = 1 - next
        return decoded
    }

    private fun fit(bw: Int, bh: Int, vw: Float, vh: Float) {
        val scale = minOf(vw / bw, vh / bh)
        val w = bw * scale
        val h = bh * scale
        dst.set((vw - w) / 2f, (vh - h) / 2f, (vw + w) / 2f, (vh + h) / 2f)
    }

    override fun onTouchEvent(ev: MotionEvent): Boolean {
        val fw = frameW
        val fh = frameH
        if (fw == 0 || fh == 0 || width == 0 || height == 0) return true
        val action = when (ev.actionMasked) {
            MotionEvent.ACTION_DOWN -> 0
            MotionEvent.ACTION_MOVE -> 1
            MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> 2
            else -> return true
        }
        val scale = minOf(width.toFloat() / fw, height.toFloat() / fh)
        val dw = fw * scale
        val dh = fh * scale
        val x = ((ev.x - (width - dw) / 2f) / dw).coerceIn(0f, 1f)
        val y = ((ev.y - (height - dh) / 2f) / dh).coerceIn(0f, 1f)
        onPointer?.invoke(action, x, y)
        if (action == 2) performClick()
        return true
    }

    override fun performClick(): Boolean {
        super.performClick()
        return true
    }
}
