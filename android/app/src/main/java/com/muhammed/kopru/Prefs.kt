package com.muhammed.kopru

import android.content.Context
import android.net.Uri
import org.json.JSONArray
import org.json.JSONException
import org.json.JSONObject
import java.util.UUID

// Sırası kayıtlı ayarlarda kullanılıyor: yeni yol sona eklenir.
enum class LinkMode { BLUETOOTH, WIFI, USB, INTERNET }

data class Pairing(
    val host: String,
    val port: Int,
    val token: String,
    val fingerprint: String,
    val name: String? = null,
    // Evin dışında bağlanılacak tünel adresi. Yoksa bilgisayara sadece ev ağından ulaşılır.
    val remote: String? = null,
) {
    companion object {
        // Hem QR koddaki https adresini hem de bilgisayarın USB'den gönderdiği bağlantıyı anlar.
        fun parse(text: String): Pairing? {
            val uri = try {
                Uri.parse(text.trim())
            } catch (_: RuntimeException) {
                return null
            }
            if (!uri.isHierarchical) return null

            val host: String?
            val port: Int?
            when (uri.scheme) {
                "https" -> {
                    host = uri.host
                    port = uri.port.takeIf { it > 0 }
                }
                // Güncellenmemiş bilgisayarların kodları eski adla başlar.
                "kopru", "telefonmikrofon" -> {
                    host = uri.getQueryParameter("host")
                    port = uri.getQueryParameter("port")?.toIntOrNull()
                }
                else -> return null
            }

            val token = uri.getQueryParameter("t")
            val fingerprint = uri.getQueryParameter("fp")
            if (host.isNullOrEmpty() || port == null || token.isNullOrEmpty() || fingerprint.isNullOrEmpty()) return null
            return Pairing(
                host, port, token, fingerprint,
                uri.getQueryParameter("n")?.takeIf { it.isNotBlank() },
                uri.getQueryParameter("r")?.takeIf { it.isNotBlank() },
            )
        }
    }
}

// Bir bilgisayarın telefondan alabilecekleri. Her bilgisayar için ayrı saklanır; yeni eklenen bilgisayarda hepsi
// kapalı başlar. Android'in kendi izni (arama, SMS, rehber, bildirim erişimi, erişilebilirlik) ayrıca gerekir.
data class Grants(
    // Gelen aramanın numarası.
    val calls: Boolean = false,
    val smsRead: Boolean = false,
    // Bilgisayardan yazılan SMS bu telefondan, telefonun hattıyla gönderilir.
    val smsSend: Boolean = false,
    // Rehberdeki adlar.
    val contacts: Boolean = false,
    // Telefonun bildirimleri; bilgisayardan cevaplamak ve kapatmak da buna bağlı.
    val notifications: Boolean = false,
    // Bilgisayarın faresi ve klavyesiyle telefonu kullanma (bkz. RemoteInputService).
    val remoteInput: Boolean = false,
    // Bilgisayarın görebileceği klasör (belge ağacı). Boşsa bilgisayar telefonun dosyalarını göremez. Bkz. SharedFolder.
    val folder: String? = null,
    // Bilgisayar o klasöre dosya koyabilir mi. Android'in kalıcı yazma izni de gerekir.
    val folderWritable: Boolean = false,
) {
    fun toJson(): JSONObject = JSONObject()
        .put("calls", calls)
        .put("smsRead", smsRead)
        .put("smsSend", smsSend)
        .put("contacts", contacts)
        .put("notifications", notifications)
        .put("remoteInput", remoteInput)
        .put("folder", folder)
        .put("folderWritable", folderWritable)

    companion object {
        fun fromJson(json: JSONObject?): Grants {
            if (json == null) return Grants()
            return Grants(
                json.optBoolean("calls"),
                json.optBoolean("smsRead"),
                json.optBoolean("smsSend"),
                json.optBoolean("contacts"),
                json.optBoolean("notifications"),
                json.optBoolean("remoteInput"),
                if (json.isNull("folder")) null else json.optString("folder").takeIf { it.isNotEmpty() },
                json.optBoolean("folderWritable"),
            )
        }
    }
}

