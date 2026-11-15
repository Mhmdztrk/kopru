package com.muhammed.kopru

import android.Manifest
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.service.quicksettings.TileService

enum class MicPhase { IDLE, CONNECTING, LIVE, ERROR }

// Servisin durumunu ekrana taşır. Dinleyiciler ana iş parçacığında çağrılır.
object MicBus {
    private val main = Handler(Looper.getMainLooper())

    @Volatile var phase = MicPhase.IDLE
        private set
    @Volatile var message: String? = null
        private set
    @Volatile var muted = false
        private set
    @Volatile private var pendingMute: Boolean? = null

    val isWorking get() = phase == MicPhase.CONNECTING || phase == MicPhase.LIVE

    var onStatus: (() -> Unit)? = null
    var onLevel: ((Int) -> Unit)? = null
    var onMuteForService: (() -> Unit)? = null

    fun status(newPhase: MicPhase, newMessage: String?) {
        phase = newPhase
        message = newMessage
        main.post { onStatus?.invoke() }
    }

    fun level(percent: Int) {
        main.post { onLevel?.invoke(percent) }
    }

    // Telefondan sessize alma: durum hemen değişir, servis ilk fırsatta bilgisayara bildirir.
    fun requestMute(value: Boolean) {
        pendingMute = value
        applyMute(value)
    }

    // Bilgisayardan gelen sessize alma bilgisi.
    fun remoteMute(value: Boolean) = applyMute(value)

    fun takePendingMute(): Boolean? {
        val value = pendingMute
        pendingMute = null
        return value
    }

    private fun applyMute(value: Boolean) {
        muted = value
        main.post {
            onStatus?.invoke()
            onMuteForService?.invoke()
        }
    }
}

enum class CameraPhase { IDLE, CONNECTING, LIVE, ERROR }

object CameraBus {
    private val main = Handler(Looper.getMainLooper())

    @Volatile var phase = CameraPhase.IDLE
        private set
    @Volatile var message: String? = null
        private set

    @Volatile var hasFlash = false
        private set
    @Volatile var maxZoom = 1f
        private set
    @Volatile var torch = false
        private set

    // Video bilgisayarda kaydedilir; bu sadece telefondaki düğmenin durumu.
    @Volatile var recording = false
        private set

    val isWorking get() = phase == CameraPhase.CONNECTING || phase == CameraPhase.LIVE

    var onStatus: (() -> Unit)? = null

    fun status(newPhase: CameraPhase, newMessage: String?) {
        phase = newPhase
        message = newMessage
        main.post { onStatus?.invoke() }
    }

    fun setRecording(value: Boolean) {
        recording = value
        main.post { onStatus?.invoke() }
    }

    fun setCapabilities(hasFlash: Boolean, maxZoom: Float) {
        this.hasFlash = hasFlash
        this.maxZoom = maxZoom
        main.post { onStatus?.invoke() }
    }

    fun setTorch(value: Boolean) {
        torch = value
        main.post { onStatus?.invoke() }
    }
}

object SpeakerBus {
    private val main = Handler(Looper.getMainLooper())

    @Volatile var isWorking = false
        private set
    @Volatile var message: String? = null
        private set

    var onStatus: (() -> Unit)? = null

    fun status(working: Boolean, newMessage: String?) {
        isWorking = working
        message = newMessage
        main.post { onStatus?.invoke() }
    }
}

// Mikrofonu ana ekrandan ve hızlı ayarlardan aynı şekilde başlatıp durdurur.
object MicControl {
    fun missingPermissions(context: Context): Array<String> {
        val wanted = mutableListOf(Manifest.permission.RECORD_AUDIO)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) wanted += Manifest.permission.BLUETOOTH_CONNECT
        val missing = wanted.filter { context.checkSelfPermission(it) != PackageManager.PERMISSION_GRANTED }
        // Bildirim izni istenir ama zorunlu değil: reddedilse de uygulama çalışır.
        return if (missing.isNotEmpty() && Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            (missing + Manifest.permission.POST_NOTIFICATIONS).toTypedArray()
        } else {
            missing.toTypedArray()
        }
    }

    fun isConfigured(context: Context): Boolean {
        val prefs = Prefs(context)
        return when (prefs.mode) {
            LinkMode.BLUETOOTH -> prefs.deviceAddress != null
            LinkMode.WIFI, LinkMode.USB -> prefs.pairing != null
            LinkMode.INTERNET -> prefs.pairing?.remote != null
        }
    }

    fun start(context: Context) {
        MicBus.status(MicPhase.CONNECTING, context.getString(R.string.status_connecting))
        context.startForegroundService(Intent(context, MicService::class.java))
    }

    fun stop(context: Context) {
        context.startService(Intent(context, MicService::class.java).setAction(MicService.ACTION_STOP))
    }

    fun refreshTile(context: Context) {
        TileService.requestListeningState(context, ComponentName(context, MicTileService::class.java))
    }
}
