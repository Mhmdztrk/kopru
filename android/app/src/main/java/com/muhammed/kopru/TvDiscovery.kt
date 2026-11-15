package com.muhammed.kopru

import android.content.Context
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.os.Build
import android.os.Handler
import android.os.Looper
import androidx.annotation.RequiresApi
import java.net.Inet4Address
import java.net.InetAddress

// Aynı ağdaki Google TV'leri bulur. Televizyonların kumanda hizmeti kendini "_androidtvremote2._tcp" adıyla duyurur;
// adı televizyonun Ayarlar'daki adıdır. Bulunanlar arayüz iş parçacığından bildirilir.
class TvDiscovery(context: Context, private val onFound: (name: String, host: String) -> Unit) {

    private val nsd = context.getSystemService(NsdManager::class.java)
    private val main = Handler(Looper.getMainLooper())
    private val pending = ArrayDeque<NsdServiceInfo>()
    private var resolving = false
    private var running = false

    private val discovery = object : NsdManager.DiscoveryListener {
        override fun onDiscoveryStarted(serviceType: String) = Unit

        override fun onDiscoveryStopped(serviceType: String) = Unit

        override fun onStartDiscoveryFailed(serviceType: String, errorCode: Int) {
            main.post { running = false }
        }

        override fun onStopDiscoveryFailed(serviceType: String, errorCode: Int) = Unit

        override fun onServiceFound(service: NsdServiceInfo) {
            main.post {
                if (!running) return@post
                pending += service
                resolveNext()
            }
        }

        override fun onServiceLost(service: NsdServiceInfo) = Unit
    }

    fun start() {
        if (running) return
        running = true
        try {
            nsd.discoverServices(SERVICE_TYPE, NsdManager.PROTOCOL_DNS_SD, discovery)
        } catch (_: RuntimeException) {
            running = false
        }
    }

    fun stop() {
        if (!running) return
        running = false
        pending.clear()
        try {
            nsd.stopServiceDiscovery(discovery)
        } catch (_: RuntimeException) {
            // Hiç başlamamış olabilir.
        }
    }

    // Eski Android'de aynı anda tek adres çözülebilir: sırayla çözülür.
    private fun resolveNext() {
        if (resolving || !running) return
        val service = pending.removeFirstOrNull() ?: return
        resolving = true
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) resolveModern(service) else resolveLegacy(service)
    }

    private fun resolved(name: String, address: InetAddress?) {
        main.post {
            resolving = false
            if (running && address != null) {
                address.hostAddress?.let { onFound(name, it) }
            }
            resolveNext()
        }
    }

    @Suppress("DEPRECATION")
    private fun resolveLegacy(service: NsdServiceInfo) {
        nsd.resolveService(
            service,
            object : NsdManager.ResolveListener {
                override fun onResolveFailed(info: NsdServiceInfo, errorCode: Int) = resolved(info.serviceName, null)

                override fun onServiceResolved(info: NsdServiceInfo) = resolved(info.serviceName, info.host)
            },
        )
    }

    @RequiresApi(Build.VERSION_CODES.UPSIDE_DOWN_CAKE)
    private fun resolveModern(service: NsdServiceInfo) {
        val callback = ModernResolve(service.serviceName)
        try {
            nsd.registerServiceInfoCallback(service, { it.run() }, callback)
            // Yanıt gelmezse sıra tıkanmasın.
            main.postDelayed({ callback.finish(null) }, RESOLVE_TIMEOUT_MS)
        } catch (_: RuntimeException) {
            callback.finish(null)
        }
    }

    // Android 14 ve sonrası: adres bir geri çağırmayla gelir, gelince kayıt bırakılır. Her şey arayüz iş parçacığında.
    @RequiresApi(Build.VERSION_CODES.UPSIDE_DOWN_CAKE)
    private inner class ModernResolve(private val name: String) : NsdManager.ServiceInfoCallback {
        private var done = false

        fun finish(address: InetAddress?) {
            if (done) return
            done = true
            try {
                nsd.unregisterServiceInfoCallback(this)
            } catch (_: RuntimeException) {
                // Kayıt hiç tutmamış olabilir.
            }
            resolved(name, address)
        }

        override fun onServiceInfoCallbackRegistrationFailed(errorCode: Int) {
            main.post { finish(null) }
        }

        override fun onServiceUpdated(info: NsdServiceInfo) {
            val address = info.hostAddresses.firstOrNull { it is Inet4Address } ?: info.hostAddresses.firstOrNull() ?: return
            main.post { finish(address) }
        }

        override fun onServiceLost() = Unit

        override fun onServiceInfoCallbackUnregistered() = Unit
    }

    private companion object {
        const val SERVICE_TYPE = "_androidtvremote2._tcp"
        const val RESOLVE_TIMEOUT_MS = 4000L
    }
}
