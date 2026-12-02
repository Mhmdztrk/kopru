package com.muhammed.kopru

import android.Manifest
import android.annotation.SuppressLint
import android.app.Activity
import android.app.PendingIntent
import android.app.StatusBarManager
import android.bluetooth.BluetoothClass
import android.bluetooth.BluetoothDevice
import android.bluetooth.BluetoothManager
import android.content.ActivityNotFoundException
import android.content.ClipData
import android.content.ClipboardManager
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.drawable.Icon
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.DocumentsContract
import android.provider.Settings
import android.speech.RecognizerIntent
import android.view.MotionEvent
import android.view.View
import android.widget.EditText
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.TextView
import androidx.appcompat.app.AppCompatActivity
import com.google.android.material.bottomnavigation.BottomNavigationView
import com.google.android.material.button.MaterialButton
import com.google.android.material.button.MaterialButtonToggleGroup
import com.google.android.material.card.MaterialCardView
import com.google.android.material.color.MaterialColors
import com.google.android.material.dialog.MaterialAlertDialogBuilder
import com.google.android.material.materialswitch.MaterialSwitch
import com.google.android.material.progressindicator.LinearProgressIndicator
import com.google.android.material.slider.Slider
import com.google.android.material.textfield.MaterialAutoCompleteTextView
import com.google.android.material.textfield.TextInputLayout
import java.io.IOException
import java.util.Locale
import kotlin.concurrent.thread

@SuppressLint("MissingPermission", "ClickableViewAccessibility")
class MainActivity : AppCompatActivity() {

    private lateinit var prefs: Prefs
    private lateinit var chip: TextView
    private lateinit var pages: Map<Int, View>

    private lateinit var linkGroup: MaterialButtonToggleGroup
    private lateinit var linkBridge: BridgeView
    private lateinit var linkTitle: TextView
    private lateinit var linkDetail: TextView
    private lateinit var linkHelp: TextView
    private lateinit var linkToggle: MaterialButton
    private lateinit var linkStop: MaterialButton
    private lateinit var linkModeHelp: TextView
    private lateinit var computerLayout: TextInputLayout
    private lateinit var computerMenu: MaterialAutoCompleteTextView
    private lateinit var openBtSettings: MaterialButton
    private lateinit var pairingRow: View
    private lateinit var pairingText: TextView
    private lateinit var scan: MaterialButton
    private lateinit var qualityMenu: MaterialAutoCompleteTextView
    private lateinit var micButton: MaterialCardView
    private lateinit var micIcon: ImageView
    private lateinit var micLabel: TextView
    private lateinit var micRing: View
    private lateinit var micStatus: TextView
    private lateinit var level: LinearProgressIndicator
    private lateinit var mute: MaterialButton
    private lateinit var pttHold: MaterialButton
    private lateinit var pttSwitch: MaterialSwitch
    private lateinit var speakerToggle: MaterialButton
    private lateinit var speakerStatus: TextView

    private lateinit var cameraStatus: TextView
    private lateinit var cameraToggle: MaterialButton
    private lateinit var cameraSwitch: MaterialButton
    private lateinit var cameraPhoto: MaterialButton
    private lateinit var cameraRecord: MaterialButton
    private lateinit var torchSwitch: MaterialSwitch
    private lateinit var hdSwitch: MaterialSwitch
    private lateinit var zoomLabel: TextView
    private lateinit var zoomSlider: Slider

    private lateinit var remoteResult: TextView
    private lateinit var lightsTile: View
    private lateinit var shareResult: TextView
    private lateinit var notifyButton: MaterialButton
    private lateinit var keepSwitch: MaterialSwitch
    private lateinit var autoMicSwitch: MaterialSwitch
    private lateinit var settingsComputers: LinearLayout
    private lateinit var settingsFolder: TextView
    private lateinit var folderDefault: MaterialButton
    private lateinit var computerSwitch: TextView
    private lateinit var nav: BottomNavigationView
    private lateinit var pageTitle: TextView

    // Gösterilen sayfa: alt menüdeki sekmelerden biri ya da sağ üstteki düğmeyle açılan Ayarlar.
    private var shownPage = R.id.nav_link

    // Uygulama açılınca en son seçilen yoldan bir kez kendiliğinden bağlanılır (bkz. onResume).
    private var autoConnect = false

