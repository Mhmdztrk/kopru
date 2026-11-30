package com.muhammed.kopru

import android.annotation.SuppressLint
import android.content.Context
import android.graphics.Bitmap
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.text.InputFilter
import android.text.InputType
import android.util.AttributeSet
import android.view.HapticFeedbackConstants
import android.view.LayoutInflater
import android.view.MotionEvent
import android.view.View
import android.view.inputmethod.EditorInfo
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import androidx.appcompat.app.AppCompatActivity
import com.google.android.material.button.MaterialButton
import com.google.android.material.dialog.MaterialAlertDialogBuilder
import com.google.android.material.textfield.TextInputEditText
import com.google.android.material.textfield.TextInputLayout
import java.io.File
import java.io.IOException
import javax.net.ssl.SSLHandshakeException
import kotlin.concurrent.thread

// Televizyon: Google TV'yi kumanda gibi yönetir (yön tuşları, ses, oynatma, yazı, uygulamalar). Televizyona bir şey
// kurmak gerekmez; telefon bir kez televizyonda çıkan kodla eşleşir. Televizyona Köprü TV kurulup onunla da
// eşleşilirse TV'nin ekranı da üstte görünür (bkz. tv/TASARIM.md). Sadece aynı ev ağında çalışır.
class TvActivity : AppCompatActivity(), ScreenFeed.Listener {

    private lateinit var prefs: Prefs
    private lateinit var picker: View
    private lateinit var list: LinearLayout
    private lateinit var searching: TextView
    private lateinit var panel: View
    private lateinit var status: TextView
    private lateinit var pairCard: View
    private lateinit var pairButton: MaterialButton
    private lateinit var screenCard: View
    private lateinit var screen: ImageView
    private lateinit var screenMessage: View
    private lateinit var screenStatus: TextView
    private lateinit var appPair: MaterialButton
    private lateinit var screenToggle: MaterialButton
    private lateinit var typing: TextInputEditText

    private val main = Handler(Looper.getMainLooper())
    private var discovery: TvDiscovery? = null
    private val found = LinkedHashMap<String, String>()
    private var started = false
    private var showingPicker = false

    private var tv: Tv? = null
    private var remote: TvRemote? = null
    private var remoteState = TvRemote.State.CONNECTING
    private var info: TvRemote.Info? = null
    private var pairing: TvPairing? = null
    private var session = 0

