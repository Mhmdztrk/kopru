package com.muhammed.kopru

import android.app.Activity
import android.app.Notification
import android.app.PendingIntent
import android.app.RemoteInput
import android.content.BroadcastReceiver
import android.content.ComponentName
import android.content.ContentResolver
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.provider.OpenableColumns
import android.provider.Settings
import android.widget.Toast
import android.service.notification.NotificationListenerService
import android.service.notification.StatusBarNotification
import com.google.android.material.dialog.MaterialAlertDialogBuilder
import org.json.JSONObject
import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.util.concurrent.ConcurrentHashMap
import kotlin.concurrent.thread

// Telefona gelen bildirimleri bilgisayara iletir. Android'in ayrı bildirim erişimi izniyle çalışır; ayrıca bağlı
// bilgisayara bildirim gönderme izni verilmiş olmalı (bkz. Grants). İzni olmayan bilgisayar bildirimleri göremez,
// cevaplayamaz, kapatamaz.
class NotificationForwarder : NotificationListenerService() {

    override fun onListenerConnected() {
        active = this
        visibleNow().forEach { CompanionService.send("notify", it) }
        PhoneMedia.start(this)
    }

    override fun onListenerDisconnected() {
        PhoneMedia.stop()
        active = null
    }

    override fun onNotificationPosted(notification: StatusBarNotification) {
        if (!Prefs(this).linkedGrants.notifications) return
        describe(notification)?.let { CompanionService.send("notify", it) }
    }

    override fun onNotificationRemoved(notification: StatusBarNotification) {
        replies.remove(notification.key)
    }

    // Mesajlaşma uygulamalarının yanıt düğmesi: yazı kutusu olan ilk eylem. Bazı uygulamalar onu saat eklentisine koyar.
    private fun replyAction(notification: Notification): Notification.Action? {
        fun Notification.Action.takesText() = remoteInputs?.any { it.allowFreeFormInput } == true
        return notification.actions?.firstOrNull { it.takesText() }
            ?: Notification.WearableExtender(notification).actions.firstOrNull { it.takesText() }
    }

    private fun describe(notification: StatusBarNotification): String? {
        if (notification.packageName == packageName || notification.isOngoing) return null
        // Grup özeti aynı mesajı ikinci kez gösterirdi.
        if (notification.notification.flags and Notification.FLAG_GROUP_SUMMARY != 0) return null

        val extras = notification.notification.extras
        val title = extras.getCharSequence(Notification.EXTRA_TITLE)?.toString().orEmpty()
        val text = extras.getCharSequence(Notification.EXTRA_TEXT)?.toString().orEmpty()
        if (title.isEmpty() && text.isEmpty()) return null

        val app = try {
            packageManager.getApplicationLabel(packageManager.getApplicationInfo(notification.packageName, 0)).toString()
        } catch (_: Exception) {
            notification.packageName
        }

        val reply = replyAction(notification.notification)
        if (reply != null) replies[notification.key] = reply

        return JSONObject()
            .put("app", app)
            .put("title", title)
            .put("text", text)
            .put("time", notification.postTime)
            .put("key", notification.key)
            .put("reply", reply != null)
            .toString()
    }

    companion object {
        @Volatile private var active: NotificationForwarder? = null
        private val replies = ConcurrentHashMap<String, Notification.Action>()

        // Bilgisayardan yazılan yanıt, bildirimin yanıt kutusuna yazılmış gibi uygulamaya gider.
        fun reply(key: String, text: String): Boolean {
            val service = active ?: return false
            if (!Prefs(service).linkedGrants.notifications) return false
            val action = replies[key] ?: return false
            val inputs = action.remoteInputs ?: return false
            val results = Bundle()
            inputs.filter { it.allowFreeFormInput }.forEach { results.putCharSequence(it.resultKey, text) }
            val intent = Intent()
            RemoteInput.addResultsToIntent(inputs, intent, results)
            return try {
                action.actionIntent.send(service, 0, intent)
                true
            } catch (_: PendingIntent.CanceledException) {
                replies.remove(key)
                false
            }
        }

        fun dismiss(key: String) {
            val service = active ?: return
            if (!Prefs(service).linkedGrants.notifications) return
            try {
                service.cancelNotification(key)
            } catch (_: RuntimeException) {
                // Bildirim zaten kalkmış ya da servis kapanmış.
            }
        }

        // Bilgisayara bağlanınca ekranda duran bildirimler de geçmişe girsin. Aynısını bilgisayar ayıklar.
        fun visibleNow(): List<String> {
            val service = active ?: return emptyList()
            if (!Prefs(service).linkedGrants.notifications) return emptyList()
            return try {
                service.activeNotifications.orEmpty().mapNotNull { service.describe(it) }
            } catch (_: RuntimeException) {
                // Servis o sırada Android tarafından kapatılmış olabilir.
                emptyList()
            }
        }

        fun isAllowed(context: Context): Boolean {
            val enabled = Settings.Secure.getString(context.contentResolver, "enabled_notification_listeners").orEmpty()
            return enabled.contains(ComponentName(context, NotificationForwarder::class.java).flattenToString())
        }
    }
}

// Telefon açılınca "Bağlı kal" açıksa bağlantıyı yeniden başlatır.
class BootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action == Intent.ACTION_BOOT_COMPLETED && Prefs(context).keepConnected) {
            CompanionService.start(context)
        }
    }
}