// Eşleşilen bir bilgisayar. Aynı bilgisayara Bluetooth, Wi-Fi ve USB ile ulaşılabilir.
data class Computer(
    val id: String,
    val name: String,
    // Kullanıcı adını değiştirdiyse bilgisayarın bildirdiği adla ezilmez.
    val renamed: Boolean,
    val pairing: Pairing?,
    val bluetooth: String?,
    val mac: String?,
    val mode: LinkMode,
    // Bilgisayarda ışık denetleyicisi var mı. Bağlanınca öğrenilir; bilinmiyorsa menüsü gizlidir.
    val lights: Boolean = false,
    val grants: Grants = Grants(),
) {
    fun toJson(): JSONObject = JSONObject()
        .put("id", id)
        .put("name", name)
        .put("renamed", renamed)
        .put("host", pairing?.host)
        .put("port", pairing?.port ?: 0)
        .put("token", pairing?.token)
        .put("fp", pairing?.fingerprint)
        .put("remote", pairing?.remote)
        .put("bluetooth", bluetooth)
        .put("mac", mac)
        .put("mode", mode.ordinal)
        .put("lights", lights)
        .put("grants", grants.toJson())

    companion object {
        fun fromJson(json: JSONObject): Computer {
            fun text(key: String) = if (json.isNull(key)) null else json.getString(key)
            val host = text("host")
            val token = text("token")
            val fingerprint = text("fp")
            return Computer(
                json.getString("id"),
                json.getString("name"),
                json.optBoolean("renamed"),
                if (host != null && token != null && fingerprint != null) {
                    Pairing(host, json.optInt("port"), token, fingerprint, remote = text("remote"))
                } else {
                    null
                },
                text("bluetooth"),
                text("mac"),
                LinkMode.entries.getOrElse(json.optInt("mode")) { LinkMode.WIFI },
                json.optBoolean("lights"),
                Grants.fromJson(json.optJSONObject("grants")),
            )
        }
    }
}

// Kumandayla yönetilen bir Google TV. Televizyon telefonun sertifikasını kumanda eşleşmesinde tanır; telefon da
// televizyonun sertifikasının parmak izini saklar (remoteFingerprint), sonra kumanda sadece ona bağlanır. Eski
// kayıtlarda bu yoksa ilk başarılı kumanda bağlantısında saklanır (bkz. TvRemote).
// Televizyondaki Köprü TV ile de eşleşildiyse ekranı görünür: anahtarı ve sertifikasının parmak izi saklanır.
data class Tv(
    val id: String,
    val name: String,
    val host: String,
    val appToken: String? = null,
    val appFingerprint: String? = null,
    val remoteFingerprint: String? = null,
) {
    val hasApp: Boolean
        get() = appToken != null && appFingerprint != null

    fun toJson(): JSONObject = JSONObject()
        .put("id", id)
        .put("name", name)
        .put("host", host)
        .put("appToken", appToken)
        .put("appFp", appFingerprint)
        .put("remoteFp", remoteFingerprint)

    companion object {
        fun fromJson(json: JSONObject): Tv {
            fun text(key: String) = if (json.isNull(key)) null else json.optString(key).takeIf { it.isNotEmpty() }
            return Tv(
                json.getString("id"),
                json.getString("name"),
                json.getString("host"),
                text("appToken"),
                text("appFp"),
                text("remoteFp"),
            )
        }
    }
}

// Kullanıcının seçimleri. Hızlı ayarlar düğmesi de son seçimlerle başlar.
// Birden fazla bilgisayar kayıtlı olabilir; bağlantılar hep seçili bilgisayara gider.
class Prefs(context: Context) {
    private val app = context.applicationContext
    private val store = context.getSharedPreferences("ayarlar", Context.MODE_PRIVATE)

    val computers: List<Computer>
        get() = synchronized(LOCK) { load() }

    val activeComputer: Computer?
        get() = synchronized(LOCK) { activeOf(load()) }

    // Bağlantı türü bilgisayar başına hatırlanır: biri Bluetooth'la, öteki Wi-Fi ile kullanılabilir.
    var mode: LinkMode
        get() = activeComputer?.mode ?: LinkMode.entries.getOrElse(store.getInt(KEY_MODE, 0)) { LinkMode.BLUETOOTH }
        set(value) {
            store.edit().putInt(KEY_MODE, value.ordinal).apply()
            updateActive { it.copy(mode = value) }
        }

