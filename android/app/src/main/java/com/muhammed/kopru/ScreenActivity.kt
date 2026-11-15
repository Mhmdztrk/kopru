package com.muhammed.kopru

import android.annotation.SuppressLint
import android.graphics.Bitmap
import android.graphics.Matrix
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.view.HapticFeedbackConstants
import android.view.LayoutInflater
import android.view.MotionEvent
import android.view.View
import android.view.WindowManager
import android.view.inputmethod.InputMethodManager
import android.widget.EditText
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import androidx.appcompat.app.AppCompatActivity
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import com.google.android.material.bottomsheet.BottomSheetDialog
import com.google.android.material.button.MaterialButton
import com.google.android.material.dialog.MaterialAlertDialogBuilder
import org.json.JSONArray
import java.io.IOException
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import kotlin.concurrent.thread

// Bilgisayar ekranını gösterir, dokunuşları fareye çevirir. Akış biçimi bilgisayardaki ScreenShare ile aynı olmalı.
// Görüntü Wi-Fi ya da USB ile gelir; Bluetooth bu iş için yetmez.
// Hareket kararları ScreenGestures'ta, görüntünün yeri ve konum çevirisi ScreenViewport'ta.
@SuppressLint("ClickableViewAccessibility")
class ScreenActivity : AppCompatActivity(), ControlLink.Listener, ScreenGestures.Output {

    private lateinit var image: ImageView
    private lateinit var cursorView: ImageView
    private lateinit var monitorButton: View
    private lateinit var status: TextView
    private lateinit var note: TextView
    private lateinit var shot: View
    private lateinit var keysScroll: View
    private lateinit var keysToggle: View
    private lateinit var typeField: EditText
    private lateinit var typing: RemoteTyping
    private lateinit var prefs: Prefs
    private lateinit var gestures: ScreenGestures
    private var link: ControlLink? = null
    private var panel: BottomSheetDialog? = null

    // Ekran görüntüsü için en son gelen kare.
    private lateinit var feed: ScreenFeed

    private val viewport = ScreenViewport()
    private val matrix = Matrix()
    private val handler = Handler(Looper.getMainLooper())
    private val gestureTimer = Runnable {
        gestures.timer(SystemClock.uptimeMillis())
        scheduleGestureTimer()
    }

    private var cursorMode = false
    private var tapToClick = true
    private var mouseSpeed = 1f
    private var scroll = ScrollNotches(1f, true)
    private var touching = false
    private var imeShown = false

    // Dokunmatik yüzey biçiminde imlecin bilgisayar ekranındaki yeri (0-1). Bilgisayardan sorularak ya da akıştan
    // gelen imleç yeriyle güncel tutulur.
    private var cursorX = 0.5f
    private var cursorY = 0.5f
    private var cursorMoved = false

    // Akışın tuvali ve bilgisayarın ekranları (birden çoksa biri seçilir).
    private var canvasWidth = 0
    private var canvasHeight = 0
    private var screens: ScreenLayout? = null

