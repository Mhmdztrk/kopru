package com.muhammed.kopru

import android.annotation.SuppressLint
import android.app.ActivityManager
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.BroadcastReceiver
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.ServiceInfo
import android.graphics.drawable.Icon
import android.media.AudioAttributes
import android.media.MediaPlayer
import android.media.RingtoneManager
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.Uri
import android.os.BatteryManager
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.VibrationEffect
import android.os.Vibrator
import android.os.VibratorManager
import android.telephony.TelephonyManager
import android.util.Base64
import org.json.JSONException
import org.json.JSONObject
import java.io.BufferedReader
import java.io.IOException
import java.io.InputStreamReader
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import kotlin.concurrent.thread

// Telefonla bilgisayar arasındaki sürekli bağlantı. Program açılınca kendiliğinden bağlanır.
// Telefon durumunu ve bildirimleri yollar; bilgisayardan çaldırma, pano ve dosya bilgisi alır.
// Satır protokolü: "<komut> <base64 içerik>" (bilgisayardaki CompanionHub ile aynı olmalı).
class CompanionService : Service() {

    private val main = Handler(Looper.getMainLooper())

    @Volatile private var running = false
    @Volatile private var connection: Connection? = null
    @Volatile private var reconnectNow = false
    @Volatile private var connectedAt = 0L
    private val callReceiver = PhoneData.CallReceiver()
    private val stateLock = Any()
    private var worker: Thread? = null
    private var player: MediaPlayer? = null

    // Bilgisayara art arda ulaşılamayınca bekleme uzar (evden çıkınca pil boşa gitmesin); bağlanınca sıfırlanır.
    @Volatile private var failures = 0
    @Volatile private var waiting = false

    // Ağ değişince (eve gelip Wi-Fi'ye bağlanınca) uzun beklemenin sonu beklenmez, hemen denenir.
    private val networkWatch = object : ConnectivityManager.NetworkCallback() {
        override fun onAvailable(network: Network) {
            if (waiting) worker?.interrupt()
        }
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_STOP -> {
                Prefs(this).keepConnected = false
                stopSelf()
                return START_NOT_STICKY
            }
            ACTION_STOP_RING -> {
                stopRinging()
                return START_STICKY
            }
            // Uygulama açıldı: bağlanmayı bekliyorsa beklemeden dener, kurulu bağlantıya dokunmaz.
            ACTION_WAKE -> if (worker != null) {
                failures = 0
                if (waiting) worker?.interrupt()
                return START_STICKY
            }
            // Bilgisayar ya da yol değişti. Servis çalışmıyorsa aşağıda normal başlatılır.
            ACTION_RECONNECT -> if (worker != null) {
                reconnectNow = true
                failures = 0
                CompanionBus.setFailed(false)
                connection?.let { link -> thread(name = "baglanti-kapat") { link.close() } }
                worker?.interrupt()
                return START_STICKY
            }
        }