    val deviceAddress: String?
        get() = activeComputer?.bluetooth

    // Bilgisayarı ağdan açmak için. Bilgisayara bağlanınca öğrenilir.
    val macAddress: String?
        get() = activeComputer?.mac

    val pairing: Pairing?
        get() = activeComputer?.pairing

    fun select(id: String) {
        store.edit().putString(KEY_ACTIVE, id).apply()
    }

    fun rename(id: String, name: String) = synchronized(LOCK) {
        save(load().map { if (it.id == id) it.copy(name = name, renamed = true) else it })
    }

    fun remove(id: String) = synchronized(LOCK) {
        save(load().filter { it.id != id })
    }

    // Kod okutuldu ya da eşleşme onaylandı. Sertifikasının parmak izi aynı olan kayıt aynı bilgisayardır: bilgileri
    // güncellenir (adresi değişmiş olabilir), izinleri korunur. Ad benzerliğiyle hiçbir kayda karıştırılmaz: parmak
    // izi tutmuyorsa yeni kayıt açılır ve izinleri kapalı başlar.
    fun addPairing(pairing: Pairing) = synchronized(LOCK) {
        val list = load()
        val known = list.firstOrNull { it.pairing?.fingerprint == pairing.fingerprint }
        val linkMode = if (mode == LinkMode.BLUETOOTH) LinkMode.WIFI else mode

        val updated = known?.copy(
            pairing = pairing,
            name = if (known.renamed) known.name else pairing.name ?: known.name,
            mode = linkMode,
        ) ?: Computer(newId(), pairing.name ?: pairing.host, false, pairing, null, null, linkMode)

        save(if (known != null) list.map { if (it.id == known.id) updated else it } else list + updated)
        select(updated.id)
    }

    // Bluetooth listesinden seçim. Kayıtlıysa ona geçilir. Değilse ya seçili bilgisayarın kendisidir
    // (Wi-Fi ile eklenip adı aynı olan) ya da yeni bir bilgisayardır.
    fun useBluetooth(address: String, deviceName: String?) = synchronized(LOCK) {
        val list = load()
        val known = list.firstOrNull { it.bluetooth == address }
        if (known != null) {
            select(known.id)
            return@synchronized
        }

        val name = deviceName.orEmpty().ifEmpty { address }
        val active = activeOf(list)
        val sameComputer = active != null && active.bluetooth == null &&
            (active.name.equals(name, ignoreCase = true) || !active.renamed && active.name == active.pairing?.host)

        if (sameComputer && active != null) {
            save(list.map { if (it.id == active.id) it.copy(bluetooth = address, name = if (it.renamed) it.name else name) else it })
        } else {
            val added = Computer(newId(), name, false, null, address, null, LinkMode.BLUETOOTH)
            save(list + added)
            select(added.id)
        }
    }

    // Bağlanınca bilgisayarın bildirdiği ad ve ağ kartı adresi kaydedilir. Aynı ağ kartı adresli başka kayıt aynı
    // bilgisayardır: eski sürümler ağ adresi değişince yeni kimlik üretiyordu, kod yeniden okutulunca ikinci kayıt
    // açılıyordu. O kayıt silinir; Bluetooth adresi, Wi-Fi eşleşmesi ve kullanıcının verdiği ad buraya taşınır.
    fun learn(name: String?, mac: String?) = synchronized(LOCK) {
        val list = load()
        val active = activeOf(list) ?: return@synchronized
        val address = mac ?: active.mac
        val duplicates = if (address == null) emptyList() else list.filter { it.id != active.id && it.mac == address }
        val renamed = duplicates.firstOrNull { it.renamed }
        val updated = active.copy(
            name = when {
                active.renamed -> active.name
                renamed != null -> renamed.name
                name.isNullOrBlank() -> active.name
                else -> name
            },
            renamed = active.renamed || renamed != null,
            mac = address,
            pairing = active.pairing ?: duplicates.firstNotNullOfOrNull { it.pairing },
            bluetooth = active.bluetooth ?: duplicates.firstNotNullOfOrNull { it.bluetooth },
        )
        val ids = duplicates.map { it.id }.toSet()
        save(list.filter { it.id !in ids }.map { if (it.id == active.id) updated else it })
    }

