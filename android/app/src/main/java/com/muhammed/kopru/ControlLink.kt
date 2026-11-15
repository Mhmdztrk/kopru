package com.muhammed.kopru

import android.content.Context
import android.os.Handler
import android.os.Looper
import android.util.Base64
import org.json.JSONArray
import org.json.JSONException
import org.json.JSONObject
import java.io.BufferedReader
import java.io.IOException
import java.io.InputStreamReader
import java.util.concurrent.Executors
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.TimeUnit
import kotlin.concurrent.thread

// Bilgisayarla kontrol bağlantısı. Ekran açıkken kalıcıdır, durum bilgisi birkaç saniyede bir yenilenir.
// Tüm ağ işleri tek iş parçacığında sırayla yapılır. Protokol bilgisayardaki ControlProtocol ile aynı olmalı.
class ControlLink(private val context: Context, private val listener: Listener) {

    interface Listener {
        fun onConnection(connected: Boolean, message: String?) = Unit
        fun onActions(actions: JSONArray, shortcuts: JSONArray) = Unit
        fun onStatus(enabled: Boolean, rows: JSONArray, message: String?) = Unit
        fun onMedia(media: JSONObject?, stopSeconds: Int?) = Unit
        fun onResult(ok: Boolean, text: String) = Unit

        // Bilgisayar bildirimleri ekranı için: elimizdeki sürüm. Boşsa ekran bildirim istemiyor, durum istiyor.
        fun notificationsVersion(): String? = null
        fun onNotifications(enabled: Boolean, version: String?, items: JSONArray?, message: String?) = Unit

        // Işıklar ekranı için: durum yerine bu istek sorulur, örneğin "lights".
        fun pollRequest(): String? = null
        fun onPoll(reply: JSONObject) = Unit
    }

    private val main = Handler(Looper.getMainLooper())
    private val executor = Executors.newSingleThreadScheduledExecutor()

    @Volatile private var stopped = false
    @Volatile private var connection: Connection? = null
    private var reader: BufferedReader? = null
    private var actionsLoaded = false

    fun start() {
        executor.scheduleWithFixedDelay({ tick() }, 0, STATUS_INTERVAL_MS, TimeUnit.MILLISECONDS)
    }

    fun stop() {
        stopped = true
        executor.shutdownNow()
        // Kapatma ağ işlemidir ve yanıt bekleyen isteği de serbest bırakır.
        connection?.let { link -> thread(name = "kontrol-kapat") { link.close() } }
    }

    // Otomatik tekrar denenmez: komut bilgisayara ulaşmış olabilir, sessiz gibi işlemler iki kez çalışırdı.
    fun run(id: String) = command("run $id")

    fun open(id: String) = command("open $id")

    // Fare ve klavye: yanıt beklenmez, bağlantı yoksa sessizce atlanır.
    fun send(line: String) {
        try {
            executor.execute {
                val link = connection ?: return@execute
                try {
                    link.output.write((line + "\n").toByteArray(Charsets.UTF_8))
                    link.output.flush()
                } catch (_: IOException) {
                    disconnect()
                }
            }
        } catch (_: RejectedExecutionException) {
            // Ekran kapanıyor.
        }
    }

    fun sendText(text: String) = send("!text " + encodeText(text))

    // Yanıtlı küçük istek. Bağlantı yoksa ya da yanıt alınamazsa onReply çağrılmaz.
    fun ask(line: String, onReply: (JSONObject) -> Unit) {
        try {
            executor.execute {
                if (connection == null) return@execute
                try {
                    val reply = request(line)
                    post { onReply(reply) }
                } catch (_: Exception) {
                    disconnect()
                }
            }
        } catch (_: RejectedExecutionException) {
            // Ekran kapanıyor.
        }
    }

    private fun command(line: String) {
        try {
            executor.execute {
                if (connection == null) {
                    post { listener.onResult(false, context.getString(R.string.control_not_connected)) }
                    return@execute
                }
                try {
                    val reply = request(line)
                    val ok = reply.optBoolean("ok")
                    val text = if (ok) reply.optString("message") else reply.optString("error")
                    post { listener.onResult(ok, text) }
                } catch (_: Exception) {
                    disconnect()
                    post { listener.onResult(false, context.getString(R.string.control_no_reply)) }
                    return@execute
                }
                // Komutun etkisi, örneğin başlayan geri sayım, sıradaki yenilemeyi beklemeden görünsün.
                tick()
            }
        } catch (_: RejectedExecutionException) {
            // Ekran kapanıyor; komut gönderilmedi.
        }
    }

