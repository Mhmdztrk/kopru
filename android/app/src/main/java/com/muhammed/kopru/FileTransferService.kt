package com.muhammed.kopru

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.graphics.drawable.Icon
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.os.IBinder
import android.os.StatFs
import android.os.SystemClock
import android.provider.DocumentsContract
import android.provider.MediaStore
import android.provider.OpenableColumns
import android.util.Base64
import java.io.File
import java.io.FileNotFoundException
import java.io.FileOutputStream
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.util.concurrent.Executors
import kotlin.concurrent.thread
import org.json.JSONObject

// Dosya alışverişi. Akış biçimi bilgisayardaki FileBridge ile aynı olmalı.
// Sadece Wi-Fi ya da USB ile çalışır; Bluetooth dosya için çok yavaş kalır.
class FileTransferService : Service() {

    private val executor = Executors.newSingleThreadExecutor()
    @Volatile private var active = 0
    @Volatile private var link: Connection? = null
    @Volatile private var cancelled = false

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        // Bildirimdeki İptal: süren aktarımın bağlantısı kapanır, sıradakiler de gönderilmez.
        if (intent?.action == ACTION_CANCEL) {
            if (active == 0) {
                stopSelf()
            } else {
                cancelled = true
                link?.let { current -> thread(name = "aktarim-iptal") { current.close() } }
            }
            return START_NOT_STICKY
        }

        goForeground(getString(R.string.file_working))
        if (active++ == 0) cancelled = false

        val action = intent?.action
        val uris = uploadUris(intent)
        val id = intent?.getStringExtra(EXTRA_ID)
        val name = intent?.getStringExtra(EXTRA_NAME)
        val size = intent?.getLongExtra(EXTRA_SIZE, 0) ?: 0
        val folder = intent?.getStringExtra(EXTRA_FOLDER)
        val path = intent?.getStringExtra(EXTRA_PATH)