    // Telefonda çizilen imleç. Bilgisayardan gelen yeri gösterir; parmakla oynatılınca kısa bir süre bilgisayarın
    // yanıtı beklenmeden gidilen yerde çizilir, böylece imleç gecikmesiz kımıldar. Konumlar tuval pikseli.
    private var cursorShape = false
    private var hotX = 0
    private var hotY = 0
    private var remoteX = 0f
    private var remoteY = 0f
    private var remoteShown = false
    private var localX = 0f
    private var localY = 0f
    private var localUntil = 0L
    private val cursorSettle = Runnable {
        placeCursor()
        followRemoteCursor()
    }
    private val viewSender = Runnable { sendView() }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_screen)
        prefs = Prefs(this)
        image = findViewById(R.id.screen_image)
        cursorView = findViewById(R.id.screen_cursor)
        monitorButton = findViewById(R.id.screen_monitor)
        status = findViewById(R.id.screen_status)
        note = findViewById(R.id.screen_note)
        shot = findViewById(R.id.screen_shot)
        keysScroll = findViewById(R.id.screen_keys_scroll)
        keysToggle = findViewById(R.id.screen_keys_toggle)
        typeField = findViewById(R.id.screen_type)
        typing = RemoteTyping(typeField) { link?.send(it) }
        gestures = ScreenGestures(resources.displayMetrics.density, this)
        feed = ScreenFeed(this, object : ScreenFeed.Listener {
            override fun onScreenStatus(text: String) = showStatus(text)
            override fun onScreenCanvas(bitmap: Bitmap) = showCanvas(bitmap)
            override fun onScreenUpdated() = showUpdate()
            override fun onCursorShape(bitmap: Bitmap, hotX: Int, hotY: Int) = showCursorShape(bitmap, hotX, hotY)
            override fun onCursor(x: Int, y: Int, visible: Boolean) = showRemoteCursor(x, y, visible)
            override fun onScreens(layout: ScreenLayout) = showScreens(layout)
        }, prefs.screenMonitor)
        monitorButton.setOnClickListener { chooseScreen() }

        setUpWindow(findViewById(R.id.screen_root))
        buildKeys()

        shot.setOnClickListener { saveShot() }
        keysToggle.setOnClickListener {
            prefs.showKeyBar = !prefs.showKeyBar
            applySettings()
        }
        findViewById<View>(R.id.screen_keyboard).setOnClickListener {
            if (imeShown) closeKeyboard() else openKeyboard()
        }
        findViewById<View>(R.id.screen_settings).setOnClickListener {
            panel?.dismiss()
            panel = ManagePanel.show(this) { applySettings() }
        }

        image.addOnLayoutChangeListener { _, left, top, right, bottom, _, _, _, _ ->
            if (viewport.setView(right - left, bottom - top)) showViewport()
        }
        image.setOnTouchListener { _, event ->
            forwardTouch(event)
            true
        }

        applySettings()
        showGesturesOnce()
    }

    override fun onStart() {
        super.onStart()
        link = ControlLink(this, this).also { it.start() }
        feed.start()
    }

    override fun onStop() {
        feed.stop()
        // Sürükleme sürüyorsa bilgisayar bağlantı kapanınca düğmeyi kendisi de bırakır.
        gestures.cancel()
        handler.removeCallbacks(gestureTimer)
        handler.removeCallbacks(cursorSettle)
        handler.removeCallbacks(viewSender)
        touching = false
        link?.stop()
        link = null
        super.onStop()
    }

    override fun onDestroy() {
        panel?.dismiss()
        super.onDestroy()
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus) hideSystemBars()
    }

    override fun onStatus(enabled: Boolean, rows: JSONArray, message: String?) {
        // Ekranı izlemek için ayrı izin yeterli, dokunarak kullanmak için kontrol izni de gerekir.
        note.text = message ?: getString(R.string.control_disabled)
        note.visibility = if (enabled) View.GONE else View.VISIBLE
        // Bilgisayar yeniden başlamış olabilir; kalite ve imleç bu aralıkla tazelenir. İmleci akış yolluyorsa
        // sormaya gerek yok.
        sendQuality()
        if (cursorMode && !touching && !feed.separateCursor) syncCursor()
    }

    // Çubuklar gizlenince görüntü tüm ekranı kullanır; kenardan kaydırınca geri gelir.
    private fun setUpWindow(root: View) {
        WindowCompat.setDecorFitsSystemWindows(window, false)
        // Android 11 öncesinde klavyenin yüksekliği ancak bununla bildirilir.
        @Suppress("DEPRECATION")
        window.setSoftInputMode(WindowManager.LayoutParams.SOFT_INPUT_ADJUST_RESIZE)
        hideSystemBars()
        ViewCompat.setOnApplyWindowInsetsListener(root) { view, insets ->
            val bars = insets.getInsets(WindowInsetsCompat.Type.systemBars())
            val safe = insets.getInsets(
                WindowInsetsCompat.Type.systemBars() or WindowInsetsCompat.Type.displayCutout() or WindowInsetsCompat.Type.ime(),
            )
            // Solda sadece görüntü var, küçük bir kamera deliğinin altında kalması sorun değil. Düğmeler sağda.
            view.setPadding(bars.left, safe.top, safe.right, safe.bottom)

            val imeVisible = insets.isVisible(WindowInsetsCompat.Type.ime())
            if (imeShown && !imeVisible) closeKeyboard()
            imeShown = imeVisible
            insets
        }
    }

    private fun hideSystemBars() {
        WindowCompat.getInsetsController(window, window.decorView).apply {
            systemBarsBehavior = WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
            hide(WindowInsetsCompat.Type.systemBars())
        }
    }

    private fun buildKeys() {
        val keys = listOf(
            QuickKey(getString(R.string.mouse_left), listOf("!click left")),
            QuickKey(getString(R.string.mouse_right), listOf("!click right")),
            QuickKey(getString(R.string.mouse_double), listOf("!click left", "!click left")),
        ) + QuickKeys.KEYBOARD

        val parent = findViewById<LinearLayout>(R.id.screen_keys)
        val inflater = LayoutInflater.from(this)
        val gap = (KEY_GAP_DP * resources.displayMetrics.density).toInt()
        for (pair in keys.chunked(2)) {
            val row = LinearLayout(this)
            for (key in pair) {
                val button = inflater.inflate(R.layout.item_quick_key, row, false) as MaterialButton
                button.text = key.label
                (button.layoutParams as LinearLayout.LayoutParams).setMargins(0, 0, gap, gap)
                QuickKeys.bind(button, key) { link?.send(it) }
                row.addView(button)
            }
            parent.addView(row)
        }
    }

    private fun applySettings() {
        cursorMode = prefs.screenCursorMode
        tapToClick = prefs.tapToClick
        mouseSpeed = prefs.mouseSpeed
        gestures.waitForDoubleTap = prefs.doubleTapZoom
        scroll = ScrollNotches.forSpeed(resources.displayMetrics.density, prefs.scrollSpeed, prefs.naturalScroll)
        applyKeepScreenOn(prefs.keepScreenOn)

        val showKeys = prefs.showKeyBar
        keysScroll.visibility = if (showKeys) View.VISIBLE else View.GONE
        // Ok, çubuğun hangi yöne kapanıp açılacağını gösterir.
        keysToggle.rotation = if (showKeys) -90f else 90f

        sendQuality()
        if (cursorMode) syncCursor()
    }

    private fun sendQuality() {
        link?.send("!quality " + QUALITY_NAMES[prefs.screenQuality.coerceIn(QUALITY_NAMES.indices)])
    }

    private fun showGesturesOnce() {
        if (prefs.screenGesturesShown) return
        prefs.screenGesturesShown = true
        MaterialAlertDialogBuilder(this)
            .setTitle(R.string.manage_gestures_title)
            .setMessage(R.string.manage_gestures)
            .setPositiveButton(R.string.manage_ok, null)
            .show()
    }

    private fun openKeyboard() {
        typeField.isFocusable = true
        typeField.isFocusableInTouchMode = true
        typeField.requestFocus()
        typeField.post {
            getSystemService(InputMethodManager::class.java).showSoftInput(typeField, 0)
        }
    }

    private fun closeKeyboard() {
        getSystemService(InputMethodManager::class.java).hideSoftInputFromWindow(typeField.windowToken, 0)
        typeField.isFocusable = false
        typeField.isFocusableInTouchMode = false
        typing.clear()
    }

    private fun showStatus(text: String) = runOnUiThread {
        status.text = text
        status.visibility = View.VISIBLE
    }

    // Yeni boyutta tuval geldi: görünüme konur, yerleşim yeniden hesaplanır.
    private fun showCanvas(bitmap: Bitmap) {
        canvasWidth = bitmap.width
        canvasHeight = bitmap.height
        if (viewport.setFrame(bitmap.width, bitmap.height)) showViewport()
        image.setImageBitmap(bitmap)
        placeCursor()
        scheduleView()
    }

    private fun showCursorShape(bitmap: Bitmap, hotX: Int, hotY: Int) {
        cursorView.setImageBitmap(bitmap)
        this.hotX = hotX
        this.hotY = hotY
        cursorShape = true
        placeCursor()
    }

    private fun showRemoteCursor(x: Int, y: Int, visible: Boolean) {
        remoteX = x.toFloat()
        remoteY = y.toFloat()
        remoteShown = visible
        if (SystemClock.uptimeMillis() < localUntil) return
        placeCursor()
        followRemoteCursor()
    }

    // Dokunmatik yüzey biçiminde telefondaki imleç yeri bilgisayardakini izler (bilgisayarda fareyle oynatılmış olabilir).
    private fun followRemoteCursor() {
        if (!cursorMode || touching || !remoteShown || canvasWidth == 0 || SystemClock.uptimeMillis() < localUntil) return
        if (remoteX < 0 || remoteY < 0 || remoteX >= canvasWidth || remoteY >= canvasHeight) return
        cursorMoved = true // yolda olan "cursor" yanıtı artık eski
        cursorX = remoteX / canvasWidth
        cursorY = remoteY / canvasHeight
    }

    // Parmakla gidilen yer: bilgisayarın yanıtı gelene kadar imleç orada çizilir.
    private fun predictCursor(px: Float, py: Float) {
        if (!feed.separateCursor || canvasWidth == 0) return
        localX = px * canvasWidth
        localY = py * canvasHeight
        localUntil = SystemClock.uptimeMillis() + LOCAL_CURSOR_MS
        handler.removeCallbacks(cursorSettle)
        handler.postDelayed(cursorSettle, LOCAL_CURSOR_MS)
        placeCursor()
    }

    // İmleç görüntüyle birlikte büyür, küçülür; çok küçülüp kaybolmaz, yakınken de aşırı büyümez.
    private fun placeCursor() {
        val local = SystemClock.uptimeMillis() < localUntil
        val x = if (local) localX else remoteX
        val y = if (local) localY else remoteY
        val shown = cursorShape && (local || remoteShown) && viewport.ready && canvasWidth > 0 &&
            x >= 0 && y >= 0 && x < canvasWidth && y < canvasHeight
        if (!shown) {
            cursorView.visibility = View.GONE
            return
        }
        val scale = viewport.scale.coerceIn(MIN_CURSOR_SCALE, MAX_CURSOR_SCALE)
        cursorView.pivotX = 0f
        cursorView.pivotY = 0f
        cursorView.scaleX = scale
        cursorView.scaleY = scale
        cursorView.translationX = viewport.viewX(x / canvasWidth) - hotX * scale
        cursorView.translationY = viewport.viewY(y / canvasHeight) - hotY * scale
        cursorView.visibility = View.VISIBLE
    }

    // Birden çok ekran varsa düğme görünür. İki ekranda düğme diğerine geçer, daha fazlasında sorar.
    private fun showScreens(layout: ScreenLayout) {
        screens = layout
        monitorButton.visibility = if (layout.screens.size > 1) View.VISIBLE else View.GONE
    }

    private fun chooseScreen() {
        val layout = screens ?: return
        val names = layout.screens.mapIndexed { i, screen ->
            getString(if (screen.primary) R.string.screen_monitor_primary else R.string.screen_monitor_name, i + 1)
        }
        if (layout.screens.size == 2) {
            val other = 1 - layout.selected.coerceIn(0, 1)
            selectScreen(other, names[other])
            return
        }
        MaterialAlertDialogBuilder(this)
            .setTitle(R.string.screen_monitor_title)
            .setSingleChoiceItems(names.toTypedArray(), layout.selected) { dialog, which ->
                dialog.dismiss()
                selectScreen(which, names[which])
            }
            .show()
    }

    private fun selectScreen(index: Int, name: String) {
        prefs.screenMonitor = index
        feed.selectScreen(index)
        Toast.makeText(this, name, Toast.LENGTH_SHORT).show()
    }

    // Görünen bölge bilgisayara bildirilir: yakınlaştırılan yer önce ve tam boyda netleşir. Parmak dururken gider.
    private fun scheduleView() {
        handler.removeCallbacks(viewSender)
        handler.postDelayed(viewSender, VIEW_DELAY_MS)
    }

    private fun sendView() {
        if (!viewport.ready || canvasWidth == 0) return
        val scale = viewport.scale
        val left = (-viewport.left / scale).coerceIn(0f, canvasWidth.toFloat())
        val top = (-viewport.top / scale).coerceIn(0f, canvasHeight.toFloat())
        val right = ((image.width - viewport.left) / scale).coerceIn(0f, canvasWidth.toFloat())
        val bottom = ((image.height - viewport.top) / scale).coerceIn(0f, canvasHeight.toFloat())
        feed.setView(left.toInt(), top.toInt(), (right - left).toInt(), (bottom - top).toInt())
    }

    // Tuval yerinde güncellendi.
    private fun showUpdate() {
        status.visibility = View.GONE
        shot.visibility = View.VISIBLE
        image.invalidate()
    }

    private fun showViewport() {
        matrix.setScale(viewport.scale, viewport.scale)
        matrix.postTranslate(viewport.left, viewport.top)
        image.imageMatrix = matrix
        placeCursor()
        scheduleView()
    }

    // Ekranda görünen kare telefona kaydedilir. Tam çözünürlük için Bilgisayarı yönet ekranındaki işlem kullanılır.
    // Görüntü sürekli güncellendiği için kaydetmeden önce kopyası alınır.
    private fun saveShot() {
        val copy = feed.bitmap?.copy(Bitmap.Config.ARGB_8888, false) ?: return
        val name = "Ekran ${SimpleDateFormat("yyyy-MM-dd HH-mm-ss", Locale.ROOT).format(Date())}.jpg"
        thread(name = "ekran-kaydet") {
            val message = try {
                PhoneFiles.open(this, name).use { copy.compress(Bitmap.CompressFormat.JPEG, SHOT_QUALITY, it) }
                getString(R.string.file_received, name, FileTransferService.folderLabel(this))
            } catch (e: IOException) {
                e.message ?: getString(R.string.file_failed)
            }
            runOnUiThread { Toast.makeText(this, message, Toast.LENGTH_LONG).show() }
        }
    }

    private fun forwardTouch(event: MotionEvent) {
        val index = event.actionIndex
        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                touching = true
                gestures.down(event.eventTime, event.getPointerId(0), event.x, event.y)
            }
            MotionEvent.ACTION_POINTER_DOWN ->
                gestures.pointerDown(event.eventTime, event.getPointerId(index), event.getX(index), event.getY(index))
            MotionEvent.ACTION_MOVE -> {
                for (i in 0 until event.pointerCount) gestures.update(event.getPointerId(i), event.getX(i), event.getY(i))
                gestures.moved()
            }
            MotionEvent.ACTION_POINTER_UP -> gestures.pointerUp(event.eventTime, event.getPointerId(index))
            MotionEvent.ACTION_UP -> {
                touching = false
                gestures.up(event.eventTime, event.x, event.y)
            }
            MotionEvent.ACTION_CANCEL -> {
                touching = false
                gestures.cancel()
            }
        }
        scheduleGestureTimer()
    }

    private fun scheduleGestureTimer() {
        handler.removeCallbacks(gestureTimer)
        gestures.deadline?.let { handler.postAtTime(gestureTimer, it) }
    }

    override fun onTap(x: Float, y: Float) {
        if (!cursorMode) {
            if (!viewport.contains(x, y)) return
            sendPosition(x, y)
        }
        if (tapToClick) link?.send("!click left")
    }

    // Dokunmatik yüzey biçiminde imlecin yerine yaklaşılır, parmağın yerinin bir anlamı yoktur.
    override fun onDoubleTap(x: Float, y: Float) {
        if (cursorMode) {
            viewport.toggleZoom(viewport.viewX(cursorX), viewport.viewY(cursorY))
        } else {
            viewport.toggleZoom(x, y)
        }
        showViewport()
    }

    override fun onMove(x: Float, y: Float, dx: Float, dy: Float) {
        when {
            cursorMode -> moveCursor(dx, dy)
            viewport.isZoomed -> {
                viewport.panBy(dx, dy)
                showViewport()
            }
            else -> sendPosition(x, y)
        }
    }

    override fun onHold(x: Float, y: Float) {
        image.performHapticFeedback(HapticFeedbackConstants.LONG_PRESS)
        if (!cursorMode && viewport.contains(x, y)) sendPosition(x, y)
    }

    override fun onRightClick(x: Float, y: Float) {
        if (!cursorMode) {
            if (!viewport.contains(x, y)) return
            sendPosition(x, y)
        }
        link?.send("!click right")
    }

    override fun onDragStart(x: Float, y: Float) {
        if (!cursorMode) sendPosition(x, y)
        link?.send("!down left")
    }

    override fun onDragMove(x: Float, y: Float, dx: Float, dy: Float) {
        if (cursorMode) moveCursor(dx, dy) else sendPosition(x, y)
    }

    override fun onDragEnd() {
        link?.send("!up left")
    }

    // Tekerlek imlecin altındaki pencereye gider, bu yüzden önce imleç parmakların arasına alınır.
    override fun onScrollStart(x: Float, y: Float) {
        scroll.reset()
        if (!cursorMode && viewport.contains(x, y)) sendPosition(x, y)
    }

    override fun onScroll(dy: Float) {
        val notches = scroll.add(dy)
        if (notches != 0) link?.send("!scroll $notches")
    }

    override fun onPinch(factor: Float, x: Float, y: Float, dx: Float, dy: Float) {
        viewport.zoomAround(factor, x, y)
        viewport.panBy(dx, dy)
        showViewport()
    }

    // Parmak görüntünün üzerinde ne kadar giderse imleç de görüntüde o kadar gider; yakınken bu yüzden daha hassastır.
    private fun moveCursor(dx: Float, dy: Float) {
        if (!viewport.ready) return
        val speed = CURSOR_SPEED * mouseSpeed
        cursorX = (cursorX + dx * speed / viewport.shownWidth).coerceIn(0f, 1f)
        cursorY = (cursorY + dy * speed / viewport.shownHeight).coerceIn(0f, 1f)
        cursorMoved = true
        sendFramePosition(cursorX, cursorY)
        if (viewport.keepVisible(cursorX, cursorY)) showViewport()
    }

    // Yanıt gelene kadar imleç oynatıldıysa telefondaki konum daha yenidir, yanıt yok sayılır.
    private fun syncCursor() {
        cursorMoved = false
        link?.ask("cursor") { reply ->
            // Yanıt ana ekrana göre; imleci akış yolluyorsa onun bildirdiği yer doğrudur.
            if (!cursorMoved && !feed.separateCursor && reply.optBoolean("ok")) {
                cursorX = reply.optDouble("x", cursorX.toDouble()).toFloat().coerceIn(0f, 1f)
                cursorY = reply.optDouble("y", cursorY.toDouble()).toFloat().coerceIn(0f, 1f)
            }
        }
    }

    private fun sendPosition(x: Float, y: Float) {
        if (viewport.ready) sendFramePosition(viewport.frameX(x), viewport.frameY(y))
    }

    // Ana ekran gösteriliyorsa "!abs" (ana ekranda 0-1), başka ekran gösteriliyorsa bütün ekranları kapsayan alanda
    // 0-1 ("!vabs").
    private fun sendFramePosition(px: Float, py: Float) {
        val layout = screens
        if (feed.separateCursor && layout != null && !layout.current.primary) {
            val (vx, vy) = layout.toVirtual(px, py)
            link?.send(String.format(Locale.ROOT, "!vabs %.5f %.5f", vx, vy))
        } else {
            link?.send(String.format(Locale.ROOT, "!abs %.4f %.4f", px, py))
        }
        predictCursor(px, py)
    }

    private companion object {
        const val LOCAL_CURSOR_MS = 400L
        const val VIEW_DELAY_MS = 150L
        const val MIN_CURSOR_SCALE = 0.75f
        const val MAX_CURSOR_SCALE = 2.5f
        const val SHOT_QUALITY = 92
        const val CURSOR_SPEED = 1.5f
        const val KEY_GAP_DP = 4
        val QUALITY_NAMES = listOf("low", "auto", "high")
    }
}
