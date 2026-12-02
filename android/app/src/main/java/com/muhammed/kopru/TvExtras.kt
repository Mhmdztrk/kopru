package com.muhammed.kopru

import android.app.Activity
import android.graphics.BitmapFactory
import android.text.format.DateUtils
import android.text.format.Formatter
import android.util.Base64
import android.view.Gravity
import android.view.View
import android.view.inputmethod.EditorInfo
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import com.google.android.material.button.MaterialButton
import com.google.android.material.slider.Slider
import com.google.android.material.textfield.TextInputEditText
import org.json.JSONObject
import java.io.IOException
import kotlin.concurrent.thread

// Televizyon ekranının alt bölümü: televizyonda yapılabilen diğer her şey. İki yoldan gider:
// - Kumanda bağlantısı (TvRemote): tuşlar ve koprutv:// bağlantıları (uygulama ve ayar ekranı açma, bkz. Köprü TV LinkActivity).
// - Köprü TV'nin komut bağlantısı (TvApp.command, TCMD): uygulama listesi, ses düzeyi, sistem eylemleri, televizyon bilgisi.
class TvExtras(private val activity: Activity, private val host: Host) {

    interface Host {
        // Kumanda bağlıysa tuş gider; değilse kullanıcıya söylenir.
        fun key(code: Int)

        // Kumanda bağlıysa televizyonda bağlantı açtırır.
        fun launch(link: String): Boolean

        // Köprü TV ile ekranda onaylanarak eşleşir (bkz. TvActivity.requestAppApproval).
        fun approveApp()
        fun notConnected()
    }

    private class App(val packageName: String, val name: String)

    private val needsApp = activity.findViewById<TextView>(R.id.tvx_needs_app)
    private val pairButton = activity.findViewById<MaterialButton>(R.id.tvx_pair)
    private val appsStatus = activity.findViewById<TextView>(R.id.tvx_apps_status)
    private val appsBox = activity.findViewById<LinearLayout>(R.id.tvx_apps)
    private val volume = activity.findViewById<Slider>(R.id.tvx_volume)
    private val volumeValue = activity.findViewById<TextView>(R.id.tvx_volume_value)
    private val systemStatus = activity.findViewById<TextView>(R.id.tvx_system_status)
    private val link = activity.findViewById<TextInputEditText>(R.id.tvx_link)
    private val info = activity.findViewById<TextView>(R.id.tvx_info)
    private val density = activity.resources.displayMetrics.density

    private var tv: Tv? = null
    private var generation = 0
    private var apps: List<App> = emptyList()
    private var draggingVolume = false