    // Bilgisayarın bildirdiği tünel adresi. Kod yeniden okutulmadan evin dışından da bağlanılabilsin diye saklanır.
    fun learnRemote(host: String?) = updateActive {
        it.copy(pairing = it.pairing?.copy(remote = host))
    }

    // Wi-Fi adresi değişen bilgisayar ağda bulundu (bkz. LanFinder). Seçili olmasa da parmak izi tutan kayıt güncellenir.
    fun learnAddress(fingerprint: String, host: String, port: Int) = synchronized(LOCK) {
        save(load().map {
            val pairing = it.pairing
            if (pairing?.fingerprint == fingerprint) it.copy(pairing = pairing.copy(host = host, port = port)) else it
        })
    }

    fun learnFeatures(lights: Boolean) = updateActive { it.copy(lights = lights) }

    // Aynı parmak izli kayıtlı bilgisayar (eşleşme bağlantısı onaylanmadan önce ne olacağını göstermek için).
    fun computerWithFingerprint(fingerprint: String): Computer? = synchronized(LOCK) {
        load().firstOrNull { it.pairing?.fingerprint == fingerprint }
    }

    fun updateGrants(id: String, change: (Grants) -> Grants) = synchronized(LOCK) {
        save(load().map { if (it.id == id) it.copy(grants = change(it.grants)) else it })
    }

    // Telefonun verisini alacak bilgisayarın izinleri: sürekli bağlantı hangi bilgisayara açıksa onunki, bağlı değilse
    // seçili bilgisayarınki. Bağlıyken başka bilgisayar seçilirse bağlantı yenilenene kadar bağlı olanınki geçerlidir.
    // Bağlı bilgisayar bu arada silindiyse hiçbir izin yoktur.
    val linkedGrants: Grants
        get() = synchronized(LOCK) {
            val list = load()
            val linked = CompanionBus.computerId
            val computer = if (linked != null) list.firstOrNull { it.id == linked } else activeOf(list)
            computer?.grants ?: Grants()
        }

    // Klasör başka bir bilgisayarla da paylaşılıyor mu: öyleyse Android'in izni bırakılmaz.
    fun folderInUse(tree: String, exceptId: String? = null): Boolean = synchronized(LOCK) {
        load().any { it.id != exceptId && it.grants.folder == tree }
    }

    var sampleRate: Int
        get() = store.getInt(KEY_RATE, 24000)
        set(value) = store.edit().putInt(KEY_RATE, value).apply()

    var frontCamera: Boolean
        get() = store.getBoolean(KEY_FRONT, false)
        set(value) = store.edit().putBoolean(KEY_FRONT, value).apply()

    var hdCamera: Boolean
        get() = store.getBoolean(KEY_HD, false)
        set(value) = store.edit().putBoolean(KEY_HD, value).apply()

    // Bilgisayar programı açılınca telefon kendiliğinden bağlansın.
    var keepConnected: Boolean
        get() = store.getBoolean(KEY_KEEP, false)
        set(value) = store.edit().putBoolean(KEY_KEEP, value).apply()

    // Çizim tableti: kalem girişi yerine bilgisayar ekranının üstüne çizim. Bkz. TabletActivity.
    var tabletOnScreen: Boolean
        get() = store.getBoolean(KEY_TABLET_ON_SCREEN, false)
        set(value) = store.edit().putBoolean(KEY_TABLET_ON_SCREEN, value).apply()

    var inkColor: Int
        get() = store.getInt(KEY_INK_COLOR, DEFAULT_INK)
        set(value) = store.edit().putInt(KEY_INK_COLOR, value).apply()

    // Aramada bilgisayardaki müzik duraklasın: bilgisayara numara değil sadece arama durumu gider. Hassas izinler
    // bilgisayar başına saklanır (bkz. Grants).
    var pauseOnCall: Boolean
        get() = store.getBoolean(KEY_PAUSE_ON_CALL, false)
        set(value) = store.edit().putBoolean(KEY_PAUSE_ON_CALL, value).apply()

    var autoClipboard: Boolean
        get() = store.getBoolean(KEY_AUTO_CLIPBOARD, true)
        set(value) = store.edit().putBoolean(KEY_AUTO_CLIPBOARD, value).apply()

