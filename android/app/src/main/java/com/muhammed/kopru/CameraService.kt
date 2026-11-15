package com.muhammed.kopru

import android.annotation.SuppressLint
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Intent
import android.content.pm.ServiceInfo
import android.graphics.ImageFormat
import android.graphics.Rect
import android.graphics.YuvImage
import android.graphics.drawable.Icon
import android.hardware.camera2.CameraCaptureSession
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraDevice
import android.hardware.camera2.CameraManager
import android.hardware.camera2.CameraMetadata
import android.hardware.camera2.CaptureRequest
import android.media.Image
import android.media.ImageReader
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.os.IBinder
import android.util.Range
import android.util.Size
import android.view.OrientationEventListener
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicReference
import kotlin.concurrent.thread

// Kamerayı JPEG kareler olarak bilgisayara aktarır. Yetişemeyen kareler atlanır, görüntü gecikmez.
@SuppressLint("MissingPermission")
class CameraService : Service() {

    private class Frame(val jpeg: ByteArray, val rotation: Int)

    private val latest = AtomicReference<Frame?>(null)
    private val frameSignal = Object()
    private val photoRequested = AtomicBoolean(false)
    private val recordRequest = AtomicInteger(0)

    @Volatile private var jpegQuality = JPEG_QUALITY

    @Volatile private var running = false
    @Volatile private var connection: Connection? = null
    @Volatile private var deviceDegrees = 0
    private var sender: Thread? = null