        executor.execute {
            val outcome = try {
                when {
                    cancelled -> Outcome(getString(R.string.file_cancelled))
                    action == ACTION_DOWNLOAD && id != null && name != null && folder != null ->
                        downloadToShared(id, name, size, folder, path ?: name)
                    action == ACTION_DOWNLOAD && id != null && name != null -> download(id, name, size)
                    else -> Outcome(uris.joinToString("\n") { upload(it) })
                }
            } catch (e: IOException) {
                Outcome(if (cancelled) getString(R.string.file_cancelled) else e.message ?: getString(R.string.file_failed))
            }
            notifyResult(outcome)
            if (--active == 0) stopSelf()
        }
        return START_NOT_STICKY
    }

    override fun onDestroy() {
        executor.shutdown()
        super.onDestroy()
    }

    @Suppress("DEPRECATION")
    private fun uploadUris(intent: Intent?): List<Uri> =
        intent?.getParcelableArrayListExtra<Uri>(EXTRA_URIS).orEmpty()

    private fun upload(uri: Uri): String {
        val (name, size) = describe(uri)
        val prefs = Prefs(this)
        val input = contentResolver.openInputStream(uri) ?: throw IOException(getString(R.string.file_failed))

        input.use { source ->
            Links.openPaired(prefs, Links.FILE_STREAM).use { link ->
                this.link = link
                val encoded = Base64.encodeToString(name.toByteArray(Charsets.UTF_8), Base64.NO_WRAP)
                link.output.write("put $encoded $size\n".toByteArray(Charsets.UTF_8))
                val meter = Meter(name, size, outgoing = true)
                val buffer = ByteArray(BUFFER_BYTES)
                while (true) {
                    val read = source.read(buffer)
                    if (read < 0) break
                    link.output.write(buffer, 0, read)
                    meter.add(read)
                }
                link.output.flush()
                return reply(readLine(link.input)) { getString(R.string.file_sent, name) }
            }
        }
    }

    // Aktarımın sonucu. Telefona dosya geldiyse bildirime dokununca o dosya açılır.
    private data class Outcome(val text: String, val file: Uri? = null, val name: String? = null)

    private fun download(id: String, name: String, size: Long): Outcome {
        val file = fetch(id, name, size, Prefs(this).downloadFolder) { PhoneFiles.create(this, name) }
        return Outcome(getString(R.string.file_received, name, folderLabel(this)), file, name)
    }

    // Bilgisayarın paylaşılan klasöre attığı dosya. Sonuç bilgisayara da bildirilir: oradaki pencere klasörü
    // yeniler ya da hatayı gösterir. İzin kapalıysa bilgisayara hiç bağlanılmaz.
    private fun downloadToShared(id: String, name: String, size: Long, folder: String, path: String): Outcome {
        fun report(error: String?) {
            val json = JSONObject().put("folder", folder).put("name", name)
            if (error != null) json.put("error", error)
            CompanionService.send("files-saved", json.toString())
        }
        val file = try {
            if (!SharedFolder.writable(this)) throw IOException(getString(R.string.folder_share_write_off))
            fetch(id, name, size, Prefs(this).linkedGrants.folder) { SharedFolder.create(this, folder, path) }
        } catch (e: IOException) {
            if (!cancelled) report(e.message ?: getString(R.string.file_failed))
            throw e
        }
        report(null)
        val label = SharedFolder.label(Prefs(this).linkedGrants.folder).orEmpty()
        return Outcome(getString(R.string.folder_share_saved, name, label), file, name)
    }

    // Bilgisayardan "get <kimlik>" ile dosyayı alır ve kaydedilen dosyanın adresini döndürür.
    // Bilgisayar reddederse nedeni hata olarak döner. tree: hedef klasör (boşsa varsayılan yer), boş yer ona göre ölçülür.
    private fun fetch(id: String, name: String, size: Long, tree: String?, create: () -> PhoneFiles.SavedFile): Uri? {
        Links.openPaired(Prefs(this), Links.FILE_STREAM).use { link ->
            this.link = link
            link.output.write("get $id\n".toByteArray(Charsets.UTF_8))
            link.output.flush()

            val line = readLine(link.input)
            if (!line.startsWith("ok ")) throw IOException(reply(line) { getString(R.string.file_failed) })

            val length = line.substring(3).trim().toLongOrNull() ?: size
            if (length < 0) throw IOException(getString(R.string.file_failed))
            ensureSpace(length, tree)
            val file = create()
            val meter = Meter(name, length, outgoing = false)
            try {
                file.output.use { copyExactly(link.input, it, length, meter) }
            } catch (e: IOException) {
                file.discard()
                throw e
            }
            return file.uri
        }
    }

    // Telefonda yer yoksa dosya hiç alınmaz: bilgisayarın bildirdiği boyut, hedef bölümdeki boş yerden en az
    // FREE_SPACE_MARGIN az olmalı. Telefon dolup başka uygulamalar çalışamaz hale gelmesin.
    private fun ensureSpace(length: Long, tree: String?) {
        val free = PhoneFiles.freeBytes(this, tree)
        if (length > free - FREE_SPACE_MARGIN) {
            throw IOException(getString(R.string.file_no_space, size(length), size(maxOf(free, 0L))))
        }
    }

    private inline fun reply(line: String, success: () -> String): String = when {
        line.startsWith("ok") -> success()
        line.startsWith("err ") -> String(Base64.decode(line.substring(4), Base64.DEFAULT), Charsets.UTF_8)
        else -> getString(R.string.file_failed)
    }

    private fun copyExactly(input: InputStream, output: OutputStream, length: Long, meter: Meter) {
        val buffer = ByteArray(BUFFER_BYTES)
        var remaining = length
        while (remaining > 0) {
            val read = input.read(buffer, 0, minOf(buffer.size.toLong(), remaining).toInt())
            if (read < 0) throw IOException(getString(R.string.file_failed))
            output.write(buffer, 0, read)
            remaining -= read
            meter.add(read)
        }
    }

    // Süren aktarımın bildirimi: çubuk, yüzde, boyut, hız, kalan süre ve sırada bekleyen dosyalar. Android sık
    // yenilenen bildirimi yavaşlattığı için yarım saniyede bir güncellenir; uygulama açıksa Paylaş sayfasında da görünür.
    private inner class Meter(private val name: String, private val total: Long, private val outgoing: Boolean) {
        private var done = 0L
        private var shownAt = 0L
        private var sampleAt = SystemClock.elapsedRealtime()
        private var sampleDone = 0L
        private var speed = 0.0

        init {
            show()
        }

        fun add(bytes: Int) {
            done += bytes
            val now = SystemClock.elapsedRealtime()
            if (now - sampleAt >= SPEED_SAMPLE_MS) {
                val current = (done - sampleDone) * 1000.0 / (now - sampleAt)
                speed = if (speed == 0.0) current else speed * 0.6 + current * 0.4
                sampleAt = now
                sampleDone = done
            }
            if (now - shownAt >= UPDATE_MS) show()
        }

        private fun show() {
            shownAt = SystemClock.elapsedRealtime()
            val title = getString(if (outgoing) R.string.file_sending else R.string.file_receiving, name)
            val percent = if (total > 0) (done * 100 / total).toInt().coerceIn(0, 100) else 0
            val parts = mutableListOf<String>()
            if (total > 0) parts += getString(R.string.file_percent, percent)
            parts += if (total > 0) "${size(done)} / ${size(total)}" else size(done)
            if (speed > 0) {
                parts += getString(R.string.file_speed, size(speed.toLong()))
                if (total > done) parts += getString(R.string.file_remaining, duration((total - done) / speed))
            }
            val waiting = active - 1
            if (waiting > 0) parts += getString(R.string.file_queued, waiting)
            val text = parts.joinToString(" · ")
            getSystemService(NotificationManager::class.java)
                .notify(NOTIFICATION_ID, buildNotification(text, ongoing = true, title = title, percent = if (total > 0) percent else -1))
            FileBus.progress("$title\n$text")
        }
    }

    private fun size(bytes: Long): String = when {
        bytes >= 1L shl 30 -> String.format(TURKISH, "%.2f GB", bytes / (1L shl 30).toDouble())
        bytes >= 1L shl 20 -> String.format(TURKISH, "%.1f MB", bytes / (1L shl 20).toDouble())
        bytes >= 1L shl 10 -> String.format(TURKISH, "%.0f KB", bytes / 1024.0)
        else -> getString(R.string.file_bytes, bytes)
    }

    private fun duration(seconds: Double): String {
        val total = kotlin.math.ceil(seconds).toLong()
        return when {
            total < 60 -> getString(R.string.time_seconds, maxOf(1L, total))
            total < 3600 -> getString(R.string.time_minutes, total / 60, total % 60)
            else -> getString(R.string.time_hours, total / 3600, total % 3600 / 60)
        }
    }

    private fun readLine(input: InputStream): String {
        val bytes = java.io.ByteArrayOutputStream()
        while (true) {
            val value = input.read()
            if (value < 0 || value == '\n'.code) break
            bytes.write(value)
        }
        return bytes.toString(Charsets.UTF_8.name())
    }

    private fun describe(uri: Uri): Pair<String, Long> {
        var name = uri.lastPathSegment ?: "dosya"
        var size = -1L
        contentResolver.query(uri, null, null, null, null)?.use { cursor ->
            if (cursor.moveToFirst()) {
                val nameColumn = cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                val sizeColumn = cursor.getColumnIndex(OpenableColumns.SIZE)
                if (nameColumn >= 0) name = cursor.getString(nameColumn) ?: name
                if (sizeColumn >= 0 && !cursor.isNull(sizeColumn)) size = cursor.getLong(sizeColumn)
            }
        }
        if (size < 0) throw IOException(getString(R.string.file_failed))
        return name to size
    }

    private fun goForeground(text: String) {
        val notification = buildNotification(text, ongoing = true)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            startForeground(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC)
        } else {
            startForeground(NOTIFICATION_ID, notification)
        }
    }

    // Gelen dosyanın bildirimi dosyayı açar; her dosyanın kendi bildirimi kalır. Diğer sonuçlar Paylaş sayfasını açar.
    private fun notifyResult(outcome: Outcome) {
        FileBus.report(outcome.text)
        val view = outcome.file?.let { viewIntent(it, outcome.name.orEmpty()) }
        val notification = buildNotification(outcome.text, ongoing = false, open = view)
        val manager = getSystemService(NotificationManager::class.java)
        if (view != null) manager.notify(outcome.file.toString(), RESULT_NOTIFICATION, notification)
        else manager.notify(RESULT_NOTIFICATION, notification)
    }

    // Dosyayı açabilecek bir uygulama yoksa null: bildirim o zaman Paylaş sayfasını açar.
    private fun viewIntent(file: Uri, name: String): PendingIntent? {
        val extension = name.substringAfterLast('.', "").lowercase(java.util.Locale.ROOT)
        val type = android.webkit.MimeTypeMap.getSingleton().getMimeTypeFromExtension(extension) ?: "*/*"
        val intent = Intent(Intent.ACTION_VIEW)
            .setDataAndType(file, type)
            .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK)
        if (intent.resolveActivity(packageManager) == null) return null
        return PendingIntent.getActivity(this, file.hashCode(), intent, PendingIntent.FLAG_IMMUTABLE)
    }

    // percent: 0-100 ilerleme çubuğu, -1 boyu bilinmeyen (dönen) çubuk, null çubuksuz.
    private fun buildNotification(
        text: String,
        ongoing: Boolean,
        title: String = getString(R.string.app_name),
        percent: Int? = null,
        open: PendingIntent? = null,
    ): Notification {
        getSystemService(NotificationManager::class.java).createNotificationChannel(
            NotificationChannel(CHANNEL_ID, getString(R.string.file_channel), NotificationManager.IMPORTANCE_LOW),
        )
        val builder = Notification.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_brand)
            .setContentTitle(title)
            .setContentText(text)
            .setStyle(Notification.BigTextStyle().bigText(text))
            .setOngoing(ongoing)
            .setOnlyAlertOnce(true)
            .setContentIntent(open ?: Pages.open(this, Pages.SHARE))
            .setAutoCancel(!ongoing)
        if (open != null) {
            builder.addAction(Notification.Action.Builder(Icon.createWithResource(this, R.drawable.ic_brand), getString(R.string.file_open), open).build())
        }
        if (percent != null) builder.setProgress(100, maxOf(percent, 0), percent < 0)
        if (ongoing) {
            val cancel = PendingIntent.getService(
                this, 9, Intent(this, FileTransferService::class.java).setAction(ACTION_CANCEL), PendingIntent.FLAG_IMMUTABLE,
            )
            builder.addAction(
                Notification.Action.Builder(Icon.createWithResource(this, R.drawable.ic_brand), getString(R.string.pair_cancel), cancel).build(),
            )
        }
        return builder.build()
    }

    companion object {
        const val ACTION_DOWNLOAD = "com.muhammed.kopru.FILE_DOWNLOAD"
        private const val ACTION_CANCEL = "com.muhammed.kopru.FILE_CANCEL"
        const val EXTRA_ID = "id"
        const val EXTRA_NAME = "name"
        const val EXTRA_SIZE = "size"
        const val EXTRA_FOLDER = "folder"
        const val EXTRA_PATH = "path"
        private const val EXTRA_URIS = "uris"

        private const val BUFFER_BYTES = 256 * 1024
        private const val CHANNEL_ID = "dosya"
        private const val NOTIFICATION_ID = 7
        private const val RESULT_NOTIFICATION = 8
        private const val UPDATE_MS = 500L
        private const val SPEED_SAMPLE_MS = 1000L
        private const val FREE_SPACE_MARGIN = 200L shl 20
        private val TURKISH = java.util.Locale.forLanguageTag("tr-TR")

        // Kullanıcıya gösterilecek klasör adı, örneğin Download/Köprü.
        fun folderLabel(context: Context): String {
            val tree = Prefs(context).downloadFolder ?: return context.getString(R.string.folder_default)
            val id = DocumentsContract.getTreeDocumentId(Uri.parse(tree))
            return id.substringAfter(':').ifEmpty { id }
        }

        fun upload(context: Context, uris: ArrayList<Uri>) {
            val intent = Intent(context, FileTransferService::class.java)
                .putParcelableArrayListExtra(EXTRA_URIS, uris)
                .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
            context.startForegroundService(intent)
        }
    }
}