    var autoMic: Boolean
        get() = store.getBoolean(KEY_AUTO_MIC, false)
        set(value) = store.edit().putBoolean(KEY_AUTO_MIC, value).apply()

    var pushToTalk: Boolean
        get() = store.getBoolean(KEY_PTT, false)
        set(value) = store.edit().putBoolean(KEY_PTT, value).apply()

    // Bilgisayardan gelen dosyaların klasörü. Boşsa İndirilenler/Köprü.
    var downloadFolder: String?
        get() = store.getString(KEY_DOWNLOAD_FOLDER, null)
        set(value) = store.edit().putString(KEY_DOWNLOAD_FOLDER, value).apply()

    // Yönetim ayarları. Hızlar çarpandır: 1 alışılmış hız.
    var mouseSpeed: Float
        get() = store.getFloat(KEY_MOUSE_SPEED, 1f)
        set(value) = store.edit().putFloat(KEY_MOUSE_SPEED, value).apply()

    var scrollSpeed: Float
        get() = store.getFloat(KEY_SCROLL_SPEED, 1f)
        set(value) = store.edit().putFloat(KEY_SCROLL_SPEED, value).apply()

    // Doğal yönde sayfa parmakla birlikte gider.
    var naturalScroll: Boolean
        get() = store.getBoolean(KEY_NATURAL_SCROLL, true)
        set(value) = store.edit().putBoolean(KEY_NATURAL_SCROLL, value).apply()

    var tapToClick: Boolean
        get() = store.getBoolean(KEY_TAP_TO_CLICK, true)
        set(value) = store.edit().putBoolean(KEY_TAP_TO_CLICK, value).apply()

    var showKeyBar: Boolean
        get() = store.getBoolean(KEY_SHOW_KEY_BAR, true)
        set(value) = store.edit().putBoolean(KEY_SHOW_KEY_BAR, value).apply()

    var keepScreenOn: Boolean
        get() = store.getBoolean(KEY_KEEP_SCREEN_ON, true)
        set(value) = store.edit().putBoolean(KEY_KEEP_SCREEN_ON, value).apply()

    // Ekranı gör: açıkken parmak imleci dokunmatik yüzey gibi sürer, kapalıyken dokunduğu yeri seçer.
    var screenCursorMode: Boolean
        get() = store.getBoolean(KEY_SCREEN_CURSOR, false)
        set(value) = store.edit().putBoolean(KEY_SCREEN_CURSOR, value).apply()

    // Ekranı gör: çift dokunma yakınlaştırır; kapalıyken bilgisayarda çift tık olur.
    var doubleTapZoom: Boolean
        get() = store.getBoolean(KEY_DOUBLE_TAP_ZOOM, true)
        set(value) = store.edit().putBoolean(KEY_DOUBLE_TAP_ZOOM, value).apply()

    // Ekranı gör: 0 düşük, 1 otomatik (bilgisayar bağlantıya göre seçer), 2 yüksek.
    var screenQuality: Int
        get() = store.getInt(KEY_SCREEN_QUALITY, 1)
        set(value) = store.edit().putInt(KEY_SCREEN_QUALITY, value).apply()

    // Ekranı gör: bilgisayarın birden çok ekranı varsa gösterilen (0 ana ekran).
    var screenMonitor: Int
        get() = store.getInt(KEY_SCREEN_MONITOR, 0)
        set(value) = store.edit().putInt(KEY_SCREEN_MONITOR, value).apply()

    // Televizyon kumandası: yön tuşları yerine fare (Köprü TV'de imleç) seçili mi.
    var tvMouse: Boolean
        get() = store.getBoolean(KEY_TV_MOUSE, false)
        set(value) = store.edit().putBoolean(KEY_TV_MOUSE, value).apply()

    var screenGesturesShown: Boolean
        get() = store.getBoolean(KEY_SCREEN_GESTURES_SHOWN, false)
        set(value) = store.edit().putBoolean(KEY_SCREEN_GESTURES_SHOWN, value).apply()

    val tvs: List<Tv>
        get() = synchronized(LOCK) { loadTvs() }

    val activeTv: Tv?
        get() = synchronized(LOCK) {
            val list = loadTvs()
            val id = store.getString(KEY_ACTIVE_TV, null)
            list.firstOrNull { it.id == id } ?: list.firstOrNull()
        }

