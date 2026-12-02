package com.muhammed.kopru

import android.annotation.SuppressLint
import android.app.Activity
import android.content.Intent
import android.graphics.ImageFormat
import android.graphics.SurfaceTexture
import android.hardware.camera2.CameraCaptureSession
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraDevice
import android.hardware.camera2.CameraManager
import android.media.ImageReader
import android.os.Bundle
import android.os.Handler
import android.os.HandlerThread
import android.view.Surface
import android.view.TextureView
import android.widget.TextView
import com.google.zxing.BinaryBitmap
import com.google.zxing.PlanarYUVLuminanceSource
import com.google.zxing.ReaderException
import com.google.zxing.common.HybridBinarizer
import com.google.zxing.qrcode.QRCodeReader

// Bilgisayarın Wi-Fi sekmesindeki QR kodu okur. Kaydetmez: okunan bağlantı MainActivity'ye döner, orada dışarıdan
// açılan eşleşme bağlantılarındaki gibi onay sorulur (hangi bilgisayar, adres, kimlik, yeni mi güncelleme mi).
@SuppressLint("MissingPermission")
class ScanActivity : Activity() {

    private lateinit var preview: TextureView
    private lateinit var status: TextView
    private var thread: HandlerThread? = null
    private var handler: Handler? = null
    private var camera: CameraDevice? = null
    private var session: CameraCaptureSession? = null
    private var reader: ImageReader? = null
    private val decoder = QRCodeReader()
    @Volatile private var finished = false

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_scan)
        preview = findViewById(R.id.preview)
        status = findViewById(R.id.scan_status)

        // Görüntü dikeyde 9:16 gelir; görünüm de aynı oranda olursa uzamaz.
        preview.post {
            preview.layoutParams = preview.layoutParams.apply { height = preview.width * WIDTH / HEIGHT }
        }
    }

    override fun onResume() {
        super.onResume()
        thread = HandlerThread("qr").apply { start() }
        handler = Handler(thread!!.looper)

        if (preview.isAvailable) {
            openCamera()
        } else {
            preview.surfaceTextureListener = object : TextureView.SurfaceTextureListener {
                override fun onSurfaceTextureAvailable(surface: SurfaceTexture, width: Int, height: Int) = openCamera()
                override fun onSurfaceTextureSizeChanged(surface: SurfaceTexture, width: Int, height: Int) = Unit
                override fun onSurfaceTextureDestroyed(surface: SurfaceTexture) = true
                override fun onSurfaceTextureUpdated(surface: SurfaceTexture) = Unit
            }
        }
    }

    override fun onPause() {
        session?.close()
        session = null
        camera?.close()
        camera = null
        reader?.close()
        reader = null
        thread?.quitSafely()
        thread = null
        handler = null
        super.onPause()
    }

    private fun openCamera() {
        val background = handler ?: return
        val manager = getSystemService(CameraManager::class.java)
        val id = manager.cameraIdList.firstOrNull {
            manager.getCameraCharacteristics(it).get(CameraCharacteristics.LENS_FACING) == CameraCharacteristics.LENS_FACING_BACK
        }
        if (id == null) {
            status.setText(R.string.camera_not_found)
            return
        }

        val imageReader = ImageReader.newInstance(WIDTH, HEIGHT, ImageFormat.YUV_420_888, 2)
        imageReader.setOnImageAvailableListener({ decode(it) }, background)
        reader = imageReader

        try {
            manager.openCamera(id, object : CameraDevice.StateCallback() {
                override fun onOpened(device: CameraDevice) {
                    camera = device
                    startPreview(device, imageReader)
                }

                override fun onDisconnected(device: CameraDevice) = device.close()

                override fun onError(device: CameraDevice, error: Int) {
                    device.close()
                    runOnUiThread { status.setText(R.string.camera_in_use) }
                }
            }, background)
        } catch (_: Exception) {
            status.setText(R.string.camera_in_use)
        }
    }

    @Suppress("DEPRECATION")
    private fun startPreview(device: CameraDevice, imageReader: ImageReader) {
        val texture = preview.surfaceTexture ?: return
        texture.setDefaultBufferSize(WIDTH, HEIGHT)
        val surface = Surface(texture)

        device.createCaptureSession(listOf(surface, imageReader.surface), object : CameraCaptureSession.StateCallback() {
            override fun onConfigured(created: CameraCaptureSession) {
                session = created
                val request = device.createCaptureRequest(CameraDevice.TEMPLATE_PREVIEW).apply {
                    addTarget(surface)
                    addTarget(imageReader.surface)
                }.build()
                created.setRepeatingRequest(request, null, handler)
            }

            override fun onConfigureFailed(created: CameraCaptureSession) {
                runOnUiThread { status.setText(R.string.camera_in_use) }
            }
        }, handler)
    }

    private fun decode(imageReader: ImageReader) {
        val image = imageReader.acquireLatestImage() ?: return
        val text = try {
            val plane = image.planes[0]
            val luminance = ByteArray(plane.buffer.remaining()).also { plane.buffer.get(it) }
            val source = PlanarYUVLuminanceSource(
                luminance, plane.rowStride, image.height, 0, 0, image.width, image.height, false,
            )
            decoder.decode(BinaryBitmap(HybridBinarizer(source))).text
        } catch (_: ReaderException) {
            null
        } finally {
            decoder.reset()
            image.close()
        }

        if (text == null || finished) return

        if (Pairing.parse(text) == null) {
            runOnUiThread { status.setText(R.string.scan_wrong_code) }
            return
        }

        finished = true
        runOnUiThread {
            setResult(RESULT_OK, Intent().putExtra(EXTRA_LINK, text))
            finish()
        }
    }

    companion object {
        // Okunan eşleşme bağlantısı (sonuç olarak döner).
        const val EXTRA_LINK = "link"
        private const val WIDTH = 1280
        private const val HEIGHT = 720
    }
}