    private fun tick() {
        try {
            ensureConnected()
            listener.notificationsVersion()?.let {
                pollNotifications(it)
                return
            }
            listener.pollRequest()?.let {
                val reply = request(it)
                post {
                    listener.onConnection(true, null)
                    listener.onPoll(reply)
                }
                return
            }
            val status = request("status")
            val enabled = status.optBoolean("enabled")
            if (!enabled) {
                actionsLoaded = false
            } else if (!actionsLoaded) {
                val list = request("list")
                actionsLoaded = true
                rememberComputer(context, list)
                val actions = list.getJSONArray("actions")
                val shortcuts = list.optJSONArray("shortcuts") ?: JSONArray()
                post { listener.onActions(actions, shortcuts) }
            }
            val rows = status.optJSONArray("rows") ?: JSONArray()
            val message = if (status.isNull("message")) null else status.optString("message")
            val media = status.optJSONObject("media")
            val stopSeconds = if (status.isNull("mediaStopIn")) null else status.optInt("mediaStopIn")
            post {
                listener.onConnection(true, null)
                listener.onStatus(enabled, rows, message)
                listener.onMedia(media, stopSeconds)
            }
        } catch (e: NoPairing) {
            disconnect()
            post { listener.onConnection(false, context.getString(e.messageId)) }
        } catch (_: Exception) {
            // Zamanlanmış görev hata atarsa bir daha çalışmaz; bağlantı bir sonraki turda yeniden denenir.
            disconnect()
            post { listener.onConnection(false, context.getString(R.string.control_disconnected)) }
        }
    }

    private fun pollNotifications(known: String) {
        val reply = request("notifications $known")
        val version = if (reply.isNull("version")) null else reply.optString("version")
        val items = reply.optJSONArray("items")
        val message = if (reply.isNull("message")) null else reply.optString("message")
        post {
            listener.onConnection(true, null)
            listener.onNotifications(reply.optBoolean("enabled"), version, items, message)
        }
    }

    private fun ensureConnected() {
        if (connection != null) return

        val prefs = Prefs(context)
        if (prefs.mode == LinkMode.BLUETOOTH && prefs.deviceAddress == null) throw NoPairing(R.string.status_no_computer)
        if (prefs.mode != LinkMode.BLUETOOTH && prefs.pairing == null) throw NoPairing(R.string.status_no_pairing)

        val link = Links.open(context, prefs, Links.CONTROL_STREAM, Links.CONTROL_SERVICE, READ_TIMEOUT_MS)
        connection = link
        reader = BufferedReader(InputStreamReader(link.input, Charsets.UTF_8))
    }

    private fun request(line: String): JSONObject {
        val link = connection ?: throw IOException("Bağlantı yok")
        link.output.write((line + "\n").toByteArray(Charsets.UTF_8))
        link.output.flush()
        val reply = reader?.readLine() ?: throw IOException("Bağlantı kapandı")
        try {
            return JSONObject(reply)
        } catch (e: JSONException) {
            throw IOException("Geçersiz yanıt", e)
        }
    }

    private fun disconnect() {
        connection?.close()
        connection = null
        reader = null
        actionsLoaded = false
    }

    private fun post(action: () -> Unit) {
        main.post { if (!stopped) action() }
    }

    private class NoPairing(val messageId: Int) : Exception()

    companion object {
        private const val STATUS_INTERVAL_MS = 3000L
        private const val READ_TIMEOUT_MS = 8000

        fun encodeText(text: String): String =
            Base64.encodeToString(text.toByteArray(Charsets.UTF_8), Base64.NO_WRAP)

        // Bilgisayarın adı, ağdan açmak için gereken adres, tünel adresi ve ışık denetleyicisi bağlanınca öğrenilir.
        // Eski sürüm bunları bilmez, ondan "lights" gelmez ve menü gizli kalır.
        fun rememberComputer(context: Context, list: JSONObject) {
            val prefs = Prefs(context)
            prefs.learn(
                if (list.isNull("name")) null else list.optString("name"),
                if (list.isNull("mac")) null else list.optString("mac"),
            )
            if (list.has("remote")) prefs.learnRemote(list.optString("remote").ifBlank { null })
            prefs.learnFeatures(list.optBoolean("lights"))
        }

        // Tek seferlik istek: pano gibi seyrek işler için. Arka plan iş parçacığından çağrılmalı.
        @Throws(IOException::class)
        fun requestOnce(context: Context, line: String): JSONObject {
            val prefs = Prefs(context)
            Links.open(context, prefs, Links.CONTROL_STREAM, Links.CONTROL_SERVICE, READ_TIMEOUT_MS).use { link ->
                link.output.write((line + "\n").toByteArray(Charsets.UTF_8))
                link.output.flush()
                val reply = BufferedReader(InputStreamReader(link.input, Charsets.UTF_8)).readLine()
                    ?: throw IOException("Bağlantı kapandı")
                try {
                    return JSONObject(reply)
                } catch (e: JSONException) {
                    throw IOException("Geçersiz yanıt", e)
                }
            }
        }

        // Tek seferlik yanıtsız komut. Bilgisayarın okuması için bağlantı kısa süre açık tutulur.
        @Throws(IOException::class)
        fun sendOnce(context: Context, line: String) {
            val prefs = Prefs(context)
            Links.open(context, prefs, Links.CONTROL_STREAM, Links.CONTROL_SERVICE, READ_TIMEOUT_MS).use { link ->
                link.output.write((line + "\n").toByteArray(Charsets.UTF_8))
                link.output.flush()
                Thread.sleep(SEND_ONCE_LINGER_MS)
            }
        }

        private const val SEND_ONCE_LINGER_MS = 300L
    }
}
