// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

@file:Suppress("DEPRECATION") // android.hardware.Camera needs no library and still works on every phone

package org.bitgem.wallet

import android.content.Context
import android.graphics.ImageFormat
import android.graphics.SurfaceTexture
import android.hardware.Camera
import android.view.Surface
import android.view.TextureView
import android.view.WindowManager
import com.google.zxing.BinaryBitmap
import com.google.zxing.DecodeHintType
import com.google.zxing.PlanarYUVLuminanceSource
import com.google.zxing.ReaderException
import com.google.zxing.common.HybridBinarizer
import com.google.zxing.qrcode.QRCodeReader
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean

/** Reads a QR code from the grey part of a picture. Nothing is kept or sent. */
object QrReader {
    fun read(grey: ByteArray, width: Int, height: Int): String? = try {
        val source = PlanarYUVLuminanceSource(grey, width, height, 0, 0, width, height, false)
        QRCodeReader().decode(BinaryBitmap(HybridBinarizer(source)), mapOf(DecodeHintType.TRY_HARDER to true)).text
    } catch (e: ReaderException) { null }
}

/** The picture of the back camera. [found] gets the text of each code it sees, [failed] says why there is no picture. */
class ScannerView(context: Context, private val found: (String) -> Unit, private val failed: (String) -> Unit) : TextureView(context), TextureView.SurfaceTextureListener {
    private var camera: Camera? = null
    private val worker = Executors.newSingleThreadExecutor()
    private val busy = AtomicBoolean()

    init { surfaceTextureListener = this }

    override fun onSurfaceTextureAvailable(t: SurfaceTexture, w: Int, h: Int) {
        try {
            val info = Camera.CameraInfo()
            val id = (0 until Camera.getNumberOfCameras()).firstOrNull { Camera.getCameraInfo(it, info); info.facing == Camera.CameraInfo.CAMERA_FACING_BACK } ?: 0
            Camera.getCameraInfo(id, info)
            val c = Camera.open(id); camera = c
            val p = c.parameters
            val size = p.supportedPreviewSizes.filter { it.width <= 1920 }.maxByOrNull { it.width * it.height } ?: p.previewSize
            p.setPreviewSize(size.width, size.height)
            p.previewFormat = ImageFormat.NV21
            if (Camera.Parameters.FOCUS_MODE_CONTINUOUS_PICTURE in p.supportedFocusModes) p.focusMode = Camera.Parameters.FOCUS_MODE_CONTINUOUS_PICTURE
            c.parameters = p
            val turned = when ((context.getSystemService(Context.WINDOW_SERVICE) as WindowManager).defaultDisplay.rotation) { Surface.ROTATION_90 -> 90; Surface.ROTATION_180 -> 180; Surface.ROTATION_270 -> 270; else -> 0 }
            val degrees = if (info.facing == Camera.CameraInfo.CAMERA_FACING_FRONT) (720 - info.orientation - turned) % 360 else (info.orientation - turned + 360) % 360
            c.setDisplayOrientation(degrees)
            ratio = if (degrees % 180 == 0) size.width.toFloat() / size.height else size.height.toFloat() / size.width
            requestLayout()
            c.setPreviewTexture(t)
            c.setPreviewCallback { data, _ ->
                if (busy.compareAndSet(false, true)) worker.execute {
                    try { QrReader.read(data, size.width, size.height)?.let { text -> post { found(text) } } } finally { busy.set(false) }
                }
            }
            c.startPreview()
        } catch (e: Exception) { release(); failed("The camera does not open: ${e.message}") }
    }

    /** Width by height of the picture as it is shown; the view fills its place and the rest is cut off. */
    private var ratio = 0f
    override fun onMeasure(w: Int, h: Int) {
        val width = MeasureSpec.getSize(w); val height = MeasureSpec.getSize(h)
        if (ratio <= 0f) setMeasuredDimension(width, height)
        else if (width < height * ratio) setMeasuredDimension((height * ratio).toInt(), height)
        else setMeasuredDimension(width, (width / ratio).toInt())
    }

    override fun onSurfaceTextureSizeChanged(t: SurfaceTexture, w: Int, h: Int) {}
    override fun onSurfaceTextureUpdated(t: SurfaceTexture) {}
    override fun onSurfaceTextureDestroyed(t: SurfaceTexture): Boolean { release(); worker.shutdown(); return true }
    private fun release() { camera?.run { setPreviewCallback(null); runCatching { stopPreview() }; release() }; camera = null }
}
