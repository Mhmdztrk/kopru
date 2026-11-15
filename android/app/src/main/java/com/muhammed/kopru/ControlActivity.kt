package com.muhammed.kopru

import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.text.format.DateUtils
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.widget.LinearLayout
import android.widget.TextView
import androidx.appcompat.app.AppCompatActivity
import com.google.android.material.button.MaterialButton
import com.google.android.material.card.MaterialCardView
import com.google.android.material.color.MaterialColors
import com.google.android.material.dialog.MaterialAlertDialogBuilder
import com.google.android.material.progressindicator.LinearProgressIndicator
import org.json.JSONArray
import org.json.JSONObject
import kotlin.math.abs

// Bilgisayarı yönetme ekranı. Düğmeler ve durum satırları bilgisayardan gelen listeye göre çizilir.
class ControlActivity : AppCompatActivity(), ControlLink.Listener {

    private lateinit var connection: ConnectionPanel
    private lateinit var connectionText: TextView
    private lateinit var statusCard: MaterialCardView
    private lateinit var statusRows: LinearLayout
    private lateinit var statusScroll: View
    private lateinit var actionsView: LinearLayout
    private lateinit var resultText: TextView
    private var computerName = ""
    private var link: ControlLink? = null
    private var mediaView: View? = null
    private var media: JSONObject? = null
    private val main = Handler(Looper.getMainLooper())
    private val countdownTick = Runnable { showCountdown() }
    private var stopAt = 0L

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_control)
        connectionText = findViewById(R.id.control_connection)
        statusCard = findViewById(R.id.status_card)
        statusRows = findViewById(R.id.control_status)
        statusScroll = findViewById(R.id.control_status_scroll)
        actionsView = findViewById(R.id.control_actions)
        resultText = findViewById(R.id.control_result)
        applySystemBarInsets(findViewById(R.id.control_root))
        computerName = Prefs(this).activeComputer?.name.orEmpty()
        setUpHeader(R.string.manage, computerName)
        connection = ConnectionPanel(this)
    }

    override fun onStart() {
        super.onStart()
        connectionText.visibility = View.GONE
        connection.connecting()
        link = ControlLink(this, this).also { it.start() }
    }

    override fun onStop() {
        main.removeCallbacks(countdownTick)
        link?.stop()
        link = null
        super.onStop()
    }

    // Bilgisayarda kontrol kapalıysa onStatus bu yazıyı yeniden açar.
    override fun onConnection(connected: Boolean, message: String?) {
        connectionText.visibility = View.GONE
        if (connected) {
            connection.hide()
            return
        }
        connection.failed(message)
        statusRows.removeAllViews()
        statusCard.visibility = View.GONE
        actionsView.removeAllViews()
    }

    override fun onStatus(enabled: Boolean, rows: JSONArray, message: String?) {
        if (!enabled) {
            actionsView.removeAllViews()
            connectionText.text = message
            connectionText.visibility = View.VISIBLE
        }

        statusCard.visibility = if (rows.length() > 0) View.VISIBLE else View.GONE
        statusRows.removeAllViews()
        val inflater = LayoutInflater.from(this)
        for (i in 0 until rows.length()) {
            val row = rows.getJSONObject(i)
            val view = inflater.inflate(R.layout.item_status, statusRows, false)
            view.findViewById<TextView>(R.id.status_label).text = row.getString("label")
            view.findViewById<TextView>(R.id.status_value).text = row.getString("value")
            val bar = view.findViewById<LinearProgressIndicator>(R.id.status_bar)
            if (row.isNull("percent")) {
                bar.visibility = View.GONE
            } else {
                bar.progress = row.getInt("percent")
            }
            statusRows.addView(view)
        }

        // Liste uzunsa düğmeler aşağıda kaybolmasın: kart sınırlı kalır, satırlar kendi içinde kayar.
        val height = if (rows.length() > STATUS_ROWS_WITHOUT_SCROLL) {
            minOf(dp(STATUS_MAX_HEIGHT_DP), resources.displayMetrics.heightPixels / 2)
        } else {
            ViewGroup.LayoutParams.WRAP_CONTENT
        }
        if (statusScroll.layoutParams.height != height) {
            statusScroll.layoutParams = statusScroll.layoutParams.apply { this.height = height }
        }
    }

    override fun onMedia(media: JSONObject?, stopSeconds: Int?) {
        this.media = media
        if (stopSeconds == null) {
            stopAt = 0L
        } else {
            // Küçük farklarda sayaç ileri geri zıplamasın.
            val next = SystemClock.elapsedRealtime() + stopSeconds * 1000L
            if (abs(next - stopAt) > COUNTDOWN_TOLERANCE_MS) stopAt = next
        }
        showMedia()
    }

    private fun showCountdown() {
        main.removeCallbacks(countdownTick)
        val view = mediaView?.findViewById<TextView>(R.id.media_countdown) ?: return
        val left = stopAt - SystemClock.elapsedRealtime()
        if (left <= 0) {
            view.visibility = View.GONE
            return
        }
        // Yukarı yuvarlanır: sayaç sıfır görünürken medya hâlâ çalıyor olmasın.
        view.text = getString(R.string.media_countdown, DateUtils.formatElapsedTime((left + 999) / 1000))
        view.visibility = View.VISIBLE
        main.postDelayed(countdownTick, (left - 1) % 1000 + 1)
    }

    // Çalan şeyin adı ve sanatçısı. Bazı oynatıcılar ad bildirmez, duraklatılmış medya da öyle yazılır.
    private fun showMedia() {
        val view = mediaView ?: return
        val current = media
        val title = current?.optString("title").orEmpty()
        view.findViewById<TextView>(R.id.media_title).text = when {
            current == null -> getString(R.string.media_nothing)
            title.isEmpty() -> getString(R.string.media_unnamed)
            else -> title
        }

        val details = listOfNotNull(
            current?.optString("artist")?.takeIf { it.isNotEmpty() },
            if (current != null && !current.optBoolean("playing")) getString(R.string.media_paused) else null,
        ).joinToString(" · ")
        view.findViewById<TextView>(R.id.media_details).apply {
            text = details
            visibility = if (details.isEmpty()) View.GONE else View.VISIBLE
        }
        showCountdown()
    }

    override fun onActions(actions: JSONArray, shortcuts: JSONArray) {
        actionsView.removeAllViews()
        mediaView = null

        if (shortcuts.length() > 0) {
            val card = newCard(getString(R.string.control_shortcuts))
            var line: LinearLayout? = null
            for (i in 0 until shortcuts.length()) {
                val shortcut = shortcuts.getJSONObject(i)
                val button = newButton(shortcut.getString("label"), R.drawable.ic_open) { link?.open(shortcut.getString("id")) }
                val row = line?.takeIf { it.childCount < 2 } ?: newLine().also {
                    line = it
                    card.addView(it)
                }
                row.addView(button)
            }
        }

        var group: String? = null
        var card: LinearLayout? = null
        var line: LinearLayout? = null
        var lineIconOnly = false
        for (i in 0 until actions.length()) {
            val action = actions.getJSONObject(i)
            val actionGroup = action.getString("group")
            if (actionGroup != group) {
                group = actionGroup
                line = null
                card = newCard(actionGroup)
            }

            // Satırda iki yazılı düğme ya da üç ikon düğmesi.
            val id = action.getString("id")
            if (id == FIRST_MEDIA_ACTION) {
                mediaView = LayoutInflater.from(this).inflate(R.layout.item_media_now, card, false).also {
                    card?.addView(it)
                }
                showMedia()
            }
            val iconOnly = id in ICON_ONLY
            val row = line?.takeIf { iconOnly == lineIconOnly && it.childCount < if (iconOnly) 3 else 2 } ?: newLine(iconOnly).also {
                line = it
                lineIconOnly = iconOnly
                card?.addView(it)
            }
            row.addView(newButton(action.getString("label"), ICONS[id], iconOnly) { onAction(action) })
        }
    }

    override fun onResult(ok: Boolean, text: String) {
        resultText.text = text
        resultText.setTextColor(
            if (ok) {
                MaterialColors.getColor(resultText, com.google.android.material.R.attr.colorOnSurface)
            } else {
                getColor(R.color.live)
            },
        )
    }

    private fun newCard(title: String): LinearLayout {
        val card = LayoutInflater.from(this).inflate(R.layout.item_action_card, actionsView, false)
        card.findViewById<TextView>(R.id.action_card_title).text = title
        actionsView.addView(card)
        return card.findViewById(R.id.action_card_content)
    }

    // İkon satırındaki düğmeler satırı eşit paylaşır, yazılı satırda tek kalan düğme yarım genişlikte kalır.
    private fun newLine(iconOnly: Boolean = false) = LinearLayout(this).apply {
        orientation = LinearLayout.HORIZONTAL
        if (!iconOnly) weightSum = 2f
    }

    private fun newButton(label: String, icon: Int?, iconOnly: Boolean = false, action: () -> Unit) =
        (LayoutInflater.from(this).inflate(R.layout.item_action_button, null) as MaterialButton).apply {
            text = if (iconOnly) "" else label
            contentDescription = label
            if (iconOnly) tooltipText = label
            icon?.let { setIconResource(it) }
            iconGravity = MaterialButton.ICON_GRAVITY_TEXT_START
            iconPadding = if (iconOnly) 0 else dp(BUTTON_ICON_GAP_DP)
            if (iconOnly) iconSize = dp(ICON_ONLY_SIZE_DP)
            // Yarım genişlikte uzun yazılar sığsın.
            setPadding(dp(BUTTON_SIDE_DP), paddingTop, dp(BUTTON_SIDE_DP), paddingBottom)
            layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f).apply {
                marginEnd = dp(6)
            }
            setOnClickListener { action() }
        }

    private fun onAction(action: JSONObject) {
        val id = action.getString("id")
        if (action.isNull("confirm")) {
            link?.run(id)
            return
        }
        // Birden fazla bilgisayar olabilir; hangisinin kapanacağı görünsün.
        MaterialAlertDialogBuilder(this)
            .setTitle(getString(R.string.control_confirm_title, computerName, action.getString("label")))
            .setMessage(action.getString("confirm"))
            .setPositiveButton(R.string.control_confirm) { _, _ -> link?.run(id) }
            .setNegativeButton(R.string.pair_cancel, null)
            .show()
    }

    private fun dp(value: Int) = (value * resources.displayMetrics.density).toInt()

    private companion object {
        const val STATUS_ROWS_WITHOUT_SCROLL = 6
        const val STATUS_MAX_HEIGHT_DP = 320
        const val BUTTON_SIDE_DP = 10
        const val BUTTON_ICON_GAP_DP = 6
        const val ICON_ONLY_SIZE_DP = 26
        const val FIRST_MEDIA_ACTION = "media-previous"
        const val COUNTDOWN_TOLERANCE_MS = 2000L

        // Kimlikler bilgisayardaki PcControl listesinden gelir. Burada olmayan yeni bir işlem sadece yazısıyla görünür.
        val ICONS = mapOf(
            "lock" to R.drawable.ic_lock,
            "sleep" to R.drawable.ic_sleep,
            "restart" to R.drawable.ic_restart,
            "shutdown" to R.drawable.ic_power,
            "cancel-shutdown" to R.drawable.ic_cancel,
            "volume-down" to R.drawable.ic_volume_down,
            "volume-up" to R.drawable.ic_volume_up,
            "volume-mute" to R.drawable.ic_volume_off,
            "media-previous" to R.drawable.ic_skip_previous,
            "media-play-pause" to R.drawable.ic_play_pause,
            "media-next" to R.drawable.ic_skip_next,
            "media-stop-5" to R.drawable.ic_timer,
            "media-stop-15" to R.drawable.ic_timer,
            "media-stop-30" to R.drawable.ic_timer,
            "media-stop-60" to R.drawable.ic_timer,
            "media-stop-120" to R.drawable.ic_timer,
            "media-stop-cancel" to R.drawable.ic_cancel,
            "screen-off" to R.drawable.ic_screen_off,
            "screen-on" to R.drawable.ic_screen_on,
            "show-desktop" to R.drawable.ic_desktop,
            "screenshot" to R.drawable.ic_photo,
            "present-start" to R.drawable.ic_slideshow,
            "present-end" to R.drawable.ic_stop,
            "present-previous" to R.drawable.ic_chevron_left,
            "present-next" to R.drawable.ic_chevron_right,
            "shutdown-15" to R.drawable.ic_timer,
            "shutdown-30" to R.drawable.ic_timer,
            "shutdown-60" to R.drawable.ic_timer,
            "shutdown-120" to R.drawable.ic_timer,
            "internet-on" to R.drawable.ic_public,
            "internet-off" to R.drawable.ic_public_off,
            "find-computer" to R.drawable.ic_volume_up,
            "find-computer-stop" to R.drawable.ic_stop,
        )

        // Anlamı ikonundan belli olanlar yazısız, daha büyük çizilir. Ekran okuyucu ve uzun basış adını söyler.
        val ICON_ONLY = setOf(
            "volume-down", "volume-up", "volume-mute",
            "media-previous", "media-play-pause", "media-next",
            "present-previous", "present-next",
        )
    }
}