// Başka uygulamalardaki "Paylaş" menüsünden Köprü seçilince dosyayı bilgisayara yollar.
// Bağlantı paylaşılınca bilgisayarda açılır, düz yazı bilgisayarın panosuna gider.
// Paylaşımı başka bir uygulama kendiliğinden de başlatabilir: göndermeden önce hangi bilgisayara ne gideceği gösterilip
// sorulur. Sadece içerik adresleri (content:) kabul edilir; file: adresiyle başka bir uygulama Köprü'nün kendi
// dosyalarını (eşleşme anahtarları dahil) bilgisayara göndertebilirdi.
class ShareReceiverActivity : Activity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val shared = sharedUris(intent)
        val uris = ArrayList(shared.filter { it.scheme == ContentResolver.SCHEME_CONTENT })
        val text = intent.getStringExtra(Intent.EXTRA_TEXT)?.trim().orEmpty()
        val computer = Prefs(this).activeComputer
        if (uris.isEmpty() && text.isEmpty()) {
            // Gönderilecek bir şey yok ya da sadece kabul edilmeyen file: adresleri geldi.
            if (shared.isNotEmpty()) Toast.makeText(this, R.string.share_rejected, Toast.LENGTH_LONG).show()
            finish()
            return
        }
        if (computer == null) {
            Toast.makeText(this, R.string.status_no_pairing, Toast.LENGTH_LONG).show()
            finish()
            return
        }

        val items = if (uris.isNotEmpty()) describe(uris, shared.size - uris.size) else preview(text)
        MaterialAlertDialogBuilder(this)
            .setTitle(R.string.share_confirm_title)
            .setMessage(getString(R.string.share_confirm_message, computer.name, items))
            .setPositiveButton(R.string.share_confirm_send) { _, _ ->
                if (uris.isNotEmpty()) FileTransferService.upload(this, uris) else shareText(applicationContext, text)
            }
            .setNegativeButton(R.string.link_cancel, null)
            .setOnDismissListener { finish() }
            .show()
    }

    // Gönderilecek dosyaların adları; çoksa ilk birkaçı ve kaç tane daha olduğu.
    private fun describe(uris: List<Uri>, rejected: Int): String {
        val names = uris.take(MAX_LISTED).map { "• " + nameOf(it) }.toMutableList()
        if (uris.size > MAX_LISTED) names += getString(R.string.share_confirm_more, uris.size - MAX_LISTED)
        if (rejected > 0) names += getString(R.string.share_some_rejected, rejected)
        return names.joinToString("\n")
    }

    private fun nameOf(uri: Uri): String {
        val fallback = uri.lastPathSegment ?: uri.toString()
        return try {
            contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)?.use { cursor ->
                if (cursor.moveToFirst() && !cursor.isNull(0)) cursor.getString(0) else null
            } ?: fallback
        } catch (_: RuntimeException) {
            // Sağlayıcı adı vermedi ya da izin yok.
            fallback
        }
    }

    private fun preview(text: String): String =
        if (text.length > MAX_PREVIEW) text.take(MAX_PREVIEW).trimEnd() + "…" else text

    private fun shareText(context: Context, text: String) {
        thread(name = "yazi-paylas") {
            val message = try {
                val reply = ControlLink.requestOnce(context, "share-text " + ControlLink.encodeText(text))
                if (reply.optBoolean("ok")) reply.optString("message") else reply.optString("error")
            } catch (_: IOException) {
                context.getString(R.string.share_text_failed)
            }
            Handler(Looper.getMainLooper()).post { Toast.makeText(context, message, Toast.LENGTH_LONG).show() }
        }
    }

    @Suppress("DEPRECATION")
    private fun sharedUris(intent: Intent): List<Uri> = when (intent.action) {
        Intent.ACTION_SEND -> listOfNotNull(intent.getParcelableExtra<Uri>(Intent.EXTRA_STREAM))
        Intent.ACTION_SEND_MULTIPLE -> intent.getParcelableArrayListExtra<Uri>(Intent.EXTRA_STREAM).orEmpty().filterNotNull()
        else -> emptyList()
    }

    private companion object {
        const val MAX_LISTED = 5
        const val MAX_PREVIEW = 300
    }
}

// Kapalı bilgisayarı aynı ağdan açan sihirli paket. BIOS ve ağ kartında Wake-on-LAN açık olmalı.
object WakeOnLan {
    private const val PORT = 9
    private const val MAC_BYTES = 6
    private const val REPEAT = 16

    @Throws(IOException::class)
    fun send(mac: String) {
        val address = ByteArray(MAC_BYTES) { mac.substring(it * 2, it * 2 + 2).toInt(16).toByte() }
        val packet = ByteArray(MAC_BYTES + REPEAT * MAC_BYTES)
        packet.fill(0xFF.toByte(), 0, MAC_BYTES)
        for (i in 0 until REPEAT) address.copyInto(packet, MAC_BYTES + i * MAC_BYTES)

        DatagramSocket().use { socket ->
            socket.broadcast = true
            socket.send(DatagramPacket(packet, packet.size, InetAddress.getByName("255.255.255.255"), PORT))
        }
    }
}