    // Aynı adresteki televizyon zaten kayıtlıysa onun üstüne yazılır; kaydedilen televizyon seçili olur.
    fun saveTv(tv: Tv): Tv = synchronized(LOCK) {
        val list = loadTvs()
        val existing = list.firstOrNull { it.id == tv.id } ?: list.firstOrNull { it.host == tv.host }
        val saved = if (existing != null) tv.copy(id = existing.id) else tv
        saveTvs(list.filter { it.id != saved.id } + saved)
        store.edit().putString(KEY_ACTIVE_TV, saved.id).apply()
        saved
    }

    fun newTv(name: String, host: String) = Tv(newId(), name, host)

    // Kayıtlı televizyonun bir alanı değişir (sertifika, adres); seçili televizyon değişmez.
    fun updateTv(id: String, change: (Tv) -> Tv): Tv? = synchronized(LOCK) {
        val list = loadTvs()
        val current = list.firstOrNull { it.id == id } ?: return@synchronized null
        val updated = change(current).copy(id = id)
        saveTvs(list.map { if (it.id == id) updated else it })
        updated
    }

    fun selectTv(id: String) {
        store.edit().putString(KEY_ACTIVE_TV, id).apply()
    }

    fun removeTv(id: String) = synchronized(LOCK) {
        saveTvs(loadTvs().filter { it.id != id })
    }

    private fun loadTvs(): List<Tv> {
        val saved = store.getString(KEY_TVS, null) ?: return emptyList()
        return try {
            val array = JSONArray(saved)
            (0 until array.length()).map { Tv.fromJson(array.getJSONObject(it)) }
        } catch (_: JSONException) {
            emptyList()
        }
    }

    private fun saveTvs(list: List<Tv>) {
        val array = JSONArray()
        list.forEach { array.put(it.toJson()) }
        store.edit().putString(KEY_TVS, array.toString()).apply()
    }

    private fun activeOf(list: List<Computer>): Computer? {
        val id = store.getString(KEY_ACTIVE, null)
        return list.firstOrNull { it.id == id } ?: list.firstOrNull()
    }

    private fun updateActive(change: (Computer) -> Computer) = synchronized(LOCK) {
        val list = load()
        val active = activeOf(list) ?: return@synchronized
        save(list.map { if (it.id == active.id) change(it) else it })
    }

    private fun newId() = UUID.randomUUID().toString().substring(0, ID_LENGTH)

    private fun load(): List<Computer> {
        val saved = store.getString(KEY_COMPUTERS, null)
        val list = if (saved == null) {
            migrate()
        } else {
            try {
                val array = JSONArray(saved)
                (0 until array.length()).map { Computer.fromJson(array.getJSONObject(it)) }
            } catch (_: JSONException) {
                emptyList()
            }
        }
        return if (store.getBoolean(KEY_GRANTS_MOVED, false)) list else moveGrants(list)
    }

    // 4.33'ten önce hassas izinler bütün bilgisayarlar için tekti. Var olan bilgisayarlar o zamanki ayarları alır,
    // kullanıcı için hiçbir şey değişmez: SMS gönderme eskiden SMS okumayla aynı seçenekti, fare ve klavye
    // erişilebilirlik izni açıksa, bildirimler bildirim erişimi açıksa açık sayılır. Sonradan eklenenler kapalı başlar.
    private fun moveGrants(list: List<Computer>): List<Computer> {
        val sms = store.getBoolean(KEY_SHARE_SMS, false)
        val old = Grants(
            calls = store.getBoolean(KEY_SHARE_CALLS, false),
            smsRead = sms,
            smsSend = sms,
            contacts = store.getBoolean(KEY_SHARE_CONTACTS, false),
            notifications = NotificationForwarder.isAllowed(app),
            remoteInput = RemoteInputService.isEnabled(app),
            folder = store.getString(KEY_SHARED_FOLDER, null),
            folderWritable = store.getBoolean(KEY_SHARED_FOLDER_WRITABLE, false),
        )
        val moved = list.map { it.copy(grants = old) }
        save(moved)
        store.edit()
            .putBoolean(KEY_GRANTS_MOVED, true)
            .remove(KEY_SHARE_CALLS)
            .remove(KEY_SHARE_SMS)
            .remove(KEY_SHARE_CONTACTS)
            .remove(KEY_SHARED_FOLDER)
            .remove(KEY_SHARED_FOLDER_WRITABLE)
            .apply()
        return moved
    }

