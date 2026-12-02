package com.muhammed.kopru.tv

import android.app.Activity
import android.content.ActivityNotFoundException
import android.content.Context
import android.content.Intent
import android.media.projection.MediaProjectionConfig
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Bundle
import android.os.SystemClock
import android.provider.Settings

// koprutv://... bağlantılarını karşılar. Telefon ve bilgisayar bunları televizyonun kendi kumanda bağlantısından açtırır;
// ekranda görünür bir şey kalmaz, televizyon önceki görüntüsüne döner.
//   open  : arka plan hizmetini başlatır.
//   share : Android'in ekran paylaşımı izin penceresini açar; izin verilirse paylaşım arka planda başlar. Pencere
//           üst üste açtırılıp kullanıcı bıktırılmasın diye en çok 30 saniyede bir açılır (ana ekrandaki düğme hariç).
//   pair  : ana ekranı açar; eşleşme istekleri bundan sonraki 2 dakika kabul edilir (bkz. Pairings.isOpen).
//   pointer: telefondan fare kapalıysa Erişilebilirlik ayarını açar.
//   app/<paket>: o uygulamayı açar. settings/<sayfa>: ayar ekranını açar (wifi, bluetooth, sound, display, apps…).
class LinkActivity : Activity() {

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        // Yeniden oluşturulduysa izin penceresinin sonucu bekleniyordur.
        if (savedInstanceState != null) return
        TvService.start(this)
        when (intent?.data?.host) {
            SHARE -> requestCapture()
            PAIR -> {
                Pairings.linkOpened()
                startActivity(Intent(this, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
                finish()
            }
            POINTER -> {
                if (!PointerService.isOn) openAccessibilitySettings(this)
                finish()
            }
            APP -> {
                appPackage()?.let { TvCommands.launchIntent(packageManager, it) }
                    ?.let { startActivity(it.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)) }
                finish()
            }
            SETTINGS -> {
                openSettings(intent?.data?.lastPathSegment)
                finish()
            }
            else -> finish()
        }
    }

    // Paket adı sadece harf, rakam, nokta ve alt çizgiden oluşur; başka bir şey gelirse açılmaz.
    private fun appPackage(): String? = intent?.data?.lastPathSegment?.takeIf { name ->
        name.isNotEmpty() && name.all { it.isLetterOrDigit() || it == '.' || it == '_' }
    }

    // Televizyonda bulunmayan ayar ekranı yerine genel Ayarlar açılır.
    private fun openSettings(page: String?) {
        val action = when (page) {
            "wifi" -> Settings.ACTION_WIFI_SETTINGS
            "bluetooth" -> Settings.ACTION_BLUETOOTH_SETTINGS
            "sound" -> Settings.ACTION_SOUND_SETTINGS
            "display" -> Settings.ACTION_DISPLAY_SETTINGS
            "apps" -> Settings.ACTION_APPLICATION_SETTINGS
            "date" -> Settings.ACTION_DATE_SETTINGS
            "accessibility" -> Settings.ACTION_ACCESSIBILITY_SETTINGS
            "storage" -> Settings.ACTION_INTERNAL_STORAGE_SETTINGS
            else -> Settings.ACTION_SETTINGS
        }
        try {
            startActivity(Intent(action).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
        } catch (_: ActivityNotFoundException) {
            try {
                startActivity(Intent(Settings.ACTION_SETTINGS).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
            } catch (_: ActivityNotFoundException) {
                // Ayarlar açılamıyor; televizyon olduğu yerde kalır.
            }
        }
    }

    private fun requestCapture() {
        val now = SystemClock.elapsedRealtime()
        val fromScreen = intent?.getBooleanExtra(EXTRA_FROM_SCREEN, false) == true
        val last = lastShareAt
        if (TvState.sharing || (!fromScreen && last != 0L && now - last < SHARE_INTERVAL_MS)) {
            finish()
            return
        }
        lastShareAt = now
        val manager = getSystemService(MediaProjectionManager::class.java)
        // Android 14'ten beri pencere "tek uygulama / tüm ekran" diye sorabiliyor; tüm ekran istenir.
        val request = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            manager.createScreenCaptureIntent(MediaProjectionConfig.createConfigForDefaultDisplay())
        } else {
            manager.createScreenCaptureIntent()
        }
        try {
            @Suppress("DEPRECATION")
            startActivityForResult(request, REQUEST_CAPTURE)
        } catch (_: ActivityNotFoundException) {
            finish()
        }
    }

    @Deprecated("Activity sınıfının kendi sonuç yolu; ek kütüphane kullanılmıyor.")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        @Suppress("DEPRECATION")
        super.onActivityResult(requestCode, resultCode, data)
        if (requestCode == REQUEST_CAPTURE && resultCode == RESULT_OK && data != null) {
            TvService.startCapture(this, resultCode, data)
        }
        finish()
    }

    companion object {
        const val SHARE = "share"
        const val PAIR = "pair"
        const val POINTER = "pointer"
        const val APP = "app"
        const val SETTINGS = "settings"

        // Ana ekrandaki "Ekran paylaşımını başlat" düğmesi: kumandayla basılır, 30 saniye sınırına takılmaz.
        // (Telefon ve bilgisayarın açtırdığı bağlantılar sadece adres taşır, bunu taşıyamaz.)
        const val EXTRA_FROM_SCREEN = "com.muhammed.kopru.tv.FROM_SCREEN"
        private const val SHARE_INTERVAL_MS = 30_000L

        @Volatile private var lastShareAt = 0L

        // Telefondan fare için. Ayar ekranı bulunamazsa Köprü TV'nin ana ekranı açılır (orada nasıl açılacağı yazar).
        fun openAccessibilitySettings(context: Context) {
            try {
                context.startActivity(Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
            } catch (_: ActivityNotFoundException) {
                context.startActivity(Intent(context, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
            }
        }
        private const val REQUEST_CAPTURE = 1
    }
}