    init {
        pairButton.setOnClickListener { host.approveApp() }
        activity.findViewById<View>(R.id.tvx_apps_refresh).setOnClickListener { loadApps() }
        activity.findViewById<View>(R.id.tvx_info_refresh).setOnClickListener { loadInfo() }
        activity.findViewById<View>(R.id.tvx_link_open).setOnClickListener { openLink() }
        link.setOnEditorActionListener { _, action, _ ->
            if (action == EditorInfo.IME_ACTION_GO) {
                openLink()
                true
            } else {
                false
            }
        }
        volume.addOnSliderTouchListener(object : Slider.OnSliderTouchListener {
            override fun onStartTrackingTouch(slider: Slider) {
                draggingVolume = true
            }

            override fun onStopTrackingTouch(slider: Slider) {
                draggingVolume = false
                setVolume(slider.value.toInt())
            }
        })
        volume.addOnChangeListener { _, value, _ -> volumeValue.text = value.toInt().toString() }

        buttons(
            R.id.tvx_system,
            listOf(
                Button(R.string.tvx_recents) { action("recents") },
                Button(R.string.tvx_notifications) { action("notifications") },
                Button(R.string.tvx_quick_settings) { action("quick-settings") },
                Button(R.string.tvx_power_menu) { action("power") },
                Button(R.string.tvx_screenshot) { action("screenshot") },
                Button(R.string.tvx_sleep) { host.key(KEY_SLEEP) },
            ),
        )
        buttons(
            R.id.tvx_settings,
            listOf("wifi" to R.string.tvx_wifi, "bluetooth" to R.string.tvx_bluetooth, "sound" to R.string.tvx_sound,
                "display" to R.string.tvx_display, "apps" to R.string.tvx_apps_settings, "storage" to R.string.tvx_storage,
                "date" to R.string.tvx_date, "accessibility" to R.string.tvx_accessibility, "all" to R.string.tvx_all_settings)
                .map { (page, label) -> Button(label) { if (!host.launch("koprutv://settings/$page")) host.notConnected() } },
        )
        val keys = listOf(
            Button(R.string.tvx_channel_up) { host.key(KEY_CHANNEL_UP) },
            Button(R.string.tvx_channel_down) { host.key(KEY_CHANNEL_DOWN) },
            Button(R.string.tvx_input) { host.key(KEY_TV_INPUT) },
            Button(R.string.tvx_guide) { host.key(KEY_GUIDE) },
            Button(R.string.tvx_info_key) { host.key(KEY_INFO) },
            Button(R.string.tvx_captions) { host.key(KEY_CAPTIONS) },
            Button(R.string.tvx_menu) { host.key(KEY_MENU) },
            Button(R.string.tvx_previous) { host.key(KEY_PREVIOUS) },
            Button(R.string.tvx_next) { host.key(KEY_NEXT) },
            Button(R.string.tvx_stop) { host.key(KEY_STOP) },
            Button(R.string.tvx_red) { host.key(KEY_RED) },
            Button(R.string.tvx_green) { host.key(KEY_GREEN) },
            Button(R.string.tvx_yellow) { host.key(KEY_YELLOW) },
            Button(R.string.tvx_blue) { host.key(KEY_BLUE) },
        ) + (1..9).map { digit -> Button(text = digit.toString()) { host.key(KEY_0 + digit) } } +
            Button(text = "0") { host.key(KEY_0) }
        buttons(R.id.tvx_keys, keys)
    }

    private class Button(val label: Int = 0, val text: String? = null, val onClick: () -> Unit)

