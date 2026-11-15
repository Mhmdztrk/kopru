package com.muhammed.kopru

import android.content.ClipDescription
import android.content.ClipboardManager
import android.content.Context

// Telefonda kopyalanan yazıyı bilgisayara geçirir. Android 10'dan beri pano sadece uygulama öndeyken
// okunabiliyor, bu yüzden Köprü açılınca bakılır. Okumadan önce kopyanın zamanına bakılır: başka uygulamanın
// panosu her okunduğunda Android "yapıştırıldı" uyarısı gösteriyor. Şifre olarak işaretlenen kopyalar gitmez.
object ClipboardSync {
    // Android 13'teki ClipDescription.EXTRA_IS_SENSITIVE; eski sürümlerde de aynı adla yazılıyor.
    private const val SENSITIVE = "android.content.extra.IS_SENSITIVE"

    private var seenStamp = 0L

    // Bilgisayardan gelip panoya konan yazı geri gönderilmesin.
    @Volatile var fromComputer: String? = null

    fun offer(context: Context) {
        if (!Prefs(context).autoClipboard || !CompanionBus.connected) return
        val clipboard = context.getSystemService(ClipboardManager::class.java)
        val description = clipboard.primaryClipDescription ?: return
        if (description.timestamp == seenStamp) return
        seenStamp = description.timestamp

        if (description.extras?.getBoolean(SENSITIVE) == true) return
        if (!description.hasMimeType(ClipDescription.MIMETYPE_TEXT_PLAIN) &&
            !description.hasMimeType(ClipDescription.MIMETYPE_TEXT_HTML)
        ) {
            return
        }

        val text = clipboard.primaryClip?.takeIf { it.itemCount > 0 }?.getItemAt(0)?.coerceToText(context)?.toString().orEmpty()
        if (text.isEmpty() || text == fromComputer) return
        CompanionService.send("clip", text)
    }
}