    private var feed: ScreenFeed? = null
    private var screenVisible = true
    private var shareSent = false
    private var openSent = false
    private var connectFailures = 0
    private var rejections = 0
    private var longPressing = false
    private var lastHint = 0L

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_tv)
        applySystemBarInsets(findViewById(R.id.tv_root))
        prefs = Prefs(this)
        setUpHeader(R.string.tv_title, "")
        findViewById<TextView>(R.id.header_subtitle).setCompoundDrawablesRelativeWithIntrinsicBounds(R.drawable.ic_tv, 0, 0, 0)

        picker = findViewById(R.id.tv_picker)
        list = findViewById(R.id.tv_list)
        searching = findViewById(R.id.tv_searching)
        panel = findViewById(R.id.tv_panel)
        status = findViewById(R.id.tv_status)
        pairCard = findViewById(R.id.tv_pair_card)
        pairButton = findViewById(R.id.tv_pair)
        screenCard = findViewById(R.id.tv_screen_card)
        screen = findViewById(R.id.tv_screen)
        screenMessage = findViewById(R.id.tv_screen_message)
        screenStatus = findViewById(R.id.tv_screen_status)
        appPair = findViewById(R.id.tv_app_pair)
        screenToggle = findViewById(R.id.tv_screen_toggle)
        typing = findViewById(R.id.tv_type)

        findViewById<View>(R.id.tv_manual).setOnClickListener { askAddress() }
        findViewById<View>(R.id.tv_change).setOnClickListener { showPicker() }
        pairButton.setOnClickListener { startPairing() }
        appPair.setOnClickListener { requestAppApproval() }
        screenToggle.setOnClickListener {
            screenVisible = !screenVisible
            renderScreen()
        }

        bindKey(R.id.tv_power, TvKeys.POWER)
        bindKey(R.id.tv_home, TvKeys.HOME)
        bindKey(R.id.tv_back, TvKeys.BACK)
        bindKey(R.id.tv_settings, TvKeys.SETTINGS)
        bindKey(R.id.tv_up, TvKeys.UP, repeat = true)
        bindKey(R.id.tv_down, TvKeys.DOWN, repeat = true)
        bindKey(R.id.tv_left, TvKeys.LEFT, repeat = true)
        bindKey(R.id.tv_right, TvKeys.RIGHT, repeat = true)
        bindKey(R.id.tv_volume_down, TvKeys.VOLUME_DOWN, repeat = true)
        bindKey(R.id.tv_volume_up, TvKeys.VOLUME_UP, repeat = true)
        bindKey(R.id.tv_mute, TvKeys.MUTE)
        bindKey(R.id.tv_rewind, TvKeys.REWIND)
        bindKey(R.id.tv_play_pause, TvKeys.PLAY_PAUSE)
        bindKey(R.id.tv_forward, TvKeys.FAST_FORWARD)
        bindOk()
        findViewById<View>(R.id.tv_youtube).setOnClickListener { launch(YOUTUBE) }
        findViewById<View>(R.id.tv_netflix).setOnClickListener { launch(NETFLIX) }
        findViewById<View>(R.id.tv_type_send).setOnClickListener { sendTyping() }
        typing.setOnEditorActionListener { _, action, _ ->
            if (action == EditorInfo.IME_ACTION_SEND) {
                sendTyping()
                true
            } else {
                false
            }
        }

        showingPicker = prefs.activeTv == null
    }

    override fun onStart() {
        super.onStart()
        started = true
        if (showingPicker) showPicker() else showPanel()
    }

    override fun onStop() {
        started = false
        stopSession()
        stopDiscovery()
        closePairing()
        super.onStop()
    }

    // --- Televizyon seçimi ---

    private fun showPicker() {
        stopSession()
        showingPicker = true
        picker.visibility = View.VISIBLE
        panel.visibility = View.GONE
        findViewById<TextView>(R.id.header_subtitle).text = ""
        renderList()
        if (discovery == null) {
            discovery = TvDiscovery(this) { name, host -> onFound(name, host) }.also { it.start() }
        }
    }

    private fun stopDiscovery() {
        discovery?.stop()
        discovery = null
    }

    private fun onFound(name: String, host: String) {
        found[host] = name
        // Televizyonun adresi değiştiyse (yönlendirici yeni adres verdiyse) kayıt aynı adla düzeltilir.
        prefs.tvs.firstOrNull { it.name == name && it.host != host && it.name != it.host }?.let { saved ->
            if (prefs.tvs.none { it.host == host }) prefs.saveTv(saved.copy(host = host))
        }
        renderList()
    }

    private fun renderList() {
        list.removeAllViews()
        val saved = prefs.tvs
        val inflater = LayoutInflater.from(this)
        for (item in saved) {
            addRow(inflater, item.name, item.host, getString(R.string.tv_saved)).apply {
                setOnClickListener { choose(item) }
                setOnLongClickListener {
                    confirmRemove(item)
                    true
                }
            }
        }
        for ((host, name) in found) {
            if (saved.any { it.host == host }) continue
            addRow(inflater, name, host, getString(R.string.tv_found)).setOnClickListener {
                choose(prefs.newTv(name, host))
            }
        }
        searching.visibility = if (found.isEmpty()) View.VISIBLE else View.GONE
    }

    private fun addRow(inflater: LayoutInflater, name: String, host: String, kind: String): View {
        val row = inflater.inflate(R.layout.item_tv, list, false)
        row.findViewById<TextView>(R.id.tv_item_name).text = name
        row.findViewById<TextView>(R.id.tv_item_detail).text = "$host · $kind"
        list.addView(row)
        return row
    }

    private fun choose(item: Tv) {
        prefs.saveTv(item)
        showPanel()
    }

    private fun confirmRemove(item: Tv) {
        MaterialAlertDialogBuilder(this)
            .setTitle(getString(R.string.tv_remove_title, item.name))
            .setPositiveButton(R.string.tv_remove) { _, _ ->
                prefs.removeTv(item.id)
                renderList()
            }
            .setNegativeButton(android.R.string.cancel, null)
            .show()
    }

    private fun askAddress() {
        val input = inputField(getString(R.string.tv_manual_hint), InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_URI)
        MaterialAlertDialogBuilder(this)
            .setTitle(R.string.tv_manual_title)
            .setMessage(R.string.tv_manual_note)
            .setView(input.view)
            .setPositiveButton(android.R.string.ok) { _, _ ->
                val host = input.field.text?.toString()?.trim().orEmpty()
                if (host.isEmpty() || host.any { it.isWhitespace() || it == '/' || it == ':' }) {
                    Toast.makeText(this, R.string.tv_manual_bad, Toast.LENGTH_LONG).show()
                } else {
                    choose(prefs.newTv(found[host] ?: host, host))
                }
            }
            .setNegativeButton(android.R.string.cancel, null)
            .show()
    }

    // --- Seçili televizyon ---

    private fun showPanel() {
        val current = prefs.activeTv ?: return showPicker()
        stopDiscovery()
        showingPicker = false
        tv = current
        picker.visibility = View.GONE
        panel.visibility = View.VISIBLE
        findViewById<TextView>(R.id.header_subtitle).text = current.name
        if (started) startSession(current)
    }

    private fun startSession(current: Tv) {
        stopSession()
        val id = ++session
        pairCard.visibility = View.GONE
        info = null
        showRemoteState(TvRemote.State.CONNECTING)
        renderScreen()
        thread(name = "tv-kimlik") {
            val identity = try {
                identity()
            } catch (_: Exception) {
                null
            }
            runOnUiThread {
                if (id != session || !started) return@runOnUiThread
                if (identity == null) {
                    status.setText(R.string.tv_pair_failed)
                    return@runOnUiThread
                }
                remote = TvRemote(identity, current.host, remoteListener(id)).also { it.start() }
            }
        }
    }

    private fun stopSession() {
        session++
        remote?.stop()
        remote = null
        stopFeed()
    }

    private fun identity() = TvIdentity.load(File(filesDir, IDENTITY_FILE))

    // Kumandanın bildirimleri arka plandan gelir; televizyon değiştiyse eski oturumunkiler yok sayılır.
    private fun remoteListener(id: Int) = object : TvRemote.Listener {
        override fun onRemoteState(state: TvRemote.State) {
            runOnUiThread { if (id == session) showRemoteState(state) }
        }

        override fun onRemoteInfo(info: TvRemote.Info) {
            runOnUiThread {
                if (id != session) return@runOnUiThread
                this@TvActivity.info = info
                renderInfo()
            }
        }
    }

    private fun showRemoteState(state: TvRemote.State) {
        remoteState = state
        pairCard.visibility = if (state == TvRemote.State.NEEDS_PAIRING) View.VISIBLE else View.GONE
        when (state) {
            TvRemote.State.CONNECTING -> if (info == null) status.setText(R.string.tv_connecting)
            TvRemote.State.CONNECTED -> renderInfo()
            TvRemote.State.UNREACHABLE -> status.setText(R.string.tv_unreachable)
            TvRemote.State.NEEDS_PAIRING -> status.text = ""
        }
    }

    private fun renderInfo() {
        val current = info ?: return
        val parts = ArrayList<String>()
        parts += getString(if (current.on) R.string.tv_state_on else R.string.tv_state_standby)
        appLabel(current.app)?.let { parts += it }
        when {
            current.muted -> parts += getString(R.string.tv_muted)
            current.volume >= 0 && current.volumeMax > 0 -> parts += getString(R.string.tv_volume, current.volume, current.volumeMax)
        }
        status.text = parts.joinToString(" · ")
    }

    private fun appLabel(app: String): String? = when (app) {
        "" -> null
        "com.google.android.apps.tv.launcherx", "com.google.android.tvlauncher", "com.google.android.leanbacklauncher" ->
            getString(R.string.tv_home_screen)
        "com.google.android.youtube.tv" -> "YouTube"
        "com.google.android.youtube.tvmusic" -> "YouTube Music"
        "com.netflix.ninja" -> "Netflix"
        "com.amazon.amazonvideo.livingroom" -> "Prime Video"
        "com.disney.disneyplus" -> "Disney+"
        "com.spotify.tv.android" -> "Spotify"
        "com.muhammed.kopru.tv" -> "Köprü TV"
        else -> app
    }

    // --- Kumanda tuşları ---

    // Tek dokunuş tek tuş. Tekrarlı tuşlar basılı tutulunca kısa aralıklarla yeniden gider (ses, yön).
    @SuppressLint("ClickableViewAccessibility")
    private fun bindKey(id: Int, code: Int, repeat: Boolean = false) {
        val button = findViewById<View>(id)
        // Ekran okuyucu ve klavye tıklaması için.
        button.setOnClickListener { press(code) }
        if (!repeat) return
        val again = object : Runnable {
            override fun run() {
                press(code, haptic = false)
                main.postDelayed(this, REPEAT_EVERY_MS)
            }
        }
        button.setOnTouchListener { view, event ->
            when (event.actionMasked) {
                MotionEvent.ACTION_DOWN -> {
                    view.isPressed = true
                    press(code)
                    main.postDelayed(again, REPEAT_AFTER_MS)
                }
                MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                    view.isPressed = false
                    main.removeCallbacks(again)
                }
            }
            true
        }
    }

    // Tamam'a uzun basmak televizyonda uzun basış olur (uygulama seçenekleri gibi).
    @SuppressLint("ClickableViewAccessibility")
    private fun bindOk() {
        val ok = findViewById<View>(R.id.tv_ok)
        ok.setOnClickListener { press(TvKeys.OK) }
        ok.setOnLongClickListener {
            longPressing = remote?.key(TvKeys.OK, TvKeys.START_LONG) == true
            if (longPressing) it.performHapticFeedback(HapticFeedbackConstants.LONG_PRESS) else notConnectedHint()
            true
        }
        ok.setOnTouchListener { _, event ->
            val end = event.actionMasked == MotionEvent.ACTION_UP || event.actionMasked == MotionEvent.ACTION_CANCEL
            if (end && longPressing) {
                longPressing = false
                remote?.key(TvKeys.OK, TvKeys.END_LONG)
            }
            false
        }
    }

    private fun press(code: Int, haptic: Boolean = true) {
        if (remote?.key(code) == true) {
            if (haptic) window.decorView.performHapticFeedback(HapticFeedbackConstants.KEYBOARD_TAP)
        } else {
            notConnectedHint()
        }
    }

    private fun launch(link: String) {
        if (remote?.launch(link) != true) notConnectedHint()
    }

    private fun sendTyping() {
        val text = typing.text?.toString().orEmpty()
        if (text.isEmpty()) return
        if (remote?.text(text) == true) typing.setText("") else notConnectedHint()
    }

    private fun notConnectedHint() {
        val now = System.currentTimeMillis()
        if (now - lastHint < HINT_EVERY_MS) return
        lastHint = now
        val text = if (remoteState == TvRemote.State.NEEDS_PAIRING) R.string.tv_pair_needed else R.string.tv_not_connected
        Toast.makeText(this, text, Toast.LENGTH_SHORT).show()
    }

    // --- Kumanda eşleşmesi: televizyonda kod çıkar, kullanıcı yazar ---

    private fun startPairing() {
        val current = tv ?: return
        closePairing()
        pairButton.isEnabled = false
        status.setText(R.string.tv_pair_starting)
        val id = session
        thread(name = "tv-eslesme") {
            val started = try {
                TvPairing(identity(), current.host, "Köprü (${Build.MODEL})").also { it.start() }
            } catch (_: Exception) {
                null
            }
            runOnUiThread {
                pairButton.isEnabled = true
                if (id != session || isFinishing) {
                    started?.close()
                    return@runOnUiThread
                }
                if (started == null) {
                    status.setText(R.string.tv_pair_failed)
                    return@runOnUiThread
                }
                status.text = ""
                pairing = started
                askPairingCode(null)
            }
        }
    }

    private fun askPairingCode(error: String?) {
        val open = pairing ?: return
        val input = inputField(
            getString(R.string.tv_pair_hint),
            InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_CAP_CHARACTERS or InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS,
        )
        input.field.filters = arrayOf(InputFilter.AllCaps(), InputFilter.LengthFilter(CODE_LENGTH))
        input.layout.error = error
        MaterialAlertDialogBuilder(this)
            .setTitle(R.string.tv_pair_title)
            .setMessage(R.string.tv_pair_message)
            .setView(input.view)
            .setCancelable(false)
            .setPositiveButton(R.string.tv_pair_start) { _, _ -> finishPairing(open, input.field.text?.toString().orEmpty()) }
            .setNegativeButton(android.R.string.cancel) { _, _ -> closePairing() }
            .show()
    }

    private fun finishPairing(open: TvPairing, code: String) {
        if (!TvPairing.isValidCode(code.trim())) {
            askPairingCode(getString(R.string.tv_pair_wrong))
            return
        }
        thread(name = "tv-eslesme-bitir") {
            val result = try {
                open.finish(code)
            } catch (_: IOException) {
                TvPairing.Result.REJECTED
            }
            runOnUiThread {
                if (pairing !== open) return@runOnUiThread
                when (result) {
                    TvPairing.Result.WRONG_CODE -> askPairingCode(getString(R.string.tv_pair_wrong))
                    TvPairing.Result.REJECTED -> {
                        closePairing()
                        status.setText(R.string.tv_pair_rejected)
                    }
                    TvPairing.Result.PAIRED -> {
                        closePairing()
                        Toast.makeText(this, R.string.tv_paired, Toast.LENGTH_SHORT).show()
                        tv?.let { if (started) startSession(it) }
                    }
                }
            }
        }
    }

    private fun closePairing() {
        val open = pairing ?: return
        pairing = null
        thread(name = "tv-eslesme-kapat") { open.close() }
    }

    // --- TV ekranı (Köprü TV) ---

    private fun renderScreen() {
        val current = tv
        screenToggle.setText(if (screenVisible) R.string.tv_screen_hide else R.string.tv_screen_show)
        screenCard.visibility = if (screenVisible) View.VISIBLE else View.GONE
        if (current == null || !screenVisible || !started) {
            stopFeed()
            return
        }
        if (!current.hasApp) {
            stopFeed()
            showScreenMessage(getString(R.string.tv_app_needed), withPair = true)
            return
        }
        if (feed != null) return
        shareSent = false
        openSent = false
        connectFailures = 0
        rejections = 0
        showScreenMessage(getString(R.string.tv_screen_connecting), withPair = false)
        val host = current.host
        val token = current.appToken.orEmpty()
        val fingerprint = current.appFingerprint.orEmpty()
        feed = ScreenFeed(
            this,
            this,
            opener = { TvApp.openScreen(host, token, fingerprint) },
            disabledText = getString(R.string.tv_screen_waiting),
            failedText = getString(R.string.tv_screen_failed),
        ).also { it.start() }
    }

    private fun stopFeed() {
        feed?.stop()
        feed = null
        screen.setImageDrawable(null)
    }

    private fun showScreenMessage(text: String, withPair: Boolean) {
        screenMessage.visibility = View.VISIBLE
        screenStatus.text = text
        appPair.visibility = if (withPair) View.VISIBLE else View.GONE
    }

    override fun onScreenStatus(text: String) {
        showScreenMessage(text, withPair = false)
    }

    override fun onScreenCanvas(bitmap: Bitmap) {
        screen.setImageBitmap(bitmap)
        screenMessage.visibility = View.GONE
        connectFailures = 0
        rejections = 0
    }

    override fun onScreenUpdated() {
        screen.invalidate()
        if (screenMessage.visibility == View.VISIBLE && screen.drawable != null) screenMessage.visibility = View.GONE
    }

    // TV'de ekran paylaşımı kapalı: izin penceresi bir kez televizyonda açtırılır, kullanıcı kumandayla onaylar.
    override fun onScreenDisabled() {
        if (!shareSent) shareSent = remote?.launch(TvApp.LINK_SHARE) == true
        screen.setImageDrawable(null)
        showScreenMessage(getString(if (shareSent) R.string.tv_screen_permission else R.string.tv_screen_waiting), withPair = false)
    }

    override fun onScreenFailed(error: IOException) {
        when (error) {
            is ScreenFeed.RejectedException, is SSLHandshakeException -> {
                // Köprü TV anahtarı tanımadı ya da sertifikası değişti (yeniden kuruldu): yeniden eşleşmek gerekir.
                if (++rejections >= 2) showScreenMessage(getString(R.string.tv_screen_rejected), withPair = true)
            }
            is TvApp.UnreachableException -> {
                connectFailures++
                when {
                    !openSent && remote?.launch(TvApp.LINK_OPEN) == true -> {
                        openSent = true
                        showScreenMessage(getString(R.string.tv_screen_starting), withPair = false)
                    }
                    openSent && connectFailures >= MISSING_AFTER -> showScreenMessage(getString(R.string.tv_screen_missing), withPair = false)
                }
            }
        }
    }

    // Köprü TV'nin ekranında 6 haneli bir sayı görünür. Kumanda bağlıysa Köprü TV televizyonda kendiliğinden açılır.
    private fun askAppCode(error: String?) {
        val current = tv ?: return
        val opened = error == null && remote?.launch(TvApp.LINK_PAIR) == true
        val input = inputField(getString(R.string.tv_app_pair_hint), InputType.TYPE_CLASS_NUMBER)
        input.field.filters = arrayOf(InputFilter.LengthFilter(CODE_LENGTH))
        input.layout.error = error
        val message = if (opened || remoteState == TvRemote.State.CONNECTED) R.string.tv_app_pair_message else R.string.tv_app_pair_message_manual
        MaterialAlertDialogBuilder(this)
            .setTitle(R.string.tv_app_pair_title)
            .setMessage(message)
            .setView(input.view)
            .setPositiveButton(R.string.tv_pair_start) { _, _ -> pairApp(current, input.field.text?.toString().orEmpty().trim()) }
            .setNegativeButton(android.R.string.cancel, null)
            .show()
    }

    private fun pairApp(current: Tv, code: String) {
        if (code.length != CODE_LENGTH || code.any { it !in '0'..'9' }) {
            askAppCode(getString(R.string.tv_app_pair_wrong))
            return
        }
        thread(name = "koprutv-eslesme") {
            val result = try {
                TvApp.pair(current.host, code, Build.MODEL)
            } catch (_: IOException) {
                null
            }
            runOnUiThread {
                if (isFinishing) return@runOnUiThread
                showPairResult(current, result)
            }
        }
    }

    // Kod yazmadan eşleşme: Köprü TV televizyonda açılır, ekranında "İzin ver / Reddet" çıkar; burada aynı sayı görünür.
    // Televizyondaki Köprü TV eskiyse (onayı bilmiyorsa) kod sorulur.
    private fun requestAppApproval() {
        val current = tv ?: return
        // Onay Köprü TV'nin ekranında çıkar: kumanda bağlıysa Köprü TV televizyonda kendiliğinden açılır.
        val opened = remote?.launch(TvApp.LINK_PAIR) == true
        var link: java.io.Closeable? = null
        var cancelled = false
        val dialog = MaterialAlertDialogBuilder(this)
            .setTitle(R.string.tv_app_approve_title)
            .setMessage(R.string.tv_app_approve_connecting)
            .setNegativeButton(R.string.link_cancel, null)
            .create()
        dialog.setOnDismissListener {
            cancelled = true
            // Bağlantı kapanınca Köprü TV'deki onay da kapanır.
            link?.let { open -> thread(name = "koprutv-iptal") { runCatching { open.close() } } }
        }
        dialog.show()

        thread(name = "koprutv-onay") {
            val result = try {
                TvApp.requestApproval(current.host, deviceName()) { code, open ->
                    link = open
                    runOnUiThread {
                        if (!isFinishing) {
                            val message = getString(R.string.tv_app_approve_message, code)
                            dialog.setMessage(if (opened) message else message + "\n\n" + getString(R.string.tv_app_approve_open))
                        }
                    }
                }
            } catch (_: IOException) {
                null
            }
            runOnUiThread {
                if (isFinishing || cancelled) return@runOnUiThread
                dialog.setOnDismissListener(null)
                dialog.dismiss()
                showPairResult(current, result)
            }
        }
    }

    private fun deviceName(): String =
        android.provider.Settings.Global.getString(contentResolver, android.provider.Settings.Global.DEVICE_NAME)
            ?.takeIf { it.isNotBlank() } ?: Build.MODEL

    private fun showPairResult(current: Tv, result: TvApp.PairResult?) {
        when (result) {
            null -> Toast.makeText(this, R.string.tv_app_pair_failed, Toast.LENGTH_LONG).show()
            TvApp.PairResult.WrongCode -> askAppCode(getString(R.string.tv_app_pair_wrong))
            TvApp.PairResult.Locked -> askAppCode(getString(R.string.tv_app_pair_locked))
            TvApp.PairResult.Outdated -> askAppCode(null)
            TvApp.PairResult.Rejected -> Toast.makeText(this, R.string.tv_app_rejected, Toast.LENGTH_LONG).show()
            TvApp.PairResult.Busy -> Toast.makeText(this, R.string.tv_app_busy, Toast.LENGTH_LONG).show()
            is TvApp.PairResult.Paired -> {
                val saved = prefs.saveTv(current.copy(appToken = result.token, appFingerprint = result.fingerprint))
                Toast.makeText(this, R.string.tv_app_paired, Toast.LENGTH_SHORT).show()
                if (tv?.id == saved.id) {
                    tv = saved
                    stopFeed()
                    screenVisible = true
                    renderScreen()
                }
            }
        }
    }

    // Diyaloglardaki tek satırlık alan: kenar boşluklu çerçeve, hata yazısı TextInputLayout'ta.
    private class Input(val view: View, val layout: TextInputLayout, val field: TextInputEditText)

    private fun inputField(hint: String, type: Int): Input {
        val layout = TextInputLayout(this)
        val field = TextInputEditText(layout.context)
        field.inputType = type
        field.maxLines = 1
        field.hint = hint
        layout.addView(field)
        val padding = (20 * resources.displayMetrics.density).toInt()
        val frame = FrameLayout(this)
        frame.setPadding(padding, padding / 2, padding, 0)
        frame.addView(layout)
        return Input(frame, layout, field)
    }

    private companion object {
        const val IDENTITY_FILE = "tv-kimlik.p12"
        const val CODE_LENGTH = 6
        const val REPEAT_AFTER_MS = 400L
        const val REPEAT_EVERY_MS = 110L
        const val HINT_EVERY_MS = 2500L
        const val MISSING_AFTER = 3
        const val YOUTUBE = "https://www.youtube.com"
        const val NETFLIX = "https://www.netflix.com/title"
    }
}

// TV ekranı için 16:9 kutu: genişliğe göre yükseklik.
class AspectFrame @JvmOverloads constructor(context: Context, attrs: AttributeSet? = null) : FrameLayout(context, attrs) {
    override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) {
        val width = MeasureSpec.getSize(widthMeasureSpec)
        val height = width * 9 / 16
        super.onMeasure(widthMeasureSpec, MeasureSpec.makeMeasureSpec(height, MeasureSpec.EXACTLY))
    }
}