    // Düğmeler üçerli satırlara dizilir.
    private fun buttons(containerId: Int, list: List<Button>) {
        val container = activity.findViewById<LinearLayout>(containerId)
        list.chunked(COLUMNS).forEach { row ->
            val line = LinearLayout(activity).apply { orientation = LinearLayout.HORIZONTAL }
            row.forEach { item ->
                val button = MaterialButton(activity, null, com.google.android.material.R.attr.materialButtonOutlinedStyle)
                button.text = item.text ?: activity.getString(item.label)
                button.maxLines = 2
                button.setPadding(dp(4), 0, dp(4), 0)
                button.setOnClickListener { item.onClick() }
                line.addView(button, LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f).apply {
                    marginStart = dp(4)
                    marginEnd = dp(4)
                })
            }
            repeat(COLUMNS - row.size) {
                line.addView(View(activity), LinearLayout.LayoutParams(0, 0, 1f).apply {
                    marginStart = dp(4)
                    marginEnd = dp(4)
                })
            }
            container.addView(line)
        }
    }

    // Televizyon seçildi ya da Köprü TV ile eşleşildi: listeler yeniden yüklenir.
    fun bind(current: Tv?) {
        tv = current
        generation++
        val paired = current?.hasApp == true
        needsApp.visibility = if (paired) View.GONE else View.VISIBLE
        pairButton.visibility = if (paired) View.GONE else View.VISIBLE
        if (!paired) {
            apps = emptyList()
            appsBox.removeAllViews()
            appsStatus.setText(R.string.tvx_needs_app_short)
            info.setText(R.string.tvx_needs_app_short)
            return
        }
        loadApps()
        loadInfo()
    }

    // Uygulamanın görünen adı; liste yüklenmediyse null.
    fun appName(packageName: String): String? = apps.firstOrNull { it.packageName == packageName }?.name

    // Kumanda ses düzeyinin değiştiğini bildirdi. Kumandanın ölçeği televizyonun ses akışınınkiyle aynı olmayabilir:
    // kaydırıcı Köprü TV'nin bildirdiği düzeyi gösterir, bu yüzden oradan yeniden okunur.
    fun onRemoteVolumeChanged() {
        if (!draggingVolume) readVolume()
    }

    private fun readVolume() {
        ask("volume", onError = { }) { answer -> showVolume(answer.optInt("level", -1), answer.optInt("max")) }
    }

    private fun showVolume(level: Int, max: Int) {
        if (draggingVolume || level < 0 || max <= 0) return
        // Kaydırıcı, değer aralık dışında kalırsa hata verir: önce sıfıra, sonra yeni aralığa.
        volume.value = 0f
        volume.valueTo = max.toFloat()
        volume.value = level.coerceIn(0, max).toFloat()
    }

    // Köprü TV'ye komut gider, cevap ana iş parçacığında işlenir. Televizyon değiştiyse eski cevap yok sayılır.
    private fun ask(line: String, onError: (String) -> Unit, onAnswer: (JSONObject) -> Unit) {
        val current = tv?.takeIf { it.hasApp } ?: return onError(activity.getString(R.string.tvx_needs_app_short))
        val id = generation
        thread(name = "koprutv-komut") {
            val result = try {
                Result.success(TvApp.command(current.host, current.appToken.orEmpty(), current.appFingerprint.orEmpty(), line))
            } catch (e: IOException) {
                Result.failure(e)
            }
            activity.runOnUiThread {
                if (id != generation || activity.isFinishing) return@runOnUiThread
                result.onSuccess { answer ->
                    if (answer.has("error")) onError(answer.getString("error")) else onAnswer(answer)
                }.onFailure { error ->
                    onError(
                        activity.getString(
                            when (error) {
                                is TvApp.OutdatedException -> R.string.tvx_outdated
                                is TvApp.UnreachableException -> R.string.tvx_unreachable
                                is javax.net.ssl.SSLHandshakeException -> R.string.tv_mouse_rejected
                                else -> R.string.tvx_failed
                            },
                        ),
                    )
                }
            }
        }
    }

    private fun loadApps() {
        appsStatus.setText(R.string.tvx_loading)
        ask("apps", onError = { appsStatus.text = it }) { answer ->
            val list = answer.getJSONArray("apps")
            appsBox.removeAllViews()
            val loaded = ArrayList<App>()
            val tiles = (0 until list.length()).map { list.getJSONObject(it) }
            tiles.chunked(COLUMNS).forEach { row ->
                val line = LinearLayout(activity).apply { orientation = LinearLayout.HORIZONTAL }
                row.forEach { item ->
                    val app = App(item.getString("package"), item.getString("name"))
                    loaded += app
                    line.addView(tile(app, item.optString("image")), LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f))
                }
                repeat(COLUMNS - row.size) { line.addView(View(activity), LinearLayout.LayoutParams(0, 0, 1f)) }
                appsBox.addView(line)
            }
            apps = loaded
            appsStatus.text = if (loaded.isEmpty()) activity.getString(R.string.tvx_apps_none) else ""
            appsStatus.visibility = if (loaded.isEmpty()) View.VISIBLE else View.GONE
        }
        appsStatus.visibility = View.VISIBLE
    }

    private fun tile(app: App, image: String): View {
        val box = LinearLayout(activity).apply {
            orientation = LinearLayout.VERTICAL
            gravity = Gravity.CENTER_HORIZONTAL
            setPadding(dp(4), dp(6), dp(4), dp(6))
            isClickable = true
            isFocusable = true
            contentDescription = app.name
            val ripple = android.util.TypedValue()
            activity.theme.resolveAttribute(android.R.attr.selectableItemBackground, ripple, true)
            setBackgroundResource(ripple.resourceId)
            setOnClickListener { openApp(app) }
        }
        val picture = ImageView(activity).apply {
            scaleType = ImageView.ScaleType.FIT_CENTER
            importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
            try {
                val bytes = Base64.decode(image, Base64.DEFAULT)
                setImageBitmap(BitmapFactory.decodeByteArray(bytes, 0, bytes.size))
            } catch (_: IllegalArgumentException) {
                setImageResource(R.drawable.ic_tv)
            }
        }
        box.addView(picture, LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, dp(TILE_HEIGHT_DP)))
        box.addView(TextView(activity).apply {
            text = app.name
            gravity = Gravity.CENTER
            maxLines = 2
            textSize = 12f
        })
        return box
    }

    // Kumanda bağlıysa Köprü TV'nin bağlantısıyla açılır (her zaman çalışır); değilse Köprü TV'den istenir.
    private fun openApp(app: App) {
        if (host.launch("koprutv://app/${app.packageName}")) return
        ask("open ${app.packageName}", onError = { toast(it) }) { }
    }

    private fun setVolume(level: Int) {
        ask("volume $level", onError = { toast(it) }) { answer -> showVolume(answer.optInt("level", -1), answer.optInt("max")) }
    }

    private fun action(name: String) {
        systemStatus.visibility = View.GONE
        ask("action $name", onError = {
            systemStatus.text = it
            systemStatus.visibility = View.VISIBLE
        }) { }
    }

    private fun openLink() {
        val text = link.text?.toString()?.trim().orEmpty()
        if (text.isEmpty()) return
        val address = if (text.startsWith("http://") || text.startsWith("https://")) text else "https://$text"
        if (host.launch(address)) link.setText("") else host.notConnected()
    }

    private fun loadInfo() {
        info.setText(R.string.tvx_loading)
        ask("info", onError = { info.text = it }) { answer ->
            fun size(key: String) = Formatter.formatShortFileSize(activity, answer.optLong(key))
            val lines = listOfNotNull(
                activity.getString(R.string.tvx_info_name, answer.optString("name")),
                activity.getString(R.string.tvx_info_model, answer.optString("model")),
                activity.getString(R.string.tvx_info_android, answer.optString("android")),
                answer.optString("address").takeIf { it.isNotEmpty() && it != "null" }?.let { activity.getString(R.string.tvx_info_address, it) },
                answer.optInt("width").takeIf { it > 0 }?.let { activity.getString(R.string.tvx_info_resolution, it, answer.optInt("height")) },
                activity.getString(R.string.tvx_info_uptime, DateUtils.formatElapsedTime(answer.optLong("uptime") / 1000)),
                activity.getString(R.string.tvx_info_storage, size("storageFree"), size("storageTotal")),
                activity.getString(R.string.tvx_info_memory, size("memoryFree"), size("memoryTotal")),
                activity.getString(R.string.tvx_info_app, answer.optString("app")),
                activity.getString(if (answer.optBoolean("pointer")) R.string.tvx_info_pointer_on else R.string.tvx_info_pointer_off),
                activity.getString(if (answer.optBoolean("sharing")) R.string.tvx_info_sharing_on else R.string.tvx_info_sharing_off),
            )
            info.text = lines.joinToString("\n")
        }
        readVolume()
    }

    private fun toast(text: String) = Toast.makeText(activity, text, Toast.LENGTH_LONG).show()

    private fun dp(value: Int) = (value * density).toInt()

    private companion object {
        const val COLUMNS = 3
        const val TILE_HEIGHT_DP = 56

        // Android tuş kodları (kumanda bağlantısıyla gider).
        const val KEY_0 = 7
        const val KEY_MENU = 82
        const val KEY_STOP = 86
        const val KEY_NEXT = 87
        const val KEY_PREVIOUS = 88
        const val KEY_INFO = 165
        const val KEY_CHANNEL_UP = 166
        const val KEY_CHANNEL_DOWN = 167
        const val KEY_GUIDE = 172
        const val KEY_CAPTIONS = 175
        const val KEY_TV_INPUT = 178
        const val KEY_RED = 183
        const val KEY_GREEN = 184
        const val KEY_YELLOW = 185
        const val KEY_BLUE = 186
        const val KEY_SLEEP = 223
    }
}