    // Telefonun Bluetooth ile eşleştiği bilgisayarlar. Köprü'ye eklenenler Prefs.computers'ta.
    private var bondedComputers: List<BluetoothDevice> = emptyList()
    private var selectedComputer = -1
    private var shownComputer: String? = null
    private var afterCameraPermission: (() -> Unit)? = null
    private var updatingCamera = false
    private var wasLive = false

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)
        prefs = Prefs(this)
        applySystemBarInsets(findViewById(R.id.root), includeBottom = false)

        chip = findViewById(R.id.link_chip)
        computerSwitch = findViewById(R.id.computer_switch)
        computerSwitch.setOnClickListener { showComputerPicker() }
        shownComputer = prefs.activeComputer?.id
        setUpNavigation()
        setUpLinkPage()
        setUpMicPage()
        setUpCameraPage()
        setUpRemotePage()
        setUpSharePage()
        setUpSettingsPage()
        // Ekranı gör yatay açılıyor, geri dönünce bu ekran yeniden kuruluyor: seçili sekme kaybolmasın.
        savedInstanceState?.getInt(STATE_PAGE, 0)?.takeIf { it in pages }?.let { showPage(it) }
        autoConnect = savedInstanceState == null

        if (MicControl.missingPermissions(this).isNotEmpty()) {
            requestPermissions(MicControl.missingPermissions(this), REQUEST_MIC)
        }
        if (prefs.keepConnected) startCompanion()
        handlePairingLink(intent)
        handlePageIntent(intent)
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        handlePairingLink(intent)
        handlePageIntent(intent)
    }

    // Bildirime dokunuldu: o bildirimin anlattığı sekme açılır (mikrofon, kamera, dosya, bağlantı).
    private fun handlePageIntent(intent: Intent?) {
        val page = when (Pages.of(intent)) {
            Pages.LINK -> R.id.nav_link
            Pages.MIC -> R.id.nav_mic
            Pages.CAMERA -> R.id.nav_camera
            Pages.SHARE -> R.id.nav_share
            else -> return
        }
        showPage(page)
    }

    // Pano ancak uygulama öndeyken okunabiliyor: telefonda kopyalanan yazı Köprü açılınca bilgisayara geçer.
    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus) ClipboardSync.offer(this)
    }

    override fun onSaveInstanceState(outState: Bundle) {
        super.onSaveInstanceState(outState)
        outState.putInt(STATE_PAGE, shownPage)
    }

    override fun onStart() {
        super.onStart()
        MicBus.onStatus = { renderMic() }
        MicBus.onLevel = { showLevel(it) }
        CameraBus.onStatus = { renderCamera() }
        SpeakerBus.onStatus = { renderSpeaker() }
        CompanionBus.onChange = {
            // Bağlantı bildirimin düğmesiyle kesilmiş olabilir.
            keepSwitch.isChecked = prefs.keepConnected
            renderChip()
            renderComputerName()
            renderFeatureTiles()
        }
        FileBus.onResult = { shareResult.text = it }
        FileBus.onProgress = { shareResult.text = it }
    }

    override fun onResume() {
        super.onResume()
        CompanionService.wake(this)
        syncComputer()
        if (autoConnect) {
            autoConnect = false
            if (!isLinked()) connect()
            renderChip()
        }
        renderCamera()
        renderSpeaker()
    }

    override fun onStop() {
        MicBus.onStatus = null
        MicBus.onLevel = null
        CameraBus.onStatus = null
        SpeakerBus.onStatus = null
        CompanionBus.onChange = null
        FileBus.onResult = null
        FileBus.onProgress = null
        super.onStop()
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, results: IntArray) {
        super.onRequestPermissionsResult(requestCode, permissions, results)
        if (requestCode in dataSwitches) {
            onDataPermissionResult(requestCode)
            return
        }
        if (requestCode == REQUEST_CAMERA) {
            val action = afterCameraPermission
            afterCameraPermission = null
            if (results.firstOrNull() == PackageManager.PERMISSION_GRANTED) {
                action?.invoke()
            } else {
                cameraStatus.setText(R.string.camera_needs_permission)
            }
        }
        loadComputers()
        renderMic()
    }

    @Deprecated("Yeni API AndroidX bağımlılığı istiyor; bu ekran için yeterli.")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        if (resultCode != Activity.RESULT_OK || data == null) return
        when (requestCode) {
            REQUEST_VOICE -> {
                val text = data.getStringArrayListExtra(RecognizerIntent.EXTRA_RESULTS)?.firstOrNull() ?: return
                typeOnComputer(text)
            }
            REQUEST_FILES -> sendPickedFiles(data)
            REQUEST_FOLDER -> useChosenFolder(data)
            REQUEST_SHARED_FOLDER -> useSharedFolder(data)
            REQUEST_SHARED_FOLDER_WRITE -> useSharedFolder(data, writable = true)
            REQUEST_SCAN -> data.getStringExtra(ScanActivity.EXTRA_LINK)?.let { Pairing.parse(it) }?.let { confirmPairing(it) }
        }
    }

    private fun setUpNavigation() {
        pages = mapOf(
            R.id.nav_link to findViewById(R.id.page_link),
            R.id.nav_mic to findViewById(R.id.page_mic),
            R.id.nav_camera to findViewById(R.id.page_camera),
            R.id.nav_remote to findViewById(R.id.page_remote),
            R.id.nav_share to findViewById(R.id.page_share),
            R.id.page_settings to findViewById(R.id.page_settings),
        )
        nav = findViewById(R.id.nav)
        pageTitle = findViewById(R.id.page_title)
        nav.setOnItemSelectedListener { item ->
            showPage(item.itemId)
            true
        }
        // Ayarlar alt menüde değil: açıkken hiçbir sekme seçili görünmez, herhangi birine dokununca oraya dönülür.
        nav.setOnItemReselectedListener { item -> if (shownPage != item.itemId) showPage(item.itemId) }
        findViewById<View>(R.id.open_settings).setOnClickListener { showPage(R.id.page_settings) }
        chip.setOnClickListener { showPage(R.id.nav_link) }
        showPage(R.id.nav_link)
    }

    private fun showPage(id: Int) {
        shownPage = id
        pages.forEach { (key, page) -> page.visibility = if (key == id) View.VISIBLE else View.GONE }
        val item = nav.menu.findItem(id)
        nav.menu.setGroupCheckable(0, item != null, true)
        if (item != null) {
            item.isChecked = true
            pageTitle.text = item.title
        } else {
            pageTitle.setText(R.string.nav_settings)
        }
        if (id == R.id.nav_share) renderNotifyButton()
    }

    private fun setUpLinkPage() {
        linkBridge = findViewById(R.id.link_bridge)
        linkTitle = findViewById(R.id.link_title)
        linkDetail = findViewById(R.id.link_detail)
        linkHelp = findViewById(R.id.link_help)
        linkToggle = findViewById(R.id.link_toggle)
        linkStop = findViewById(R.id.link_stop)
        linkModeHelp = findViewById(R.id.link_mode_help)
        linkGroup = findViewById(R.id.link_group)
        computerLayout = findViewById(R.id.computer_layout)
        computerMenu = findViewById(R.id.computer_menu)
        openBtSettings = findViewById(R.id.open_bt_settings)
        pairingRow = findViewById(R.id.pairing_row)
        pairingText = findViewById(R.id.pairing_text)
        scan = findViewById(R.id.scan)

        renderLinkMode()
        linkGroup.addOnButtonCheckedListener { _, id, checked ->
            if (!checked) return@addOnButtonCheckedListener
            val mode = when (id) {
                R.id.mode_wifi -> LinkMode.WIFI
                R.id.mode_internet -> LinkMode.INTERNET
                R.id.mode_usb -> LinkMode.USB
                else -> LinkMode.BLUETOOTH
            }
            // Bilgisayar değişince de buraya düşer; yol aynıysa kesilecek bir şey yoktur.
            if (mode == prefs.mode) return@addOnButtonCheckedListener

            // Tek yol kullanılır: eski yoldaki akışlar kapanır, yeni yoldan mikrofon beklenmeden bağlanılır.
            prefs.mode = mode
            stopStreams()
            loadComputers()
            connect()
            renderMic()
            renderChip()
        }
        linkToggle.setOnClickListener { onLinkToggle() }
        linkStop.setOnClickListener { disconnect() }

        computerMenu.setOnItemClickListener { _, _, position, _ ->
            selectedComputer = position
            bondedComputers.getOrNull(position)?.let {
                prefs.useBluetooth(it.address, it.name)
                syncComputer()
            }
        }
        openBtSettings.setOnClickListener { startActivity(Intent(Settings.ACTION_BLUETOOTH_SETTINGS)) }
        scan.setOnClickListener { openScanner() }

        val lan = LanSection(this, prefs, onPaired = ::useLanPairing, onUseKnown = ::useLanComputer)
        // Henüz Wi-Fi eşleşmesi yoksa ağ hemen aranır: bilgisayar görünürse kod okutmadan eklenebilir.
        if (prefs.computers.none { it.pairing != null }) lan.search()
    }

    // Ağda bulunan bilgisayar onayladı: kod okutulmuş gibi eklenir, seçilir ve Wi-Fi ile bağlanılır.
    private fun useLanPairing(pairing: Pairing) {
        prefs.addPairing(pairing)
        useWifiNow()
    }

    // Eşleşmiş bilgisayar ağda bulundu: o seçilir ve Wi-Fi ile bağlanılır. Aramanın cevabındaki adres doğrulanmamıştır,
    // kaydedilmez: kayıtlı adres cevap vermezse bağlantı bilgisayarı parmak iziyle yeniden arar ve adresi ancak
    // sertifikası doğrulandıktan sonra kaydeder (bkz. Links.openWifi).
    private fun useLanComputer(computer: Computer) {
        prefs.select(computer.id)
        useWifiNow()
    }

    private fun useWifiNow() {
        if (prefs.mode != LinkMode.WIFI) {
            prefs.mode = LinkMode.WIFI
            stopStreams()
        }
        syncComputer()
        connect()
        renderChip()
    }

    private fun setUpMicPage() {
        qualityMenu = findViewById(R.id.quality_menu)
        micButton = findViewById(R.id.mic_button)
        micIcon = findViewById(R.id.mic_icon)
        micLabel = findViewById(R.id.mic_label)
        micRing = findViewById(R.id.mic_ring)
        micStatus = findViewById(R.id.mic_status)
        level = findViewById(R.id.level)
        mute = findViewById(R.id.mute)
        pttHold = findViewById(R.id.ptt_hold)
        pttSwitch = findViewById(R.id.ptt_switch)
        speakerToggle = findViewById(R.id.speaker_toggle)
        speakerStatus = findViewById(R.id.speaker_status)


        val qualityNames = resources.getStringArray(R.array.quality_names)
        qualityMenu.setSimpleItems(qualityNames)
        val qualityIndex = QUALITY_RATES.indexOf(prefs.sampleRate).coerceAtLeast(0)
        qualityMenu.setText(qualityNames[qualityIndex], false)
        qualityMenu.setOnItemClickListener { _, _, position, _ -> prefs.sampleRate = QUALITY_RATES[position] }

        micButton.setOnClickListener { onMicToggle() }
        mute.setOnClickListener { MicBus.requestMute(!MicBus.muted) }

        pttSwitch.isChecked = prefs.pushToTalk
        pttSwitch.setOnCheckedChangeListener { _, checked ->
            prefs.pushToTalk = checked
            if (MicBus.phase == MicPhase.LIVE) MicBus.requestMute(checked)
            renderMic()
        }
        pttHold.setOnTouchListener { _, event ->
            when (event.actionMasked) {
                MotionEvent.ACTION_DOWN -> MicBus.requestMute(false)
                MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> MicBus.requestMute(true)
            }
            false
        }

        speakerToggle.setOnClickListener { onSpeakerToggle() }
    }

    private fun setUpCameraPage() {
        cameraStatus = findViewById(R.id.camera_status)
        cameraToggle = findViewById(R.id.camera_toggle)
        cameraSwitch = findViewById(R.id.camera_switch)
        cameraPhoto = findViewById(R.id.camera_photo)
        cameraRecord = findViewById(R.id.camera_record)
        cameraRecord.setOnClickListener { sendCameraAction(CameraService.ACTION_RECORD) }
        torchSwitch = findViewById(R.id.torch_switch)
        hdSwitch = findViewById(R.id.hd_switch)
        zoomLabel = findViewById(R.id.zoom_label)
        zoomSlider = findViewById(R.id.zoom_slider)

        cameraToggle.setOnClickListener { onCameraToggle() }
        cameraSwitch.setOnClickListener {
            prefs.frontCamera = !prefs.frontCamera
            renderCamera()
            sendCameraAction(CameraService.ACTION_SWITCH)
        }
        cameraPhoto.setOnClickListener {
            if (CameraBus.phase == CameraPhase.LIVE) {
                sendCameraAction(CameraService.ACTION_PHOTO)
                cameraStatus.setText(R.string.camera_photo_sent)
            }
        }
        torchSwitch.setOnCheckedChangeListener { _, _ ->
            if (!updatingCamera) sendCameraAction(CameraService.ACTION_TORCH)
        }
        hdSwitch.isChecked = prefs.hdCamera
        hdSwitch.setOnCheckedChangeListener { _, checked ->
            prefs.hdCamera = checked
            sendCameraAction(CameraService.ACTION_SWITCH)
        }
        zoomSlider.addOnChangeListener { _, value, fromUser ->
            showZoom(value)
            if (fromUser && CameraBus.isWorking) {
                startService(
                    Intent(this, CameraService::class.java)
                        .setAction(CameraService.ACTION_ZOOM)
                        .putExtra(CameraService.EXTRA_ZOOM, value),
                )
            }
        }
        showZoom(zoomSlider.value)
    }

    private fun setUpRemotePage() {
        remoteResult = findViewById(R.id.remote_result)
        setUpTile(R.id.tile_touchpad, R.drawable.ic_keyboard, R.string.touchpad_title, R.string.touchpad_text) {
            openControlScreen(TouchpadActivity::class.java)
        }
        setUpTile(R.id.tile_manage, R.drawable.ic_computer, R.string.manage, R.string.manage_text) {
            openControlScreen(ControlActivity::class.java)
        }
        setUpTile(R.id.tile_sound, R.drawable.ic_volume, R.string.sound_title, R.string.sound_text) {
            openControlScreen(SoundActivity::class.java)
        }
        setUpTile(R.id.tile_screen, R.drawable.ic_cast, R.string.screen_title, R.string.screen_text) {
            openControlScreen(ScreenActivity::class.java)
        }
        setUpTile(R.id.tile_presenter, R.drawable.ic_slideshow, R.string.presenter_title, R.string.presenter_text) {
            openControlScreen(PresenterActivity::class.java)
        }
        setUpTile(R.id.tile_tablet, R.drawable.ic_pen, R.string.tablet_title, R.string.tablet_text) {
            openControlScreen(TabletActivity::class.java)
        }
        setUpTile(R.id.tile_voice, R.drawable.ic_mic, R.string.voice_title, R.string.voice_text, opensScreen = false) { startVoiceTyping() }
        setUpTile(R.id.tile_wake, R.drawable.ic_power, R.string.wake_title, R.string.wake_text, opensScreen = false) { wakeComputer() }
        setUpTile(R.id.tile_tv, R.drawable.ic_tv, R.string.tv_title, R.string.tv_text) {
            startActivity(Intent(this, TvActivity::class.java))
        }
        setUpTile(R.id.tile_lights, R.drawable.ic_lightbulb, R.string.lights_title, R.string.lights_text) {
            openControlScreen(LightsActivity::class.java)
        }
        lightsTile = findViewById(R.id.tile_lights)
    }

    // Işık denetleyicisi olmayan bilgisayarda o menü hiç görünmez.
    private fun renderFeatureTiles() {
        val computer = prefs.activeComputer
        lightsTile.visibility = if (computer?.lights == true) View.VISIBLE else View.GONE
    }

    // Sürekli bağlantı kapalıyken bilgisayarın ışıkları bilinmez: uygulama açılınca bir kez sorulur.
    // Bilgisayara ulaşılamazsa ekrana her dönüşte yeniden denenir.
    private fun checkFeatures() {
        val id = prefs.activeComputer?.id ?: return
        if (!checkedComputers.add(id)) return
        thread(name = "ozellik-sor") {
            val list = try {
                ControlLink.requestOnce(this, "list")
            } catch (_: IOException) {
                null
            } catch (_: SecurityException) {
                // Bluetooth izni verilmemiş.
                null
            }
            runOnUiThread {
                when {
                    list == null -> checkedComputers.remove(id)
                    // Bu arada başka bilgisayar seçildiyse yanıt ona yazılmaz.
                    prefs.activeComputer?.id == id -> ControlLink.rememberComputer(this, list)
                }
                if (!isDestroyed) {
                    renderComputerName()
                    renderFeatureTiles()
                }
            }
        }
    }

    private fun setUpTile(id: Int, icon: Int, title: Int, text: Int, opensScreen: Boolean = true, action: () -> Unit) {
        val tile = findViewById<View>(id)
        tile.findViewById<ImageView>(R.id.tile_icon).setImageResource(icon)
        tile.findViewById<TextView>(R.id.tile_title).setText(title)
        tile.findViewById<TextView>(R.id.tile_text).setText(text)
        tile.findViewById<View>(R.id.tile_chevron).visibility = if (opensScreen) View.VISIBLE else View.GONE
        tile.setOnClickListener { action() }
    }

    private fun setUpSharePage() {
        shareResult = findViewById(R.id.share_result)
        notifyButton = findViewById(R.id.notify_button)
        findViewById<View>(R.id.clip_send).setOnClickListener { sendClipboard() }
        findViewById<View>(R.id.clip_get).setOnClickListener { fetchClipboard() }
        findViewById<View>(R.id.file_send).setOnClickListener { pickFiles() }
        // Bildirim erişimi Android'de tektir, ama bildirimler sadece izin verilen bilgisayara gider (bkz. Grants).
        notifyButton.setOnClickListener {
            val computer = prefs.activeComputer
            val open = { startActivity(Intent(Settings.ACTION_NOTIFICATION_LISTENER_SETTINGS)) }
            when {
                !NotificationForwarder.isAllowed(this) ->
                    disclose(R.string.disclosure_notifications_title, R.string.disclosure_notifications, onAccept = {
                        computer?.let {
                            pendingGrant = PendingGrant(it.id, { NotificationForwarder.isAllowed(this) }) { grants ->
                                grants.copy(notifications = true)
                            }
                        }
                        open()
                    })
                computer != null && !computer.grants.notifications -> {
                    prefs.updateGrants(computer.id) { it.copy(notifications = true) }
                    renderNotifyButton()
                    renderGrants()
                }
                else -> open()
            }
        }
        findViewById<View>(R.id.pc_notify_open).setOnClickListener {
            rememberComputer()
            startActivity(Intent(this, PcNotificationsActivity::class.java))
        }
        renderNotifyButton()
    }

    private fun setUpSettingsPage() {
        keepSwitch = findViewById(R.id.keep_switch)
        autoMicSwitch = findViewById(R.id.automic_switch)
        settingsComputers = findViewById(R.id.settings_computers)

        keepSwitch.isChecked = prefs.keepConnected
        keepSwitch.setOnCheckedChangeListener { _, checked ->
            prefs.keepConnected = checked
            if (checked) startCompanion() else CompanionService.stop(this)
            renderChip()
        }
        autoMicSwitch.isChecked = prefs.autoMic
        autoMicSwitch.setOnCheckedChangeListener { _, checked -> prefs.autoMic = checked }
        findViewById<MaterialSwitch>(R.id.clipboard_switch).apply {
            isChecked = prefs.autoClipboard
            setOnCheckedChangeListener { _, checked -> prefs.autoClipboard = checked }
        }
        setUpDataSwitches()
        setUpServiceGrants()
        findViewById<View>(R.id.remote_input_open).setOnClickListener {
            val open = { startActivity(Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS)) }
            if (RemoteInputService.isEnabled(this)) {
                open()
            } else {
                disclose(R.string.disclosure_accessibility_title, R.string.disclosure_accessibility, onAccept = open)
            }
        }
        findViewById<View>(R.id.folder_share_choose).setOnClickListener {
            @Suppress("DEPRECATION")
            startActivityForResult(Intent(Intent.ACTION_OPEN_DOCUMENT_TREE), REQUEST_SHARED_FOLDER)
        }
        findViewById<View>(R.id.folder_share_stop).setOnClickListener {
            val computer = prefs.activeComputer ?: return@setOnClickListener
            prefs.updateGrants(computer.id) { it.copy(folder = null, folderWritable = false) }
            releaseSharedFolder(computer.grants.folder)
            renderSharedFolder()
        }
        findViewById<MaterialSwitch>(R.id.folder_share_write).setOnCheckedChangeListener { _, checked ->
            val computer = prefs.activeComputer
            if (renderingGrants || computer == null) return@setOnCheckedChangeListener
            when {
                !checked -> prefs.updateGrants(computer.id) { it.copy(folderWritable = false) }
                SharedFolder.hasWriteGrant(this, computer.grants.folder) ->
                    prefs.updateGrants(computer.id) { it.copy(folderWritable = true) }
                else -> askSharedFolderWrite()
            }
            renderSharedFolder()
        }
        renderGrants()

        findViewById<View>(R.id.settings_scan).setOnClickListener { addComputer() }

        settingsFolder = findViewById(R.id.settings_folder_text)
        folderDefault = findViewById(R.id.settings_folder_default)
        findViewById<View>(R.id.settings_folder_choose).setOnClickListener {
            @Suppress("DEPRECATION")
            startActivityForResult(Intent(Intent.ACTION_OPEN_DOCUMENT_TREE), REQUEST_FOLDER)
        }
        folderDefault.setOnClickListener {
            releaseChosenFolder()
            prefs.downloadFolder = null
            renderFolder()
        }
        renderFolder()

        val addTile = findViewById<MaterialButton>(R.id.add_tile)
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU) {
            addTile.visibility = View.GONE
        } else {
            addTile.setOnClickListener {
                getSystemService(StatusBarManager::class.java).requestAddTileService(
                    ComponentName(this, MicTileService::class.java),
                    getString(R.string.tile_label),
                    Icon.createWithResource(this, R.drawable.ic_brand),
                    mainExecutor,
                ) { }
            }
        }

        val version = packageManager.getPackageInfo(packageName, 0).versionName.orEmpty()
        findViewById<TextView>(R.id.about_text).text = getString(R.string.about, version)
    }

    // Hassas veri seçenekleri: açılınca gereken Android izni sorulur; verilmezse seçenek kapalı kalır. Aramada müziği
    // duraklatmak dışındakiler seçili bilgisayarın izinleridir (bkz. Grants): her bilgisayar için ayrı saklanır.
    private class DataSwitch(
        val switch: MaterialSwitch,
        val permissions: Array<String>,
        val current: () -> Boolean,
        val store: (Boolean) -> Unit,
    )

    private val dataSwitches = mutableMapOf<Int, DataSwitch>()

    // Anahtarlar seçili bilgisayarın izinleriyle doldurulurken dinleyicileri bir şey yapmaz (açıklama da sorulmaz).
    private var renderingGrants = false

    private inline fun quietly(block: () -> Unit) {
        val was = renderingGrants
        renderingGrants = true
        try {
            block()
        } finally {
            renderingGrants = was
        }
    }

    // Seçili bilgisayarın bir izni değişir.
    private fun setGrant(change: (Grants) -> Grants) {
        val computer = prefs.activeComputer ?: return
        prefs.updateGrants(computer.id, change)
    }

    // disclosure: veri bilgisayara gidiyorsa açılmadan önce gösterilen açıklama (başlık, metin); kabul edilmezse kapalı kalır.
    private fun setUpDataSwitches() {
        fun add(
            id: Int,
            request: Int,
            permissions: Array<String>,
            disclosure: Pair<Int, Int>?,
            current: () -> Boolean,
            store: (Boolean) -> Unit,
        ) {
            val switch = findViewById<MaterialSwitch>(id)
            dataSwitches[request] = DataSwitch(switch, permissions, current, store)
            fun enable() {
                if (PhoneData.granted(this, *permissions)) store(true) else requestPermissions(permissions, request)
            }
            switch.setOnCheckedChangeListener { _, checked ->
                when {
                    renderingGrants -> Unit
                    !checked -> store(false)
                    disclosure == null -> enable()
                    else -> disclose(disclosure.first, disclosure.second, onAccept = ::enable) { switch.isChecked = false }
                }
            }
        }
        fun granted(read: (Grants) -> Boolean): () -> Boolean = { prefs.activeComputer?.grants?.let(read) == true }

        add(R.id.data_calls_switch, REQUEST_CALLS, PhoneData.CALL_PERMISSIONS,
            R.string.disclosure_calls_title to R.string.disclosure_calls, granted { it.calls }) { on ->
            setGrant { it.copy(calls = on) }
        }
        add(R.id.data_pause_switch, REQUEST_PAUSE, PhoneData.PAUSE_PERMISSIONS, null, { prefs.pauseOnCall }) {
            prefs.pauseOnCall = it
        }
        add(R.id.data_sms_switch, REQUEST_SMS, PhoneData.SMS_READ_PERMISSIONS,
            R.string.disclosure_sms_title to R.string.disclosure_sms, granted { it.smsRead }) { on ->
            setGrant { it.copy(smsRead = on) }
        }
        add(R.id.data_sms_send_switch, REQUEST_SMS_SEND, PhoneData.SMS_SEND_PERMISSIONS,
            R.string.disclosure_sms_send_title to R.string.disclosure_sms_send, granted { it.smsSend }) { on ->
            setGrant { it.copy(smsSend = on) }
        }
        add(R.id.data_contacts_switch, REQUEST_CONTACTS, PhoneData.CONTACT_PERMISSIONS,
            R.string.disclosure_contacts_title to R.string.disclosure_contacts, granted { it.contacts }) { on ->
            setGrant { it.copy(contacts = on) }
        }

        val result = findViewById<TextView>(R.id.data_result)
        findViewById<View>(R.id.data_wipe).setOnClickListener {
            val sent = CompanionBus.connected
            if (sent) CompanionService.send("wipe", "")
            result.setText(if (sent) R.string.data_wiped else R.string.control_not_connected)
            result.visibility = View.VISIBLE
        }
    }

    // Google Play kuralı: hassas veriye erişen bir izin istenmeden önce neyin alındığı, nereye gittiği açıkça
    // söylenir ve kullanıcının onayı alınır. Pencere geri tuşuyla kapanırsa kabul edilmemiş sayılır.
    private fun disclose(title: Int, message: Int, onAccept: () -> Unit, onDecline: () -> Unit = {}) {
        var accepted = false
        MaterialAlertDialogBuilder(this)
            .setTitle(title)
            .setMessage(message)
            .setPositiveButton(R.string.disclosure_accept) { _, _ ->
                accepted = true
                onAccept()
            }
            .setNegativeButton(R.string.disclosure_decline, null)
            .setOnDismissListener { if (!accepted) onDecline() }
            .show()
    }

    // Android'in ayar ekranından dönülünce verilecek izin: erişim orada gerçekten açıldıysa o bilgisayara verilir.
    private class PendingGrant(val computerId: String, val enabled: () -> Boolean, val change: (Grants) -> Grants)

    private var pendingGrant: PendingGrant? = null

    // Bildirimler ve fare-klavye: Android izni ayar ekranından verilir. Açılırken izin yoksa önce açıklama gösterilir,
    // kabul edilince Android'in ayar ekranı açılır; dönüldüğünde erişim açılmışsa bu bilgisayara izin verilir.
    private fun setUpServiceGrants() {
        fun add(
            id: Int,
            enabled: () -> Boolean,
            disclosure: Pair<Int, Int>,
            settings: String,
            change: (Grants, Boolean) -> Grants,
        ) {
            val switch = findViewById<MaterialSwitch>(id)
            switch.setOnCheckedChangeListener { _, checked ->
                val computer = prefs.activeComputer
                when {
                    renderingGrants || computer == null -> Unit
                    !checked || enabled() -> setGrant { change(it, checked) }
                    else -> disclose(disclosure.first, disclosure.second, onAccept = {
                        pendingGrant = PendingGrant(computer.id, enabled) { change(it, true) }
                        startActivity(Intent(settings))
                    }) { switch.isChecked = false }
                }
                renderNotifyButton()
            }
        }
        add(R.id.grant_notifications_switch, { NotificationForwarder.isAllowed(this) },
            R.string.disclosure_notifications_title to R.string.disclosure_notifications,
            Settings.ACTION_NOTIFICATION_LISTENER_SETTINGS) { grants, on -> grants.copy(notifications = on) }
        add(R.id.grant_remote_input_switch, { RemoteInputService.isEnabled(this) },
            R.string.disclosure_accessibility_title to R.string.disclosure_accessibility,
            Settings.ACTION_ACCESSIBILITY_SETTINGS) { grants, on -> grants.copy(remoteInput = on) }
    }

    // Seçili bilgisayarın izinleri. Anahtar, hem bu bilgisayara izin verildiyse hem Android izni varsa açık görünür.
    private fun renderGrants() {
        pendingGrant?.let { pending ->
            pendingGrant = null
            if (pending.enabled()) prefs.updateGrants(pending.computerId, pending.change)
        }
        val computer = prefs.activeComputer
        findViewById<View>(R.id.grants_card).visibility = if (computer == null) View.GONE else View.VISIBLE
        computer?.let { findViewById<TextView>(R.id.grants_title).text = getString(R.string.grants_title, it.name) }
        val grants = computer?.grants ?: Grants()
        quietly {
            dataSwitches.values.forEach { it.switch.isChecked = it.current() && PhoneData.granted(this, *it.permissions) }
            findViewById<MaterialSwitch>(R.id.grant_notifications_switch).isChecked =
                grants.notifications && NotificationForwarder.isAllowed(this)
            findViewById<MaterialSwitch>(R.id.grant_remote_input_switch).isChecked =
                grants.remoteInput && RemoteInputService.isEnabled(this)
        }
        renderSharedFolder()
    }

    private fun onDataPermissionResult(request: Int) {
        val item = dataSwitches[request] ?: return
        val granted = PhoneData.granted(this, *item.permissions)
        item.store(granted)
        quietly { item.switch.isChecked = granted }
        if (!granted) {
            findViewById<TextView>(R.id.data_result).apply {
                setText(R.string.data_denied)
                visibility = View.VISIBLE
            }
        }
    }

    private fun startCompanion() {
        rememberComputer()
        CompanionService.start(this)
    }

    // Seçili yoldan hemen bağlanır, kullanıcı kesene kadar bağlı kalır. Bağlanacak yer yoksa sadece eski yol kapanır.
    private fun connect() {
        val ready = rememberComputer()
        when {
            prefs.keepConnected -> CompanionService.reconnect(this)
            ready -> keepSwitch.isChecked = true
        }
    }

    // Ana düğme duruma göre bağlar, bağlanamayınca beklemeden yeniden dener, bağlıyken bağlantıyı keser.
    private fun onLinkToggle() {
        when {
            !isLinked() -> connect()
            linkState() == R.string.chip_failed -> retryNow()
            else -> disconnect()
        }
        renderChip()
    }

    // Açık akışlar ve sürekli bağlantı birlikte kapanır. Yeniden bağlanmak kullanıcıya kalır.
    private fun disconnect() {
        stopStreams()
        keepSwitch.isChecked = false
        renderChip()
    }

    // Arka plandaki bağlantı bir sonraki denemeyi beklemeden hemen yeniden dener.
    private fun retryNow() {
        if (prefs.keepConnected) CompanionService.reconnect(this) else connect()
    }

    private fun isLinked() = prefs.keepConnected || MicBus.isWorking || SpeakerBus.isWorking || CameraBus.isWorking

    // Seçili bilgisayar değiştiyse eskisine giden akışlar durur, yenisine bağlanılır.
    private fun syncComputer() {
        val current = prefs.activeComputer?.id
        if (current != shownComputer) {
            shownComputer = current
            stopStreams()
            connect()
        }

        renderComputerName()
        renderFeatureTiles()
        checkFeatures()
        renderLinkMode()
        loadComputers()
        renderMic()
        renderSettings()
    }

    private fun stopStreams() {
        if (MicBus.isWorking) MicControl.stop(this)
        if (SpeakerBus.isWorking) startService(Intent(this, SpeakerService::class.java).setAction(SpeakerService.ACTION_STOP))
        if (CameraBus.isWorking) sendCameraAction(CameraService.ACTION_STOP)
    }

    private fun renderComputerName() {
        computerSwitch.text = prefs.activeComputer?.name ?: getString(R.string.computers_add)
    }

    private fun renderLinkMode() {
        linkGroup.check(
            when (prefs.mode) {
                LinkMode.BLUETOOTH -> R.id.mode_bluetooth
                LinkMode.WIFI -> R.id.mode_wifi
                LinkMode.INTERNET -> R.id.mode_internet
                LinkMode.USB -> R.id.mode_usb
            },
        )
    }

    private fun showComputerPicker() {
        val list = prefs.computers
        if (list.isEmpty()) {
            addComputer()
            return
        }

        val active = prefs.activeComputer?.id
        MaterialAlertDialogBuilder(this)
            .setTitle(R.string.computers_title)
            .setSingleChoiceItems(list.map { it.name }.toTypedArray(), list.indexOfFirst { it.id == active }) { dialog, which ->
                prefs.select(list[which].id)
                syncComputer()
                dialog.dismiss()
            }
            .setPositiveButton(R.string.computers_add) { _, _ -> addComputer() }
            .setNeutralButton(R.string.computers_manage) { _, _ -> showPage(R.id.page_settings) }
            .show()
    }

    // Kodla Wi-Fi ve USB için, listeden Bluetooth için eklenir. Bluetooth'ta eklenecek yeni bilgisayar yoksa doğrudan kod okutulur.
    private fun addComputer() {
        loadComputers()
        val added = prefs.computers.mapNotNull { it.bluetooth }
        val devices = bondedComputers.filter { it.address !in added }
        if (devices.isEmpty()) {
            openScanner()
            return
        }

        val choices = listOf(getString(R.string.computers_add_code)) +
            devices.map { getString(R.string.computers_add_bluetooth, it.name.orEmpty()) }
        MaterialAlertDialogBuilder(this)
            .setTitle(R.string.computers_add)
            .setItems(choices.toTypedArray()) { _, which ->
                if (which == 0) {
                    openScanner()
                } else {
                    val device = devices[which - 1]
                    prefs.useBluetooth(device.address, device.name)
                    syncComputer()
                }
            }
            .show()
    }

    private fun renderComputers() {
        settingsComputers.removeAllViews()
        val active = prefs.activeComputer?.id
        prefs.computers.forEach { computer ->
            val row = layoutInflater.inflate(R.layout.item_computer, settingsComputers, false)
            row.findViewById<TextView>(R.id.computer_name).text = computer.name
            row.findViewById<TextView>(R.id.computer_detail).text = listOfNotNull(
                computer.pairing?.host,
                computer.bluetooth?.let { getString(R.string.mode_bluetooth) },
            ).joinToString("  ·  ")
            row.findViewById<View>(R.id.computer_active).visibility = if (computer.id == active) View.VISIBLE else View.INVISIBLE
            row.setOnClickListener { showComputerActions(computer) }
            settingsComputers.addView(row)
        }
    }

    private fun showComputerActions(computer: Computer) {
        val actions = arrayOf(
            getString(R.string.computers_use),
            getString(R.string.computers_rename),
            getString(R.string.computers_remove),
        )
        MaterialAlertDialogBuilder(this)
            .setTitle(computer.name)
            .setItems(actions) { _, which ->
                when (which) {
                    0 -> {
                        prefs.select(computer.id)
                        syncComputer()
                    }
                    1 -> showRenameComputer(computer)
                    else -> confirmRemoveComputer(computer)
                }
            }
            .show()
    }

    private fun showRenameComputer(computer: Computer) {
        val padding = (DIALOG_PADDING_DP * resources.displayMetrics.density).toInt()
        val input = EditText(this).apply {
            setText(computer.name)
            setSingleLine()
            setSelection(computer.name.length)
        }
        val holder = FrameLayout(this).apply {
            setPadding(padding, padding / 2, padding, 0)
            addView(input)
        }
        MaterialAlertDialogBuilder(this)
            .setTitle(R.string.computers_rename)
            .setView(holder)
            .setPositiveButton(R.string.computers_save) { _, _ ->
                val name = input.text.toString().trim()
                if (name.isNotEmpty()) prefs.rename(computer.id, name)
                syncComputer()
            }
            .setNegativeButton(R.string.pair_cancel, null)
            .show()
    }

    private fun confirmRemoveComputer(computer: Computer) {
        MaterialAlertDialogBuilder(this)
            .setTitle(getString(R.string.computers_remove_title, computer.name))
            .setMessage(R.string.computers_remove_note)
            .setPositiveButton(R.string.computers_remove) { _, _ ->
                prefs.remove(computer.id)
                releaseSharedFolder(computer.grants.folder)
                PcNotificationsActivity.cacheFile(this, computer.id).delete()
                syncComputer()
            }
            .setNegativeButton(R.string.pair_cancel, null)
            .show()
    }

    private fun renderFolder() {
        settingsFolder.text = getString(R.string.settings_folder_current, FileTransferService.folderLabel(this))
        folderDefault.visibility = if (prefs.downloadFolder != null) View.VISIBLE else View.GONE
    }

    // Servis uygulama kapalıyken de yazabilsin diye izin kalıcı alınır.
    private fun useChosenFolder(data: Intent) {
        val tree = data.data ?: return
        try {
            contentResolver.takePersistableUriPermission(
                tree, Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION,
            )
        } catch (_: SecurityException) {
            settingsFolder.setText(R.string.settings_folder_failed)
            return
        }
        if (prefs.downloadFolder != tree.toString()) releaseChosenFolder()
        prefs.downloadFolder = tree.toString()
        renderFolder()
    }

    // Seçili bilgisayarın görebileceği klasör. Android okuma ve yazma iznini birlikte verir, ikisi de kalıcı alınır;
    // bilgisayar yazmayı ancak kullanıcı "dosya atabilsin"i açınca kullanabilir.
    private fun useSharedFolder(data: Intent, writable: Boolean = false) {
        val computer = prefs.activeComputer ?: return
        val tree = data.data ?: return
        try {
            contentResolver.takePersistableUriPermission(
                tree, Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION,
            )
        } catch (_: SecurityException) {
            try {
                contentResolver.takePersistableUriPermission(tree, Intent.FLAG_GRANT_READ_URI_PERMISSION)
            } catch (_: SecurityException) {
                return
            }
        }
        val chosen = tree.toString()
        val old = computer.grants.folder
        prefs.updateGrants(computer.id) {
            it.copy(folder = chosen, folderWritable = if (writable) SharedFolder.hasWriteGrant(this, chosen) else it.folderWritable)
        }
        if (old != chosen) releaseSharedFolder(old)
        renderSharedFolder()
    }

    // Klasör eski sürümde sadece okuma izniyle seçildiyse Android yazma iznini ancak klasör yeniden seçilince verir.
    private fun askSharedFolderWrite() {
        val intent = Intent(Intent.ACTION_OPEN_DOCUMENT_TREE)
        prefs.activeComputer?.grants?.folder?.let(Uri::parse)?.let { tree ->
            intent.putExtra(
                DocumentsContract.EXTRA_INITIAL_URI,
                DocumentsContract.buildDocumentUriUsingTree(tree, DocumentsContract.getTreeDocumentId(tree)),
            )
        }
        @Suppress("DEPRECATION")
        startActivityForResult(intent, REQUEST_SHARED_FOLDER_WRITE)
    }

    // Klasör artık hiçbir bilgisayarla paylaşılmıyorsa Android'in izni bırakılır. İndirme klasörüyle ya da başka bir
    // bilgisayarın klasörüyle aynıysa onların izni de bu olduğundan bırakılmaz.
    private fun releaseSharedFolder(tree: String?) {
        if (tree == null || tree == prefs.downloadFolder || prefs.folderInUse(tree)) return
        try {
            contentResolver.releasePersistableUriPermission(
                Uri.parse(tree), Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION,
            )
        } catch (_: SecurityException) {
            // İzin zaten kalkmış.
        }
    }

    private fun renderSharedFolder() {
        val grants = prefs.activeComputer?.grants ?: Grants()
        val label = SharedFolder.label(grants.folder)
        findViewById<TextView>(R.id.folder_share_text).text =
            if (label == null) getString(R.string.folder_share_none) else getString(R.string.folder_share_current, label)
        findViewById<View>(R.id.folder_share_stop).visibility = if (label == null) View.GONE else View.VISIBLE
        val shared = if (label == null) View.GONE else View.VISIBLE
        val write = findViewById<MaterialSwitch>(R.id.folder_share_write)
        write.visibility = shared
        quietly { write.isChecked = label != null && SharedFolder.writable(this, grants) }
        findViewById<View>(R.id.folder_share_write_note).visibility = shared
    }

    // Bir bilgisayarın paylaştığı klasörse izni bırakılmaz.
    private fun releaseChosenFolder() {
        val tree = prefs.downloadFolder ?: return
        if (prefs.folderInUse(tree)) return
        try {
            contentResolver.releasePersistableUriPermission(
                Uri.parse(tree), Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION,
            )
        } catch (_: SecurityException) {
            // İzin zaten kalkmış.
        }
    }

    @Suppress("DEPRECATION")
    private fun openScanner() = withCameraPermission {
        startActivityForResult(Intent(this, ScanActivity::class.java), REQUEST_SCAN)
    }

    private fun openControlScreen(screen: Class<out Activity>) {
        rememberComputer()
        startActivity(Intent(this, screen))
    }

    // Dışarıdan gelen bağlantı başka bir uygulamadan da gelebilir; sesin nereye gideceğini kullanıcı onaylar.
    private fun handlePairingLink(intent: Intent?) {
        if (intent?.action != Intent.ACTION_VIEW) return
        val pairing = intent.dataString?.let { Pairing.parse(it) } ?: return
        intent.action = null
        confirmPairing(pairing)
    }

    // Eşleşme bağlantısı (dışarıdan açılan ya da okutulan QR kod) kaydedilmeden önce sorulur: bilgisayarın adı, adresi ve
    // kimliğinin (sertifika parmak izi) başı gösterilir. Aynı kimlikte kayıtlı bilgisayar varsa onun güncelleneceği,
    // yoksa yeni bilgisayar ekleneceği söylenir; adı aynı olan başka bir kayda asla karıştırılmaz (bkz. Prefs.addPairing).
    private fun confirmPairing(pairing: Pairing) {
        val known = prefs.computerWithFingerprint(pairing.fingerprint)
        val name = pairing.name?.let(::plainName)?.takeIf { it.isNotEmpty() } ?: pairing.host
        val effect = if (known != null) getString(R.string.pair_update, known.name) else getString(R.string.pair_new)
        MaterialAlertDialogBuilder(this)
            .setTitle(if (known != null) R.string.pair_title_update else R.string.pair_title)
            .setMessage(getString(R.string.pair_message, name, pairing.host, shortFingerprint(pairing.fingerprint), effect))
            .setPositiveButton(if (known != null) R.string.pair_update_confirm else R.string.pair_confirm) { _, _ ->
                prefs.addPairing(pairing)
                syncComputer()
            }
            .setNegativeButton(R.string.pair_cancel, null)
            .setCancelable(false)
            .show()
    }

    // Bağlantıdaki ad başka bir uygulamadan gelebilir: denetim karakterleri atılır, uzunsa kısaltılır.
    private fun plainName(text: String): String =
        text.filter { !Character.isISOControl(it) && Character.getType(it) != Character.FORMAT.toInt() }.trim().take(NAME_LIMIT)

    // Parmak izinin başı, okunur gruplar halinde ("Yl3O hl44 CAAm").
    private fun shortFingerprint(fingerprint: String): String = fingerprint.take(SHORT_FINGERPRINT).chunked(4).joinToString(" ")

    private fun onMicToggle() {
        if (MicBus.isWorking) {
            MicControl.stop(this)
            return
        }

        val missing = MicControl.missingPermissions(this)
        if (missing.isNotEmpty()) {
            requestPermissions(missing, REQUEST_MIC)
            return
        }

        if (!rememberComputer()) return
        MicControl.start(this)
    }

    // Bluetooth'ta listeden seçili bilgisayarı kaydeder. Bağlanacak bir bilgisayar varsa true döner.
    private fun rememberComputer(): Boolean {
        if (prefs.mode != LinkMode.BLUETOOTH) return MicControl.isConfigured(this)
        val device = bondedComputers.getOrNull(selectedComputer) ?: return prefs.deviceAddress != null
        prefs.useBluetooth(device.address, device.name)
        return true
    }

    private fun onSpeakerToggle() {
        if (SpeakerBus.isWorking) {
            startService(Intent(this, SpeakerService::class.java).setAction(SpeakerService.ACTION_STOP))
            return
        }
        if (!rememberComputer()) {
            speakerStatus.setText(
                when {
                    prefs.mode == LinkMode.BLUETOOTH -> R.string.status_no_computer
                    prefs.pairing == null -> R.string.status_no_pairing
                    else -> R.string.status_no_remote
                },
            )
            return
        }
        SpeakerBus.status(true, getString(R.string.speaker_connecting))
        startForegroundService(Intent(this, SpeakerService::class.java))
    }

    private fun onCameraToggle() {
        if (CameraBus.isWorking) {
            sendCameraAction(CameraService.ACTION_STOP)
            return
        }
        if (prefs.mode == LinkMode.BLUETOOTH) {
            cameraStatus.setText(R.string.status_needs_network)
            return
        }
        if (prefs.pairing == null) {
            cameraStatus.setText(R.string.status_no_pairing)
            return
        }
        if (!MicControl.isConfigured(this)) {
            cameraStatus.setText(R.string.status_no_remote)
            return
        }
        withCameraPermission {
            CameraBus.status(CameraPhase.CONNECTING, getString(R.string.camera_connecting))
            startForegroundService(Intent(this, CameraService::class.java))
        }
    }

    private fun sendCameraAction(action: String) {
        if (CameraBus.isWorking) startService(Intent(this, CameraService::class.java).setAction(action))
    }

    private fun withCameraPermission(action: () -> Unit) {
        if (checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) {
            action()
        } else {
            afterCameraPermission = action
            requestPermissions(arrayOf(Manifest.permission.CAMERA), REQUEST_CAMERA)
        }
    }

    private fun startVoiceTyping() {
        val intent = Intent(RecognizerIntent.ACTION_RECOGNIZE_SPEECH)
            .putExtra(RecognizerIntent.EXTRA_LANGUAGE_MODEL, RecognizerIntent.LANGUAGE_MODEL_FREE_FORM)
            .putExtra(RecognizerIntent.EXTRA_LANGUAGE, Locale.getDefault().toLanguageTag())
            .putExtra(RecognizerIntent.EXTRA_PROMPT, getString(R.string.voice_prompt))
        try {
            @Suppress("DEPRECATION")
            startActivityForResult(intent, REQUEST_VOICE)
        } catch (_: ActivityNotFoundException) {
            remoteResult.setText(R.string.voice_missing)
        }
    }

    private fun typeOnComputer(text: String) {
        rememberComputer()
        thread(name = "sesle-yaz") {
            val message = try {
                ControlLink.sendOnce(this, "!text " + ControlLink.encodeText(text))
                R.string.voice_sent
            } catch (_: IOException) {
                R.string.control_not_connected
            }
            runOnUiThread { remoteResult.setText(message) }
        }
    }

    private fun wakeComputer() {
        val mac = prefs.macAddress
        if (mac == null) {
            remoteResult.setText(R.string.wake_no_mac)
            return
        }
        thread(name = "bilgisayari-ac") {
            val message = try {
                WakeOnLan.send(mac)
                R.string.wake_sent
            } catch (_: IOException) {
                R.string.wake_failed
            }
            runOnUiThread { remoteResult.setText(message) }
        }
    }

    private fun sendClipboard() {
        val clipboard = getSystemService(ClipboardManager::class.java)
        val text = clipboard.primaryClip?.takeIf { it.itemCount > 0 }?.getItemAt(0)?.coerceToText(this)?.toString()
        if (text.isNullOrEmpty()) {
            shareResult.setText(R.string.share_clip_empty)
            return
        }

        rememberComputer()
        thread(name = "pano-gonder") {
            val result = try {
                val reply = ControlLink.requestOnce(this, "clip-set " + ControlLink.encodeText(text))
                if (reply.optBoolean("ok")) reply.optString("message") else reply.optString("error")
            } catch (_: IOException) {
                getString(R.string.share_clip_failed)
            }
            runOnUiThread { shareResult.text = result }
        }
    }

    private fun fetchClipboard() {
        rememberComputer()
        thread(name = "pano-al") {
            val result = try {
                val reply = ControlLink.requestOnce(this, "clip-get")
                if (reply.optBoolean("ok")) {
                    val text = reply.optString("text")
                    runOnUiThread {
                        getSystemService(ClipboardManager::class.java)
                            .setPrimaryClip(ClipData.newPlainText(getString(R.string.app_name), text))
                    }
                    getString(R.string.share_clip_received)
                } else {
                    reply.optString("error")
                }
            } catch (_: IOException) {
                getString(R.string.share_clip_failed)
            }
            runOnUiThread { shareResult.text = result }
        }
    }

    private fun pickFiles() {
        if (prefs.pairing == null) {
            shareResult.setText(R.string.status_no_pairing)
            return
        }
        val intent = Intent(Intent.ACTION_OPEN_DOCUMENT)
            .addCategory(Intent.CATEGORY_OPENABLE)
            .setType("*/*")
            .putExtra(Intent.EXTRA_ALLOW_MULTIPLE, true)
        @Suppress("DEPRECATION")
        startActivityForResult(intent, REQUEST_FILES)
    }

    private fun sendPickedFiles(data: Intent) {
        val uris = arrayListOf<Uri>()
        data.data?.let { uris.add(it) }
        data.clipData?.let { clip ->
            for (i in 0 until clip.itemCount) uris.add(clip.getItemAt(i).uri)
        }
        if (uris.isEmpty()) return

        // Servis ekran kapansa da okuyabilsin.
        uris.forEach { uri ->
            try {
                contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION)
            } catch (_: SecurityException) {
                // Bu sağlayıcı kalıcı izin vermiyorsa kısa süreli izin yeterli olur.
            }
        }
        FileTransferService.upload(this, uris)
        shareResult.setText(R.string.file_working)
    }

    // Hangi yolun seçili olduğu ve bağlı olup olmadığı mikrofon kapalıyken de görünür.
    private fun linkState(): Int = when {
        MicBus.phase == MicPhase.LIVE -> R.string.chip_mic_live
        CompanionBus.connected || SpeakerBus.isWorking || CameraBus.phase == CameraPhase.LIVE -> R.string.chip_connected
        !isLinked() || !MicControl.isConfigured(this) -> R.string.chip_disconnected
        CompanionBus.failed -> R.string.chip_failed
        else -> R.string.chip_connecting
    }

    private fun renderChip() {
        val state = linkState()
        val path = when (prefs.mode) {
            LinkMode.BLUETOOTH -> R.string.mode_bluetooth
            LinkMode.WIFI -> R.string.mode_wifi
            LinkMode.INTERNET -> R.string.mode_internet
            LinkMode.USB -> R.string.mode_usb
        }
        chip.text = getString(R.string.chip_state, getString(state), getString(path))
        renderLinkPage(state, path)
    }

    // Bağlantı sayfası: ne durumda olduğu, neden bağlanamadığı ve şimdi ne yapılabileceği.
    private fun renderLinkPage(state: Int, path: Int) {
        val pairing = prefs.pairing
        val mode = prefs.mode
        // Bağlanmak için eksik olan bir şey varsa önce o anlatılır.
        val missing = when {
            mode != LinkMode.BLUETOOTH && pairing == null -> R.string.link_help_no_pairing
            mode == LinkMode.INTERNET && pairing?.remote == null -> R.string.link_help_no_remote
            mode == LinkMode.BLUETOOTH && !isReady() -> R.string.link_help_no_computer
            else -> null
        }
        val showMissing = missing != null && state == R.string.chip_disconnected

        linkTitle.text = when {
            showMissing && mode == LinkMode.BLUETOOTH -> getString(R.string.link_title_no_computer)
            showMissing -> getString(R.string.link_title_no_pairing)
            state == R.string.chip_connecting -> getString(R.string.link_title_connecting)
            else -> getString(state)
        }
        linkTitle.setTextColor(
            when (state) {
                R.string.chip_mic_live, R.string.chip_connected ->
                    MaterialColors.getColor(linkTitle, com.google.android.material.R.attr.colorPrimary)
                R.string.chip_failed -> getColor(R.color.live)
                else -> MaterialColors.getColor(linkTitle, com.google.android.material.R.attr.colorOnSurface)
            },
        )
        linkBridge.state = when (state) {
            R.string.chip_mic_live, R.string.chip_connected -> BridgeView.State.CONNECTED
            R.string.chip_failed -> BridgeView.State.FAILED
            R.string.chip_connecting -> BridgeView.State.CONNECTING
            else -> BridgeView.State.IDLE
        }

        // Bilgisayarın adı, yol ve Wi-Fi'da o an bilinen adres: neye bağlanılmaya çalışıldığı hep görünür.
        val address = if (mode == LinkMode.WIFI) pairing?.host else null
        linkDetail.text = listOfNotNull(prefs.activeComputer?.name, getString(path), address).joinToString(" · ")

        linkHelp.setText(
            when {
                showMissing -> missing!!
                state == R.string.chip_mic_live -> R.string.link_help_mic_live
                state == R.string.chip_connected -> R.string.link_help_connected
                state == R.string.chip_connecting -> R.string.link_help_connecting
                state == R.string.chip_failed -> when (mode) {
                    LinkMode.WIFI -> R.string.link_failed_wifi
                    LinkMode.BLUETOOTH -> R.string.link_failed_bluetooth
                    LinkMode.USB -> R.string.link_failed_usb
                    LinkMode.INTERNET -> R.string.link_failed_internet
                }
                else -> R.string.link_help_disconnected
            },
        )

        // Bağlanamayınca ana düğme beklemeden yeniden dener; vazgeçmek için altında ayrı düğme durur.
        val linked = isLinked()
        val failing = linked && state == R.string.chip_failed
        when {
            !linked -> {
                linkToggle.setText(R.string.link_connect)
                linkToggle.setIconResource(R.drawable.ic_link)
            }
            failing -> {
                linkToggle.setText(R.string.link_retry)
                linkToggle.setIconResource(R.drawable.ic_refresh)
            }
            state == R.string.chip_connecting -> {
                linkToggle.setText(R.string.link_cancel)
                linkToggle.setIconResource(R.drawable.ic_link_off)
            }
            else -> {
                linkToggle.setText(R.string.link_disconnect)
                linkToggle.setIconResource(R.drawable.ic_link_off)
            }
        }
        linkToggle.isEnabled = linked || isReady()
        linkStop.visibility = if (failing) View.VISIBLE else View.GONE

        linkModeHelp.setText(
            when (mode) {
                LinkMode.BLUETOOTH -> R.string.link_mode_help_bluetooth
                LinkMode.WIFI -> R.string.link_mode_help_wifi
                LinkMode.INTERNET -> R.string.link_mode_help_internet
                LinkMode.USB -> R.string.link_mode_help_usb
            },
        )
    }

    private fun renderMic() {
        val working = MicBus.isWorking
        val live = MicBus.phase == MicPhase.LIVE
        val bluetooth = prefs.mode == LinkMode.BLUETOOTH
        val pairing = prefs.pairing
        val ptt = prefs.pushToTalk

        // Bas-konuşta mikrofon sessiz başlar, sadece düğmeye basılıyken açılır.
        if (live && !wasLive && ptt) MicBus.requestMute(true)
        wasLive = live

        micLabel.setText(if (working) R.string.stop else R.string.start)
        micIcon.setImageResource(if (live && MicBus.muted) R.drawable.ic_mic_off else R.drawable.ic_mic)
        val background = if (working) getColor(R.color.live) else MaterialColors.getColor(micButton, com.google.android.material.R.attr.colorPrimaryContainer)
        val foreground = if (working) getColor(R.color.on_live) else MaterialColors.getColor(micButton, com.google.android.material.R.attr.colorOnPrimaryContainer)
        micButton.setCardBackgroundColor(background)
        micLabel.setTextColor(foreground)
        micIcon.imageTintList = android.content.res.ColorStateList.valueOf(foreground)
        micRing.alpha = if (live) RING_ALPHA else 0f
        micButton.isEnabled = working || isReady()

        computerLayout.isEnabled = !working
        qualityMenu.isEnabled = !working
        scan.isEnabled = !working

        val noComputers = bluetooth && bondedComputers.isEmpty()
        computerLayout.visibility = if (bluetooth && !noComputers) View.VISIBLE else View.GONE
        openBtSettings.visibility = if (noComputers) View.VISIBLE else View.GONE
        pairingRow.visibility = if (bluetooth) View.GONE else View.VISIBLE
        pairingText.text = when {
            pairing == null -> getString(R.string.pairing_none)
            prefs.mode == LinkMode.USB -> getString(R.string.pairing_usb)
            prefs.mode == LinkMode.INTERNET -> pairing.remote ?: getString(R.string.pairing_no_remote)
            else -> pairing.host
        }

        mute.visibility = if (live && !ptt) View.VISIBLE else View.GONE
        mute.setText(if (MicBus.muted) R.string.unmute else R.string.mute)
        pttHold.visibility = if (live && ptt) View.VISIBLE else View.GONE
        if (!live) showLevel(0)

        micStatus.text = when {
            live && ptt && MicBus.muted -> getString(R.string.status_ptt)
            live && MicBus.muted -> getString(R.string.status_muted)
            else -> MicBus.message ?: idleMessage()
        }
        micStatus.setTextColor(
            if (MicBus.phase == MicPhase.ERROR) {
                getColor(R.color.live)
            } else {
                MaterialColors.getColor(micStatus, com.google.android.material.R.attr.colorOnSurface)
            },
        )
        renderChip()
    }

    private fun showLevel(percent: Int) {
        level.setProgressCompat(percent, true)
        val scale = 1f + percent / 100f * RING_GROWTH
        micRing.scaleX = scale
        micRing.scaleY = scale
    }

    private fun renderSpeaker() {
        speakerToggle.setText(if (SpeakerBus.isWorking) R.string.speaker_stop else R.string.speaker_start)
        speakerStatus.text = SpeakerBus.message ?: getString(R.string.speaker_idle)
        renderChip()
    }

    private fun renderCamera() {
        val working = CameraBus.isWorking
        cameraToggle.setText(if (working) R.string.camera_stop else R.string.camera_start)
        cameraSwitch.setText(if (prefs.frontCamera) R.string.camera_use_back else R.string.camera_use_front)
        cameraPhoto.isEnabled = CameraBus.phase == CameraPhase.LIVE
        cameraRecord.isEnabled = CameraBus.phase == CameraPhase.LIVE
        cameraRecord.setText(if (CameraBus.recording) R.string.camera_record_stop else R.string.camera_record_start)
        cameraStatus.text = CameraBus.message ?: getString(R.string.camera_idle)

        updatingCamera = true
        torchSwitch.isEnabled = working && CameraBus.hasFlash
        torchSwitch.isChecked = working && CameraBus.torch
        updatingCamera = false

        val maxZoom = if (working) CameraBus.maxZoom.coerceAtLeast(MIN_ZOOM_RANGE) else CameraService.MAX_ZOOM
        zoomSlider.isEnabled = working && CameraBus.maxZoom > 1f
        if (zoomSlider.value > maxZoom) zoomSlider.value = maxZoom
        zoomSlider.valueTo = maxZoom
        renderChip()
    }

    private fun showZoom(value: Float) {
        zoomLabel.text = getString(R.string.camera_zoom_value, String.format(Locale.getDefault(), "%.1f", value))
    }

    private fun renderNotifyButton() {
        val computer = prefs.activeComputer
        notifyButton.setText(
            when {
                !NotificationForwarder.isAllowed(this) -> R.string.share_notifications_off
                computer != null && !computer.grants.notifications -> R.string.share_notifications_grant
                else -> R.string.share_notifications_on
            },
        )
    }

    private fun renderSettings() {
        keepSwitch.isChecked = prefs.keepConnected
        findViewById<TextView>(R.id.remote_input_state).setText(
            if (RemoteInputService.isEnabled(this)) R.string.remote_input_on else R.string.remote_input_off,
        )
        renderComputers()
        renderGrants()
        renderNotifyButton()
    }

    private fun isReady(): Boolean = when {
        MicControl.missingPermissions(this).isNotEmpty() -> true
        prefs.mode == LinkMode.BLUETOOTH -> selectedComputer >= 0
        else -> MicControl.isConfigured(this)
    }

    private fun idleMessage(): String = when {
        MicControl.missingPermissions(this).isNotEmpty() -> getString(R.string.status_needs_permission)
        prefs.mode != LinkMode.BLUETOOTH && prefs.pairing == null -> getString(R.string.status_no_pairing)
        prefs.mode == LinkMode.INTERNET && prefs.pairing?.remote == null -> getString(R.string.status_no_remote)
        prefs.mode != LinkMode.BLUETOOTH -> getString(R.string.status_ready)
        bluetoothEnabled() != true -> getString(R.string.status_bluetooth_off)
        bondedComputers.isEmpty() -> getString(R.string.status_no_computer)
        selectedComputer < 0 -> getString(R.string.status_pick_computer)
        else -> getString(R.string.status_ready)
    }

    private fun loadComputers() {
        val adapter = getSystemService(BluetoothManager::class.java).adapter
        bondedComputers = if (hasBluetoothPermission() && adapter?.isEnabled == true) {
            adapter.bondedDevices
                .filter { it.bluetoothClass?.majorDeviceClass == BluetoothClass.Device.Major.COMPUTER }
                .sortedBy { it.name }
        } else {
            emptyList()
        }

        val names = bondedComputers.map { it.name.orEmpty() }.toTypedArray()
        computerMenu.setSimpleItems(names)
        selectedComputer = bondedComputers.indexOfFirst { it.address == prefs.deviceAddress }
        // Hiç bilgisayar yoksa ilki önerilir. Seçili bilgisayarın Bluetooth'u yoksa başkasıyla karışmasın, kullanıcı seçsin.
        if (selectedComputer < 0 && prefs.activeComputer == null && bondedComputers.isNotEmpty()) selectedComputer = 0
        computerMenu.setText(names.getOrNull(selectedComputer).orEmpty(), false)
    }

    private fun bluetoothEnabled(): Boolean? =
        if (hasBluetoothPermission()) getSystemService(BluetoothManager::class.java).adapter?.isEnabled else null

    private fun hasBluetoothPermission() =
        Build.VERSION.SDK_INT < Build.VERSION_CODES.S ||
            checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) == PackageManager.PERMISSION_GRANTED

    private companion object {
        const val STATE_PAGE = "page"
        const val REQUEST_MIC = 1
        const val REQUEST_CAMERA = 2
        const val REQUEST_VOICE = 3
        const val REQUEST_FILES = 4
        const val REQUEST_FOLDER = 5
        const val REQUEST_SHARED_FOLDER = 6
        const val REQUEST_SHARED_FOLDER_WRITE = 7
        const val REQUEST_SCAN = 8
        const val REQUEST_CALLS = 11
        const val REQUEST_PAUSE = 12
        const val REQUEST_SMS = 13
        const val REQUEST_CONTACTS = 14
        const val REQUEST_SMS_SEND = 15
        const val NAME_LIMIT = 40
        const val SHORT_FINGERPRINT = 12
        const val DIALOG_PADDING_DP = 24
        const val RING_ALPHA = 0.25f
        const val RING_GROWTH = 0.45f
        const val MIN_ZOOM_RANGE = 1.1f
        val QUALITY_RATES = listOf(16000, 24000, 48000)

        // Uygulama açık kaldıkça bir bilgisayara bir kez sorulur; ekran yeniden kurulunca tekrar sorulmaz.
        val checkedComputers = mutableSetOf<String>()
    }
}

// Bildirimlerden uygulamanın ilgili sekmesini açmak için. Her sekmenin kendi eylemi var: Android aynı hedefe giden
// bekleyen niyetleri eklerine bakmadan birleştirir, eylem farklı olunca her bildirim kendi sekmesini açar.
object Pages {
    const val LINK = "link"
    const val MIC = "mic"
    const val CAMERA = "camera"
    const val SHARE = "share"
    private const val ACTION_PREFIX = "app.kopru.PAGE."

    fun open(context: Context, page: String): PendingIntent = PendingIntent.getActivity(
        context,
        0,
        Intent(context, MainActivity::class.java)
            .setAction(ACTION_PREFIX + page)
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP),
        PendingIntent.FLAG_IMMUTABLE,
    )

    fun of(intent: Intent?): String? = intent?.action?.takeIf { it.startsWith(ACTION_PREFIX) }?.removePrefix(ACTION_PREFIX)
}