        goForeground()
        if (worker == null) {
            running = true
            worker = thread(name = "bagli-kal") { connectLoop() }
            getSystemService(ConnectivityManager::class.java).registerDefaultNetworkCallback(networkWatch)
            // Arama durumu: ayarlarda kapalıysa ya da izin yoksa yayın gelmez ya da yok sayılır. Yayını sistem gönderir;
            // başka uygulamalar bu alıcıya sahte arama bildiremesin.
            val filter = IntentFilter(TelephonyManager.ACTION_PHONE_STATE_CHANGED)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                registerReceiver(callReceiver, filter, RECEIVER_NOT_EXPORTED)
            } else {
                registerReceiver(callReceiver, filter)
            }
        }
        return START_STICKY
    }

    override fun onDestroy() {
        synchronized(stateLock) { running = false }
        if (worker != null) {
            unregisterReceiver(callReceiver)
            getSystemService(ConnectivityManager::class.java).unregisterNetworkCallback(networkWatch)
        }
        connection?.let { link -> thread(name = "baglanti-kapat") { link.close() } }
        worker?.interrupt()
        stopRinging()
        CompanionBus.setConnected(false)
        CompanionBus.setFailed(false)
        super.onDestroy()
    }

    private fun goForeground() {
        val manager = getSystemService(NotificationManager::class.java)
        manager.createNotificationChannel(
            NotificationChannel(CHANNEL_ID, getString(R.string.companion_channel), NotificationManager.IMPORTANCE_MIN),
        )
        manager.createNotificationChannel(
            NotificationChannel(CONNECTED_CHANNEL, getString(R.string.companion_connected_channel), NotificationManager.IMPORTANCE_LOW),
        )
        val notification = stateNotification(CompanionBus.connected)

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            startForeground(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE)
        } else {
            startForeground(NOTIFICATION_ID, notification)
        }
    }

    // Bağlıyken bildirim durum çubuğunda simgesiyle durur, bilgisayarı, yolu ve bağlı kalınan süreyi gösterir.
    // Bağlantı beklenirken en alt sırada sessizce durur. Düğmesi "Bağlı kal"ı kapatır, uygulamadan yeniden açılır.
    private fun stateNotification(connected: Boolean): Notification {
        val open = Pages.open(this, Pages.LINK)
        val stop = PendingIntent.getService(
            this, 8, Intent(this, CompanionService::class.java).setAction(ACTION_STOP), PendingIntent.FLAG_IMMUTABLE,
        )
        val stopLabel = getString(if (connected) R.string.companion_disconnect else R.string.stop)
        val builder = if (connected) {
            val prefs = Prefs(this)
            val mode = getString(
                when (prefs.mode) {
                    LinkMode.BLUETOOTH -> R.string.mode_bluetooth
                    LinkMode.WIFI -> R.string.mode_wifi
                    LinkMode.USB -> R.string.mode_usb
                    LinkMode.INTERNET -> R.string.mode_internet
                },
            )
            Notification.Builder(this, CONNECTED_CHANNEL)
                .setContentTitle(getString(R.string.companion_connected_title))
                .setContentText(getString(R.string.companion_connected_text, prefs.activeComputer?.name.orEmpty(), mode))
                .setWhen(connectedAt)
                .setShowWhen(true)
                .setUsesChronometer(true)
        } else {
            Notification.Builder(this, CHANNEL_ID)
                .setContentTitle(getString(R.string.app_name))
                .setContentText(getString(R.string.companion_notification))
        }
        return builder
            .setSmallIcon(R.drawable.ic_brand)
            .setContentIntent(open)
            .setOngoing(true)
            .addAction(Notification.Action.Builder(Icon.createWithResource(this, R.drawable.ic_brand), stopLabel, stop).build())
            .build()
    }

    // Servis kapanırken iş parçacığından gelen güncelleme, kapanan servisin yerine silinmeyen bir bildirim bırakmasın.
    private fun showState(connected: Boolean) = synchronized(stateLock) {
        if (running) getSystemService(NotificationManager::class.java).notify(NOTIFICATION_ID, stateNotification(connected))
    }

    private fun connectLoop() {
        val prefs = Prefs(this)
        while (running) {
            reconnectNow = false
            Thread.interrupted()
            try {
                val target = prefs.activeComputer?.id
                val mode = prefs.mode
                val link = Links.open(this, prefs, Links.COMPANION_STREAM, Links.COMPANION_SERVICE)
                connection = link
                // Bağlanırken bilgisayar ya da yol değiştiyse eskisine bağlı kalınmasın.
                if (prefs.activeComputer?.id != target || prefs.mode != mode) continue
                // Telefonun verisi bu bilgisayarın izinlerine göre gider (bkz. Prefs.linkedGrants).
                CompanionBus.computerId = target
                CompanionBus.setConnected(true)
                failures = 0
                connectedAt = System.currentTimeMillis()
                showState(true)
                onConnected(prefs)
                session(link)
            } catch (_: InterruptedException) {
                // Bilgisayar ya da yol değişti, aşağıda beklemeden yeniden denenir.
            } catch (_: Exception) {
                // Bilgisayar kapalı ya da program açık değil: az sonra yeniden denenir.
                if (running && !reconnectNow) {
                    CompanionBus.setFailed(true)
                    failures++
                }
            } finally {
                connection?.close()
                connection = null
                if (CompanionBus.connected) showState(false)
                CompanionBus.setConnected(false)
                CompanionBus.computerId = null
            }

            if (running && !reconnectNow) {
                try {
                    waiting = true
                    Thread.sleep(retryDelay())
                } catch (_: InterruptedException) {
                    // Bilgisayar, yol ya da ağ değişti: beklemeden yeniden denenir. Servis kapanıyorsa döngü zaten biter.
                } finally {
                    waiting = false
                }
            }
        }
    }

    // 10 sn, 20 sn, 40 sn… en çok 5 dakika. Bağlantı yeni koptuysa (bilgisayar yeniden başlıyor olabilir) kısa bekler.
    private fun retryDelay(): Long =
        if (failures <= 1) RETRY_DELAY_MS else minOf(RETRY_DELAY_MS shl minOf(failures - 1, 5), MAX_RETRY_DELAY_MS)

    private fun onConnected(prefs: Prefs) {
        // Bilgisayar telefonda o an çalanı da görsün.
        main.post { PhoneMedia.report(force = true) }
        thread(name = "adres-ogren", isDaemon = true) {
            try {
                ControlLink.rememberComputer(this, ControlLink.requestOnce(this, "list"))
                CompanionBus.refresh()
                // Bilgisayarın adı değişmiş olabilir.
                if (CompanionBus.connected) showState(true)
            } catch (_: IOException) {
                // Bir sonraki bağlantıda yeniden denenir.
            }
        }

        if (!prefs.autoMic || MicBus.isWorking) return
        if (MicControl.missingPermissions(this).isNotEmpty()) return

        // Uygulama ekranda değilken Android mikrofon servisini reddediyor, servis de uygulamayı kapatıyordu.
        // Bu yüzden o durumda hiç denenmez, bildirimle sorulur.
        val state = ActivityManager.RunningAppProcessInfo()
        ActivityManager.getMyMemoryState(state)
        if (state.importance != ActivityManager.RunningAppProcessInfo.IMPORTANCE_FOREGROUND) {
            postStartMicNotification()
            return
        }

        main.post {
            try {
                MicControl.start(this)
            } catch (_: IllegalStateException) {
                MicBus.status(MicPhase.IDLE, null)
                postStartMicNotification()
            }
        }
    }

    private fun postStartMicNotification() {
        val manager = getSystemService(NotificationManager::class.java)
        val start = PendingIntent.getActivity(
            this, 5, Intent(this, ToggleActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK), PendingIntent.FLAG_IMMUTABLE,
        )
        manager.createNotificationChannel(
            NotificationChannel(ALERT_CHANNEL, getString(R.string.companion_alerts), NotificationManager.IMPORTANCE_DEFAULT),
        )
        manager.notify(
            START_MIC_NOTIFICATION,
            Notification.Builder(this, ALERT_CHANNEL)
                .setSmallIcon(R.drawable.ic_brand)
                .setContentTitle(getString(R.string.companion_connected))
                .setContentText(getString(R.string.companion_start_mic))
                .setContentIntent(start)
                .addAction(
                    Notification.Action.Builder(Icon.createWithResource(this, R.drawable.ic_brand), getString(R.string.companion_mic_button), start).build(),
                )
                .setAutoCancel(true)
                .setOnlyAlertOnce(true)
                .build(),
        )
    }

    // Tek okuyucu ve tek yazıcı: gönderilecekler kuyruktan sırayla yazılır.
    private fun session(link: Connection) {
        val reader = BufferedReader(InputStreamReader(link.input, Charsets.UTF_8))
        val readerThread = thread(name = "bagli-kal-okuyucu", isDaemon = true) {
            try {
                while (true) {
                    val line = reader.readLine() ?: break
                    // Bozuk ya da beklenmeyen bir ileti servisi düşürmesin: o ileti atlanır.
                    try {
                        handleLine(line)
                    } catch (_: JSONException) {
                        // Bozuk JSON.
                    } catch (_: RuntimeException) {
                        // Beklenmeyen içerik.
                    }
                }
            } catch (_: IOException) {
                // Bağlantı koptu.
            }
            link.close()
        }

        pending.clear()
        NotificationForwarder.visibleNow().forEach { writeLine(link, "notify", it) }

        var nextStatus = 0L
        while (running && readerThread.isAlive) {
            val now = System.currentTimeMillis()
            if (now >= nextStatus) {
                nextStatus = now + STATUS_INTERVAL_MS
                writeLine(link, "status", phoneStatus().toString())
            }
            val queued = pending.poll(QUEUE_WAIT_MS, TimeUnit.MILLISECONDS) ?: continue
            writeLine(link, queued.first, queued.second)
        }
    }

    private fun writeLine(link: Connection, command: String, payload: String) {
        val encoded = Base64.encodeToString(payload.toByteArray(Charsets.UTF_8), Base64.NO_WRAP)
        link.output.write("$command $encoded\n".toByteArray(Charsets.UTF_8))
        link.output.flush()
    }

    private fun handleLine(line: String) {
        val space = line.indexOf(' ')
        val command = if (space < 0) line else line.substring(0, space)
        val payload = if (space < 0) "" else try {
            String(Base64.decode(line.substring(space + 1), Base64.DEFAULT), Charsets.UTF_8)
        } catch (_: IllegalArgumentException) {
            return
        }

        when (command) {
            "ring" -> onMain { startRinging() }
            "ring-stop" -> onMain { stopRinging() }
            // Bilgisayarın panosu ancak "Panoyu bilgisayarla eşitle" açıksa telefona geçer.
            "clip" -> if (Prefs(this).autoClipboard) {
                onMain {
                    ClipboardSync.fromComputer = payload
                    setClipboard(payload)
                }
            }
            "url" -> showLink(payload)
            "media" -> onMain { PhoneMedia.control(payload) }
            "reply" -> {
                val json = try {
                    JSONObject(payload)
                } catch (_: JSONException) {
                    return
                }
                NotificationForwarder.reply(json.optString("key"), json.optString("text"))
            }
            "dismiss" -> NotificationForwarder.dismiss(payload)
            "input" -> RemoteInputService.handle(payload)
            "files-list", "files-get" -> thread(name = "telefon-dosyalari", isDaemon = true) {
                send(command, SharedFolder.answer(this, command, payload))
            }
            "sms-threads", "sms-thread", "sms-send", "contacts" -> thread(name = "telefon-verisi", isDaemon = true) {
                PhoneData.answer(this, command, payload)?.let { send(command, it) }
            }
            "volume" -> payload.toIntOrNull()?.let { value -> onMain { PhoneMedia.setVolume(this, value) } }
            "file" -> offerFile(payload)
            "pcnotify" -> showComputerNotification(payload)
        }
    }

    // Bilgisayardan gelen iletinin ana iş parçacığındaki işi. Hata verirse (örneğin Rahatsız Etmeyin'de ses düzeyi
    // değiştirilemeyebilir) o iş atlanır, servis çalışmaya devam eder.
    private fun onMain(work: () -> Unit) {
        main.post {
            try {
                work()
            } catch (_: RuntimeException) {
                // Bu ileti yapılamadı.
            }
        }
    }

    private fun showComputerNotification(payload: String) {
        val json = try {
            JSONObject(payload)
        } catch (_: JSONException) {
            return
        }

        val manager = getSystemService(NotificationManager::class.java)
        manager.createNotificationChannel(
            NotificationChannel(PC_NOTIFY_CHANNEL, getString(R.string.pc_notify_channel), NotificationManager.IMPORTANCE_DEFAULT),
        )
        val open = PendingIntent.getActivity(
            this, 7, Intent(this, PcNotificationsActivity::class.java), PendingIntent.FLAG_IMMUTABLE,
        )
        val text = json.optString("text")
        // Bu bildirim bilgisayara geri gitmez: NotificationForwarder kendi uygulamamızınkileri atlar.
        manager.notify(
            json.optString("key"),
            PC_NOTIFY_ID,
            Notification.Builder(this, PC_NOTIFY_CHANNEL)
                .setSmallIcon(R.drawable.ic_brand)
                .setContentTitle(json.optString("title"))
                .setContentText(text)
                .setSubText(json.optString("app"))
                .setStyle(Notification.BigTextStyle().bigText(text))
                .setContentIntent(open)
                .setAutoCancel(true)
                .build(),
        )
    }

    // Arka plandaki uygulama tarayıcıyı kendiliğinden açamıyor: bağlantı bildirim olarak gelir, dokununca açılır.
    // Sadece web adresleri kabul edilir.
    private fun showLink(url: String) {
        val uri = Uri.parse(url)
        if (uri.scheme != "http" && uri.scheme != "https") return

        val manager = getSystemService(NotificationManager::class.java)
        manager.createNotificationChannel(
            NotificationChannel(ALERT_CHANNEL, getString(R.string.companion_alerts), NotificationManager.IMPORTANCE_DEFAULT),
        )
        val open = PendingIntent.getActivity(
            this, 10, Intent(Intent.ACTION_VIEW, uri).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK), PendingIntent.FLAG_IMMUTABLE,
        )
        manager.notify(
            url,
            LINK_NOTIFICATION,
            Notification.Builder(this, ALERT_CHANNEL)
                .setSmallIcon(R.drawable.ic_brand)
                .setContentTitle(getString(R.string.link_title))
                .setContentText(url)
                .setContentIntent(open)
                .addAction(Notification.Action.Builder(Icon.createWithResource(this, R.drawable.ic_brand), getString(R.string.link_open), open).build())
                .setAutoCancel(true)
                .build(),
        )
    }

    private fun setClipboard(text: String) {
        val clipboard = getSystemService(ClipboardManager::class.java)
        clipboard.setPrimaryClip(ClipData.newPlainText(getString(R.string.app_name), text))
    }

    private fun offerFile(payload: String) {
        val intent = try {
            val json = JSONObject(payload)
            val offer = Intent(this, FileTransferService::class.java)
                .setAction(FileTransferService.ACTION_DOWNLOAD)
                .putExtra(FileTransferService.EXTRA_ID, json.getString("id"))
                .putExtra(FileTransferService.EXTRA_NAME, json.getString("name"))
                .putExtra(FileTransferService.EXTRA_SIZE, json.getLong("size"))
            // Bilgisayardaki "Telefonun dosyaları" penceresine bırakılan dosya: paylaşılan klasöre gider.
            if (json.has("folder")) {
                offer.putExtra(FileTransferService.EXTRA_FOLDER, json.getString("folder"))
                    .putExtra(FileTransferService.EXTRA_PATH, json.optString("path").ifEmpty { json.getString("name") })
            }
            offer
        } catch (_: JSONException) {
            // Eksik ya da bozuk dosya bilgisi: dosya bilgisayarda kalır.
            return
        }
        main.post {
            try {
                startForegroundService(intent)
            } catch (_: IllegalStateException) {
                // Android izin vermediyse dosya bilgisayarda kalır; kullanıcı yeniden gönderebilir.
            }
        }
    }

    // Sessiz moddayken de duyulsun diye alarm sesi kanalı kullanılır. Ses açılamazsa telefon yine titrer.
    private fun startRinging() {
        if (player != null) return
        val tone = RingtoneManager.getDefaultUri(RingtoneManager.TYPE_ALARM)
            ?: RingtoneManager.getDefaultUri(RingtoneManager.TYPE_RINGTONE)
        val sound = MediaPlayer()
        player = sound
        try {
            sound.setAudioAttributes(AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_ALARM).build())
            sound.setDataSource(this, tone)
            sound.isLooping = true
            sound.prepare()
            sound.start()
        } catch (_: IOException) {
            // Zil sesi dosyası açılamadı.
        } catch (_: RuntimeException) {
            // Zil sesi yok ya da oynatıcı başlamadı.
        }
        vibrator().vibrate(VibrationEffect.createWaveform(longArrayOf(0, 600, 400), 0))

        val manager = getSystemService(NotificationManager::class.java)
        manager.createNotificationChannel(
            NotificationChannel(ALERT_CHANNEL, getString(R.string.companion_alerts), NotificationManager.IMPORTANCE_DEFAULT),
        )
        val stop = PendingIntent.getService(
            this, 6, Intent(this, CompanionService::class.java).setAction(ACTION_STOP_RING), PendingIntent.FLAG_IMMUTABLE,
        )
        manager.notify(
            RING_NOTIFICATION,
            Notification.Builder(this, ALERT_CHANNEL)
                .setSmallIcon(R.drawable.ic_brand)
                .setContentTitle(getString(R.string.ring_title))
                .setContentText(getString(R.string.ring_text))
                .setContentIntent(stop)
                .addAction(Notification.Action.Builder(Icon.createWithResource(this, R.drawable.ic_brand), getString(R.string.stop), stop).build())
                .setAutoCancel(true)
                .build(),
        )
        main.postDelayed({ stopRinging() }, MAX_RING_MS)
    }

    private fun stopRinging() {
        player?.run {
            try {
                stop()
            } catch (_: IllegalStateException) {
                // Hiç başlamamıştı.
            }
            release()
        }
        player = null
        vibrator().cancel()
        getSystemService(NotificationManager::class.java).cancel(RING_NOTIFICATION)
    }

    private fun vibrator(): Vibrator =
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            getSystemService(VibratorManager::class.java).defaultVibrator
        } else {
            @Suppress("DEPRECATION")
            getSystemService(Context.VIBRATOR_SERVICE) as Vibrator
        }

    @SuppressLint("MissingPermission")
    private fun phoneStatus(): JSONObject {
        val battery = registerReceiver(null as BroadcastReceiver?, IntentFilter(Intent.ACTION_BATTERY_CHANGED))
        val level = battery?.getIntExtra(BatteryManager.EXTRA_LEVEL, -1) ?: -1
        val scale = battery?.getIntExtra(BatteryManager.EXTRA_SCALE, 100) ?: 100
        val plugged = (battery?.getIntExtra(BatteryManager.EXTRA_PLUGGED, 0) ?: 0) != 0

        val connectivity = getSystemService(ConnectivityManager::class.java)
        val capabilities = connectivity.getNetworkCapabilities(connectivity.activeNetwork)
        val network = when {
            capabilities == null -> getString(R.string.network_none)
            capabilities.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) -> getString(R.string.mode_wifi)
            capabilities.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR) -> getString(R.string.network_mobile)
            else -> getString(R.string.network_other)
        }

        val signal = try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                getSystemService(TelephonyManager::class.java).signalStrength?.level ?: -1
            } else {
                -1
            }
        } catch (_: SecurityException) {
            -1
        }

        return JSONObject()
            .put("battery", if (level >= 0 && scale > 0) level * 100 / scale else 0)
            .put("charging", plugged)
            .put("network", network)
            .put("signal", signal)
    }

    companion object {
        const val ACTION_STOP = "com.muhammed.kopru.COMPANION_STOP"
        const val ACTION_STOP_RING = "com.muhammed.kopru.RING_STOP"
        private const val ACTION_RECONNECT = "com.muhammed.kopru.COMPANION_RECONNECT"
        private const val ACTION_WAKE = "com.muhammed.kopru.COMPANION_WAKE"

        private const val CHANNEL_ID = "bagli-kal"
        private const val CONNECTED_CHANNEL = "bagli"
        private const val ALERT_CHANNEL = "uyarilar"
        private const val PC_NOTIFY_CHANNEL = "bilgisayar-bildirimleri"
        private const val PC_NOTIFY_ID = 9
        private const val LINK_NOTIFICATION = 10
        private const val NOTIFICATION_ID = 4
        private const val RING_NOTIFICATION = 5
        private const val START_MIC_NOTIFICATION = 6
        private const val RETRY_DELAY_MS = 10_000L
        private const val MAX_RETRY_DELAY_MS = 5 * 60_000L
        private const val STATUS_INTERVAL_MS = 30_000L
        private const val QUEUE_WAIT_MS = 1000L
        private const val MAX_RING_MS = 60_000L

        private val pending = LinkedBlockingQueue<Pair<String, String>>(64)

        // Bildirim servisi gibi başka parçalar buradan gönderir. Bağlı değilse kuyruk taşmadan atılır.
        fun send(command: String, payload: String) {
            if (CompanionBus.connected) pending.offer(command to payload)
        }

        fun start(context: Context) {
            context.startForegroundService(Intent(context, CompanionService::class.java))
        }

        fun stop(context: Context) {
            context.startService(Intent(context, CompanionService::class.java).setAction(ACTION_STOP))
        }

        // Uygulama öne gelince: bilgisayara bağlı değilse uzun beklemenin sonu beklenmez.
        fun wake(context: Context) {
            if (Prefs(context).keepConnected && !CompanionBus.connected) {
                context.startService(Intent(context, CompanionService::class.java).setAction(ACTION_WAKE))
            }
        }

        fun reconnect(context: Context) {
            if (Prefs(context).keepConnected) {
                context.startService(Intent(context, CompanionService::class.java).setAction(ACTION_RECONNECT))
            }
        }
    }
}

object CompanionBus {
    private val main = Handler(Looper.getMainLooper())

    @Volatile var connected = false
        private set

    // Sürekli bağlantının açık olduğu bilgisayar; bağlı değilken null.
    @Volatile var computerId: String? = null

    // Son deneme başarısız oldu, az sonra yeniden denenecek.
    @Volatile var failed = false
        private set

    var onChange: (() -> Unit)? = null

    fun setConnected(value: Boolean) {
        connected = value
        if (value) failed = false
        refresh()
    }

    fun setFailed(value: Boolean) {
        failed = value
        refresh()
    }

    fun refresh() {
        main.post { onChange?.invoke() }
    }
}