// Telefona kaydedilen dosyalar: bilgisayardan gelenler ve ekran görüntüleri. Ayarlar'da seçilen klasöre gider.
object PhoneFiles {
    // Yazılmakta olan dosya. Aktarım yarıda kalırsa silinir, klasörde açılmayan dosya kalmaz.
    // uri: kaydedilen dosya, bildirime dokununca açılır. Eski Android'deki uygulama klasöründe null (başka uygulama okuyamaz).
    class SavedFile(val output: OutputStream, val uri: Uri? = null, private val remove: () -> Unit) {
        fun discard() {
            try {
                output.close()
            } catch (_: IOException) {
                // Bağlantı koptuğu için zaten kapanmış olabilir.
            }
            try {
                remove()
            } catch (_: IOException) {
                // Silinemedi; kullanıcı klasörden siler.
            } catch (_: RuntimeException) {
                // Klasörün erişimi kalkmış olabilir.
            }
        }
    }

    fun open(context: Context, name: String): OutputStream = create(context, name).output

    // Hedef klasörün bulunduğu bölümdeki boş yer. tree boşsa varsayılan yer (İndirilenler, ana depolama). Bölümü
    // bulunamayan klasörde (başka bir uygulamanın sağladığı klasör) ana depolama ölçülür.
    fun freeBytes(context: Context, tree: String?): Long {
        val folder = tree?.let { volumeOf(context, Uri.parse(it)) } ?: context.getExternalFilesDir(null) ?: context.filesDir
        return try {
            StatFs(folder.path).availableBytes
        } catch (_: IllegalArgumentException) {
            StatFs(context.filesDir.path).availableBytes
        }
    }

