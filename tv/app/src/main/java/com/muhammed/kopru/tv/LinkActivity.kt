package com.muhammed.kopru.tv

import android.app.Activity
import android.content.ActivityNotFoundException
import android.content.Intent
import android.media.projection.MediaProjectionConfig
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Bundle

// koprutv://... bağlantılarını karşılar. Telefon ve bilgisayar bunları televizyonun kendi kumanda bağlantısından açtırır;
// ekranda görünür bir şey kalmaz, televizyon önceki görüntüsüne döner.
//   open  : arka plan hizmetini başlatır.
//   share : Android'in ekran paylaşımı izin penceresini açar; izin verilirse paylaşım arka planda başlar.
//   pair  : eşleşme kodunun göründüğü ana ekranı açar.
class LinkActivity : Activity() {

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        // Yeniden oluşturulduysa izin penceresinin sonucu bekleniyordur.
        if (savedInstanceState != null) return
        TvService.start(this)
        when (intent?.data?.host) {
            SHARE -> requestCapture()
            PAIR -> {
                startActivity(Intent(this, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
                finish()
            }
            else -> finish()
        }
    }

    private fun requestCapture() {
        if (TvState.sharing) {
            finish()
            return
        }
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
        private const val REQUEST_CAPTURE = 1
    }
}