    private lateinit var cameraThread: HandlerThread
    private lateinit var cameraHandler: Handler
    private var orientation: OrientationEventListener? = null
    private var camera: CameraDevice? = null
    private var session: CameraCaptureSession? = null
    private var reader: ImageReader? = null
    private var request: CaptureRequest.Builder? = null
    private var characteristics: CameraCharacteristics? = null
    private var sensorDegrees = 0
    private var front = false
    private var torch = false
    private var zoom = 1f
    private var frameSize = Size(HD_WIDTH, HD_HEIGHT)
    private var nv21 = ByteArray(0)
    private val encoded = ByteArrayOutputStream(256 * 1024)

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_STOP -> {
                stopSelf()
                return START_NOT_STICKY
            }
            ACTION_SWITCH -> {
                if (running) cameraHandler.post { reopenCamera() }
                return START_NOT_STICKY
            }
            ACTION_TORCH -> {
                if (running) cameraHandler.post {
                    torch = !torch
                    applySettings()
                }
                return START_NOT_STICKY
            }
            ACTION_ZOOM -> {
                val value = intent.getFloatExtra(EXTRA_ZOOM, 1f)
                if (running) cameraHandler.post {
                    zoom = value
                    applySettings()
                }
                return START_NOT_STICKY
            }
            ACTION_PHOTO -> {
                photoRequested.set(true)
                return START_NOT_STICKY
            }
            ACTION_RECORD -> {
                val start = !CameraBus.recording
                CameraBus.setRecording(start)
                recordRequest.set(if (start) RECORD_START_FLAG else RECORD_STOP_FLAG)
                return START_NOT_STICKY
            }
        }

        goForeground()

        if (!running) {
            running = true
            cameraThread = HandlerThread("kamera").apply { start() }
            cameraHandler = Handler(cameraThread.looper)
            orientation = object : OrientationEventListener(this) {
                override fun onOrientationChanged(degrees: Int) {
                    if (degrees != ORIENTATION_UNKNOWN) deviceDegrees = ((degrees + 45) / 90 * 90) % 360
                }
            }.also { it.enable() }

            cameraHandler.post { reopenCamera() }
            sender = thread(name = "kamera-gonderici") { sendLoop() }
        }
        return START_NOT_STICKY
    }

    override fun onDestroy() {
        val wasRunning = running
        running = false
        // TLS bağlantısını kapatmak ağ işlemi sayılır, ana iş parçacığında yapılırsa Android uygulamayı kapatır.
        connection?.let { link -> thread(name = "baglanti-kapat") { link.close() } }
        synchronized(frameSignal) { frameSignal.notifyAll() }
        sender?.interrupt()
        orientation?.disable()
        if (wasRunning) {
            cameraHandler.post {
                closeCamera()
                cameraThread.quitSafely()
            }
        }
        if (CameraBus.phase != CameraPhase.ERROR) {
            CameraBus.status(CameraPhase.IDLE, null)
        }
        // Bağlantı kapanınca bilgisayar videoyu kendisi tamamlar.
        CameraBus.setRecording(false)
        super.onDestroy()
    }

    private fun goForeground() {
        val manager = getSystemService(NotificationManager::class.java)
        val channel = NotificationChannel(CHANNEL_ID, getString(R.string.camera_channel_name), NotificationManager.IMPORTANCE_LOW)
        manager.createNotificationChannel(channel)

        val open = PendingIntent.getActivity(
            this, 0, Intent(this, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE,
        )
        val stop = PendingIntent.getService(
            this, 3, Intent(this, CameraService::class.java).setAction(ACTION_STOP), PendingIntent.FLAG_IMMUTABLE,
        )
        val notification = Notification.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_brand)
            .setContentTitle(getString(R.string.app_name))
            .setContentText(getString(R.string.camera_notification_text))
            .setContentIntent(open)
            .setOngoing(true)
            .addAction(
                Notification.Action.Builder(
                    Icon.createWithResource(this, R.drawable.ic_brand), getString(R.string.stop), stop,
                ).build(),
            )
            .build()

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            startForeground(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_CAMERA)
        } else {
            startForeground(NOTIFICATION_ID, notification)
        }
    }

    private fun reopenCamera() {
        closeCamera()
        if (!running) return

        val prefs = Prefs(this)
        front = prefs.frontCamera
        torch = false
        val manager = getSystemService(CameraManager::class.java)
        val wanted = if (front) CameraCharacteristics.LENS_FACING_FRONT else CameraCharacteristics.LENS_FACING_BACK
        val id = manager.cameraIdList.firstOrNull {
            manager.getCameraCharacteristics(it).get(CameraCharacteristics.LENS_FACING) == wanted
        }
        if (id == null) {
            fail(R.string.camera_not_found)
            return
        }

        val info = manager.getCameraCharacteristics(id)
        characteristics = info
        sensorDegrees = info.get(CameraCharacteristics.SENSOR_ORIENTATION) ?: 90
        frameSize = chooseSize(info, prefs.hdCamera)
        nv21 = ByteArray(frameSize.width * frameSize.height * 3 / 2)
        CameraBus.setCapabilities(
            hasFlash = info.get(CameraCharacteristics.FLASH_INFO_AVAILABLE) == true,
            maxZoom = maxZoom(info),
        )

        val imageReader = ImageReader.newInstance(frameSize.width, frameSize.height, ImageFormat.YUV_420_888, MAX_IMAGES)
        imageReader.setOnImageAvailableListener({ onImage(it) }, cameraHandler)
        reader = imageReader

        try {
            manager.openCamera(id, object : CameraDevice.StateCallback() {
                override fun onOpened(device: CameraDevice) {
                    camera = device
                    startSession(device, imageReader, info)
                }

                override fun onDisconnected(device: CameraDevice) {
                    device.close()
                    fail(R.string.camera_in_use)
                }

                override fun onError(device: CameraDevice, error: Int) {
                    device.close()
                    fail(R.string.camera_in_use)
                }
            }, cameraHandler)
        } catch (_: Exception) {
            fail(R.string.camera_in_use)
        }
    }

    private fun chooseSize(info: CameraCharacteristics, hd: Boolean): Size {
        val sizes = info.get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP)
            ?.getOutputSizes(ImageFormat.YUV_420_888).orEmpty()
        val full = Size(FULL_HD_WIDTH, FULL_HD_HEIGHT)
        return if (hd && sizes.any { it == full }) full else Size(HD_WIDTH, HD_HEIGHT)
    }

    private fun maxZoom(info: CameraCharacteristics): Float {
        val limit = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            info.get(CameraCharacteristics.CONTROL_ZOOM_RATIO_RANGE)?.upper
        } else {
            info.get(CameraCharacteristics.SCALER_AVAILABLE_MAX_DIGITAL_ZOOM)
        }
        return (limit ?: 1f).coerceIn(1f, MAX_ZOOM)
    }

    @Suppress("DEPRECATION")
    private fun startSession(device: CameraDevice, imageReader: ImageReader, info: CameraCharacteristics) {
        device.createCaptureSession(listOf(imageReader.surface), object : CameraCaptureSession.StateCallback() {
            override fun onConfigured(created: CameraCaptureSession) {
                session = created
                request = device.createCaptureRequest(CameraDevice.TEMPLATE_RECORD).apply {
                    addTarget(imageReader.surface)
                    bestFrameRate(info)?.let { set(CaptureRequest.CONTROL_AE_TARGET_FPS_RANGE, it) }
                }
                applySettings()
            }

            override fun onConfigureFailed(created: CameraCaptureSession) {
                fail(R.string.camera_in_use)
            }
        }, cameraHandler)
    }

    private fun applySettings() {
        val builder = request ?: return
        val active = session ?: return
        val info = characteristics ?: return

        builder.set(
            CaptureRequest.FLASH_MODE,
            if (torch) CameraMetadata.FLASH_MODE_TORCH else CameraMetadata.FLASH_MODE_OFF,
        )

        val ratio = zoom.coerceIn(1f, maxZoom(info))
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            builder.set(CaptureRequest.CONTROL_ZOOM_RATIO, ratio)
        } else {
            info.get(CameraCharacteristics.SENSOR_INFO_ACTIVE_ARRAY_SIZE)?.let { area ->
                val width = (area.width() / ratio).toInt()
                val height = (area.height() / ratio).toInt()
                val left = (area.width() - width) / 2
                val top = (area.height() - height) / 2
                builder.set(CaptureRequest.SCALER_CROP_REGION, Rect(left, top, left + width, top + height))
            }
        }

        try {
            active.setRepeatingRequest(builder.build(), null, cameraHandler)
        } catch (_: Exception) {
            // Kamera o anda kapanıyor olabilir.
        }
        CameraBus.setTorch(torch)
    }

    private fun bestFrameRate(info: CameraCharacteristics): Range<Int>? =
        info.get(CameraCharacteristics.CONTROL_AE_AVAILABLE_TARGET_FPS_RANGES)
            ?.filter { it.upper == 30 }
            ?.maxByOrNull { it.lower }

    private fun closeCamera() {
        session?.close()
        session = null
        camera?.close()
        camera = null
        reader?.close()
        reader = null
        request = null
    }

    private fun fail(message: Int) {
        CameraBus.status(CameraPhase.ERROR, getString(message))
        stopSelf()
    }

    private fun onImage(imageReader: ImageReader) {
        val image = imageReader.acquireLatestImage() ?: return
        val width = image.width
        val height = image.height
        try {
            copyToNv21(image, nv21)
        } finally {
            image.close()
        }

        encoded.reset()
        YuvImage(nv21, ImageFormat.NV21, width, height, null)
            .compressToJpeg(Rect(0, 0, width, height), jpegQuality, encoded)

        val rotation = if (front) {
            (sensorDegrees - deviceDegrees + 360) % 360
        } else {
            (sensorDegrees + deviceDegrees) % 360
        }
        latest.set(Frame(encoded.toByteArray(), rotation))
        synchronized(frameSignal) { frameSignal.notifyAll() }
    }

    private fun sendLoop() {
        val prefs = Prefs(this)
        if (prefs.pairing == null) {
            fail(R.string.status_no_pairing)
            return
        }
        if (prefs.mode == LinkMode.BLUETOOTH) {
            fail(R.string.status_needs_network)
            return
        }

        while (running) {
            CameraBus.status(CameraPhase.CONNECTING, getString(R.string.camera_connecting))
            try {
                val link = Links.openPaired(prefs, Links.VIDEO_STREAM, ACK_TIMEOUT_MS)
                connection = link
                jpegQuality = if (link.viaTunnel) TUNNEL_JPEG_QUALITY else JPEG_QUALITY
                CameraBus.status(CameraPhase.LIVE, getString(R.string.camera_live))
                // Bağlantı koptuysa bilgisayar o ana kadarkini kaydetmiştir; kayıt yeni dosyayla sürer.
                if (CameraBus.recording) recordRequest.set(RECORD_START_FLAG)
                streamFrames(link)
            } catch (_: IOException) {
                if (running) {
                    CameraBus.status(CameraPhase.CONNECTING, getString(R.string.camera_retrying))
                }
            } catch (_: InterruptedException) {
                return
            } finally {
                connection?.close()
                connection = null
            }

            if (running) {
                try {
                    Thread.sleep(RETRY_DELAY_MS)
                } catch (_: InterruptedException) {
                    return
                }
            }
        }
    }

    private fun streamFrames(link: Connection) {
        val header = ByteBuffer.allocate(FRAME_HEADER).order(ByteOrder.LITTLE_ENDIAN)
        var unacknowledged = 0
        while (running) {
            val frame = latest.getAndSet(null)
            if (frame == null) {
                synchronized(frameSignal) {
                    if (running && latest.get() == null) frameSignal.wait(WAIT_MS)
                }
                continue
            }

            val flags = (if (photoRequested.getAndSet(false)) PHOTO_FLAG else 0) or recordRequest.getAndSet(0)
            header.clear()
            header.putInt(frame.jpeg.size).putShort(frame.rotation.toShort()).putShort(flags.toShort())
            link.output.write(header.array())
            link.output.write(frame.jpeg)
            link.output.flush()

            // İnternette yoldaki tamponlar dolmasın: bu sırada yeni kareler birikmez, sadece en sonuncusu saklanır.
            if (link.viaTunnel && ++unacknowledged >= TUNNEL_FRAMES_IN_FLIGHT) {
                if (link.input.read() < 0) throw IOException("Bağlantı kapandı")
                unacknowledged--
            }
        }
    }

    companion object {
        const val ACTION_STOP = "com.muhammed.kopru.CAMERA_STOP"
        const val ACTION_SWITCH = "com.muhammed.kopru.CAMERA_SWITCH"
        const val ACTION_TORCH = "com.muhammed.kopru.CAMERA_TORCH"
        const val ACTION_ZOOM = "com.muhammed.kopru.CAMERA_ZOOM"
        const val ACTION_PHOTO = "com.muhammed.kopru.CAMERA_PHOTO"
        const val ACTION_RECORD = "com.muhammed.kopru.CAMERA_RECORD"
        const val EXTRA_ZOOM = "zoom"

        const val MAX_ZOOM = 8f
        private const val HD_WIDTH = 1280
        private const val HD_HEIGHT = 720
        private const val FULL_HD_WIDTH = 1920
        private const val FULL_HD_HEIGHT = 1080
        private const val MAX_IMAGES = 3
        private const val JPEG_QUALITY = 82

        // Evin internet çıkışı Wi-Fi'dan çok yavaş: kare küçülünce saniyede daha çok kare geçer.
        private const val TUNNEL_JPEG_QUALITY = 45
        private const val TUNNEL_FRAMES_IN_FLIGHT = 5
        private const val ACK_TIMEOUT_MS = 15_000
        private const val FRAME_HEADER = 8
        private const val PHOTO_FLAG = 1
        private const val RECORD_START_FLAG = 2
        private const val RECORD_STOP_FLAG = 4
        private const val WAIT_MS = 500L
        private const val RETRY_DELAY_MS = 2000L
        private const val CHANNEL_ID = "kamera"
        private const val NOTIFICATION_ID = 2

        private fun copyToNv21(image: Image, output: ByteArray) {
            val width = image.width
            val height = image.height
            val luma = image.planes[0]
            val blue = image.planes[1]
            val red = image.planes[2]

            copyPlane(luma.buffer, luma.rowStride, width, height, output)

            var position = width * height
            for (row in 0 until height / 2) {
                val redRow = row * red.rowStride
                val blueRow = row * blue.rowStride
                for (column in 0 until width / 2) {
                    output[position++] = red.buffer.get(redRow + column * red.pixelStride)
                    output[position++] = blue.buffer.get(blueRow + column * blue.pixelStride)
                }
            }
        }

        private fun copyPlane(source: ByteBuffer, stride: Int, width: Int, height: Int, output: ByteArray) {
            for (row in 0 until height) {
                source.position(row * stride)
                source.get(output, row * width, width)
            }
        }
    }
}