    // Telefonun kendi depolamasındaki belge ağacının bölümü: kimlik "primary:..." ana depolama, "1234-ABCD:..." SD kart.
    // Uygulamanın o bölümdeki kendi klasörü bulunur; aynı bölümde olduğu için boş yer aynıdır.
    private fun volumeOf(context: Context, tree: Uri): File? {
        if (tree.authority != EXTERNAL_STORAGE_DOCUMENTS) return null
        val volume = try {
            DocumentsContract.getTreeDocumentId(tree).substringBefore(':')
        } catch (_: IllegalArgumentException) {
            return null
        }
        if (volume == PRIMARY_VOLUME) return context.getExternalFilesDir(null)
        return context.getExternalFilesDirs(null).filterNotNull().firstOrNull { it.path.contains("/$volume/") }
    }

    private const val EXTERNAL_STORAGE_DOCUMENTS = "com.android.externalstorage.documents"
    private const val PRIMARY_VOLUME = "primary"

    fun create(context: Context, name: String): SavedFile {
        Prefs(context).downloadFolder?.let { return createInChosenFolder(context, Uri.parse(it), name) }

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            val values = ContentValues().apply {
                put(MediaStore.Downloads.DISPLAY_NAME, name)
                put(MediaStore.Downloads.RELATIVE_PATH, "${Environment.DIRECTORY_DOWNLOADS}/${context.getString(R.string.app_name)}")
            }
            val resolver = context.contentResolver
            val uri = resolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)
                ?: throw IOException(context.getString(R.string.file_failed))
            val output = resolver.openOutputStream(uri) ?: throw IOException(context.getString(R.string.file_failed))
            return SavedFile(output, uri) { resolver.delete(uri, null, null) }
        }
        // Eski Android'de izinsiz yazılabilen yer uygulamanın kendi klasörü.
        val folder = context.getExternalFilesDir(Environment.DIRECTORY_DOWNLOADS) ?: context.filesDir
        val file = File(folder, File(name).name)
        return SavedFile(FileOutputStream(file)) { file.delete() }
    }

    // Klasör silinmiş ya da erişimi kaldırılmış olabilir. Dosya başka yere sessizce gitmesin, kullanıcı görsün.
    private fun createInChosenFolder(context: Context, tree: Uri, name: String): SavedFile {
        val resolver = context.contentResolver
        val file = try {
            val folder = DocumentsContract.buildDocumentUriUsingTree(tree, DocumentsContract.getTreeDocumentId(tree))
            DocumentsContract.createDocument(resolver, folder, "application/octet-stream", File(name).name)
        } catch (_: FileNotFoundException) {
            null
        } catch (_: RuntimeException) {
            null
        } ?: throw IOException(context.getString(R.string.file_folder_failed))
        val output = resolver.openOutputStream(file) ?: throw IOException(context.getString(R.string.file_folder_failed))
        return SavedFile(output, file) { DocumentsContract.deleteDocument(resolver, file) }
    }
}

object FileBus {
    private val main = android.os.Handler(android.os.Looper.getMainLooper())

    var onResult: ((String) -> Unit)? = null

    // Süren aktarım: Paylaş sayfasındaki sonuç satırında gösterilir.
    var onProgress: ((String) -> Unit)? = null

    fun report(text: String) {
        main.post { onResult?.invoke(text) }
    }

    fun progress(text: String) {
        main.post { onProgress?.invoke(text) }
    }
}