    private fun save(list: List<Computer>) {
        val array = JSONArray()
        list.forEach { array.put(it.toJson()) }
        store.edit().putString(KEY_COMPUTERS, array.toString()).apply()
    }

    // Eski sürümde tek bilgisayar vardı: eşleşmesi korunur, telefon yeniden eşleşmek zorunda kalmaz.
    private fun migrate(): List<Computer> {
        val host = store.getString(KEY_HOST, null)
        val token = store.getString(KEY_TOKEN, null)
        val fingerprint = store.getString(KEY_FINGERPRINT, null)
        val device = store.getString(KEY_DEVICE, null)
        val pairing = if (host != null && token != null && fingerprint != null) {
            Pairing(host, store.getInt(KEY_PORT, 0), token, fingerprint)
        } else {
            null
        }

        val list = if (pairing != null || device != null) {
            val mode = LinkMode.entries.getOrElse(store.getInt(KEY_MODE, 0)) { LinkMode.BLUETOOTH }
            listOf(Computer(newId(), host ?: device.orEmpty(), false, pairing, device, store.getString(KEY_MAC, null), mode))
        } else {
            emptyList()
        }

        save(list)
        store.edit()
            .remove(KEY_HOST)
            .remove(KEY_PORT)
            .remove(KEY_TOKEN)
            .remove(KEY_FINGERPRINT)
            .remove(KEY_DEVICE)
            .remove(KEY_MAC)
            .apply()
        return list
    }

    private companion object {
        val LOCK = Any()
        const val ID_LENGTH = 8

        const val KEY_COMPUTERS = "computers"
        const val KEY_ACTIVE = "activeComputer"
        const val KEY_MODE = "mode"
        const val KEY_RATE = "rate"
        const val KEY_FRONT = "front"
        const val KEY_HD = "hd"
        const val KEY_KEEP = "keep"
        const val KEY_AUTO_MIC = "autoMic"
        const val KEY_AUTO_CLIPBOARD = "autoClipboard"
        const val KEY_TABLET_ON_SCREEN = "tabletOnScreen"
        const val KEY_INK_COLOR = "inkColor"
        const val DEFAULT_INK = 0xFFFF2D2D.toInt()
        const val KEY_PAUSE_ON_CALL = "pauseOnCall"
        const val KEY_GRANTS_MOVED = "grantsPerComputer"
        const val KEY_PTT = "ptt"
        const val KEY_DOWNLOAD_FOLDER = "downloadFolder"
        const val KEY_MOUSE_SPEED = "mouseSpeed"
        const val KEY_SCROLL_SPEED = "scrollSpeed"
        const val KEY_NATURAL_SCROLL = "naturalScroll"
        const val KEY_TAP_TO_CLICK = "tapToClick"
        const val KEY_SHOW_KEY_BAR = "showKeyBar"
        const val KEY_KEEP_SCREEN_ON = "keepScreenOn"
        const val KEY_SCREEN_CURSOR = "screenCursor"
        const val KEY_DOUBLE_TAP_ZOOM = "doubleTapZoom"
        const val KEY_SCREEN_QUALITY = "screenQuality"
        const val KEY_SCREEN_GESTURES_SHOWN = "screenGesturesShown"
        const val KEY_SCREEN_MONITOR = "screenMonitor"
        const val KEY_TV_MOUSE = "tvMouse"
        const val KEY_TVS = "tvs"
        const val KEY_ACTIVE_TV = "activeTv"

        // Sadece eski sürümden geçiş için.
        const val KEY_SHARED_FOLDER = "sharedFolder"
        const val KEY_SHARED_FOLDER_WRITABLE = "sharedFolderWritable"
        const val KEY_SHARE_CALLS = "shareCalls"
        const val KEY_SHARE_SMS = "shareSms"
        const val KEY_SHARE_CONTACTS = "shareContacts"
        const val KEY_DEVICE = "device"
        const val KEY_MAC = "mac"
        const val KEY_HOST = "host"
        const val KEY_PORT = "port"
        const val KEY_TOKEN = "token"
        const val KEY_FINGERPRINT = "fp"
    }
}
