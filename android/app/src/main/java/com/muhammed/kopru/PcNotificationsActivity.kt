package com.muhammed.kopru

import android.content.Context
import android.os.Bundle
import android.text.Editable
import android.text.TextWatcher
import android.text.format.DateUtils
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.widget.BaseAdapter
import android.widget.EditText
import android.widget.ListView
import android.widget.TextView
import androidx.appcompat.app.AppCompatActivity
import org.json.JSONArray
import org.json.JSONException
import java.io.File
import java.io.IOException
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

// Bilgisayara gelen bildirimler ve geçmişi. Asıl geçmiş bilgisayarda durur; son alınan liste
// bilgisayar kapalıyken de görünsün diye burada da saklanır. Bağlantı açıkken liste kendiliğinden yenilenir.
class PcNotificationsActivity : AppCompatActivity(), ControlLink.Listener {

    private class Entry(val app: String, val title: String, val text: String, val time: Long)

    private val turkish = Locale.forLanguageTag("tr")
    private val dayFormat = SimpleDateFormat("d MMMM yyyy", turkish)
    private val timeFormat = SimpleDateFormat("HH:mm", turkish)

    private lateinit var statusText: TextView
    private lateinit var emptyText: TextView
    private lateinit var search: EditText
    private val adapter = EntryAdapter()
    private var link: ControlLink? = null
    private var all: List<Entry> = emptyList()
    private var shown: List<Entry> = emptyList()

    @Volatile private var version = NO_VERSION

    private lateinit var cache: File

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_pc_notifications)
        applySystemBarInsets(findViewById(R.id.pc_notify_root))

        val computer = Prefs(this).activeComputer
        setUpHeader(R.string.pc_notify_title, computer?.name.orEmpty())
        cache = cacheFile(this, computer?.id.orEmpty())

        statusText = findViewById(R.id.pc_notify_status)
        emptyText = findViewById(R.id.pc_notify_empty)
        search = findViewById(R.id.pc_notify_search)
        findViewById<ListView>(R.id.pc_notify_list).adapter = adapter
        search.addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(text: CharSequence?, start: Int, count: Int, after: Int) = Unit
            override fun onTextChanged(text: CharSequence?, start: Int, before: Int, count: Int) = Unit
            override fun afterTextChanged(text: Editable?) = applySearch()
        })

        loadCache()
    }

    override fun onStart() {
        super.onStart()
        showStatus(getString(R.string.control_connecting))
        link = ControlLink(this, this).also { it.start() }
    }

    override fun onStop() {
        link?.stop()
        link = null
        super.onStop()
    }

    override fun notificationsVersion(): String = version

    override fun onConnection(connected: Boolean, message: String?) {
        showStatus(message)
    }

    override fun onNotifications(enabled: Boolean, version: String?, items: JSONArray?, message: String?) {
        if (!enabled) {
            // İzin yeniden açılınca liste baştan alınsın.
            this.version = NO_VERSION
            showStatus(message)
            return
        }

        if (version != null) this.version = version
        if (items != null) {
            all = parse(items)
            applySearch()
            saveCache(items)
        }
    }

    private fun showStatus(message: String?) {
        statusText.text = message.orEmpty()
        statusText.visibility = if (message.isNullOrEmpty()) View.GONE else View.VISIBLE
    }

    private fun applySearch() {
        val query = search.text.toString().trim().lowercase(turkish)
        shown = if (query.isEmpty()) all else all.filter {
            "${it.app}\n${it.title}\n${it.text}".lowercase(turkish).contains(query)
        }
        adapter.notifyDataSetChanged()

        emptyText.setText(if (all.isEmpty()) R.string.pc_notify_none else R.string.pc_notify_no_match)
        emptyText.visibility = if (shown.isEmpty()) View.VISIBLE else View.GONE
    }

    private fun parse(items: JSONArray): List<Entry> = (0 until items.length()).map {
        val item = items.getJSONObject(it)
        Entry(item.optString("app"), item.optString("title"), item.optString("text"), item.optLong("time"))
    }

    private fun loadCache() {
        try {
            all = parse(JSONArray(cache.readText()))
        } catch (_: IOException) {
            all = emptyList()
        } catch (_: JSONException) {
            all = emptyList()
        }
        applySearch()
    }

    private fun saveCache(items: JSONArray) {
        try {
            cache.writeText(items.toString())
        } catch (_: IOException) {
            // Liste ekranda duruyor; sadece çevrimdışı kopyası güncellenemedi.
        }
    }

    private fun dayName(time: Long): String = when {
        DateUtils.isToday(time) -> getString(R.string.day_today)
        DateUtils.isToday(time + DateUtils.DAY_IN_MILLIS) -> getString(R.string.day_yesterday)
        else -> dayFormat.format(Date(time))
    }

    private inner class EntryAdapter : BaseAdapter() {
        override fun getCount() = shown.size
        override fun getItem(position: Int) = shown[position]
        override fun getItemId(position: Int) = position.toLong()

        override fun getView(position: Int, convertView: View?, parent: ViewGroup): View {
            val view = convertView ?: LayoutInflater.from(parent.context).inflate(R.layout.item_pc_notification, parent, false)
            val entry = shown[position]

            val day = dayName(entry.time)
            val header = view.findViewById<TextView>(R.id.notify_day)
            val firstOfDay = position == 0 || dayName(shown[position - 1].time) != day
            header.text = day
            header.visibility = if (firstOfDay) View.VISIBLE else View.GONE

            view.findViewById<TextView>(R.id.notify_initial).text =
                if (entry.app.isEmpty()) "?" else String(Character.toChars(entry.app.codePointAt(0))).uppercase(turkish)
            view.findViewById<TextView>(R.id.notify_app).text = entry.app
            view.findViewById<TextView>(R.id.notify_time).text = timeFormat.format(Date(entry.time))
            setOrHide(view.findViewById(R.id.notify_title), entry.title)
            setOrHide(view.findViewById(R.id.notify_text), entry.text)
            return view
        }

        private fun setOrHide(field: TextView, value: String) {
            field.text = value
            field.visibility = if (value.isEmpty()) View.GONE else View.VISIBLE
        }
    }

    companion object {
        private const val NO_VERSION = "-"

        // Her bilgisayarın listesi ayrı tutulur.
        fun cacheFile(context: Context, computerId: String) = File(context.filesDir, "bilgisayar-bildirimleri-$computerId.json")
    }
}
