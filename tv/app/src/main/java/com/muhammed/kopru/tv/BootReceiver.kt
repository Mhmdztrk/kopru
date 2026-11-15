package com.muhammed.kopru.tv

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent

// Televizyon açılınca bağlantı bekleyen hizmet başlar; telefon ve bilgisayar uygulamayı açmadan da bağlanabilir.
// Ekran paylaşımı izni her açılışta yeniden istenir (Android kuralı); bunu telefon ya da bilgisayar ister.
class BootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action == Intent.ACTION_BOOT_COMPLETED) TvService.start(context)
    }
}
