package com.muhammed.kopru.tv

import android.accessibilityservice.AccessibilityService
import android.app.ActivityManager
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.drawable.Drawable
import android.hardware.display.DisplayManager
import android.media.AudioManager
import android.net.ConnectivityManager
import android.os.Build
import android.os.Environment
import android.os.StatFs
import android.os.SystemClock
import android.provider.Settings
import android.util.Base64
import android.view.Display
import org.json.JSONArray
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.net.Inet4Address

// Telefonun tek seferlik soruları (TCMD): bir satır komut gelir, bir satır JSON cevap gider. Biçim tv/TASARIM.md'de.
//   apps            : açılabilen uygulamalar (ad, paket, simge)
//   open <paket>    : uygulamayı açar (kumanda bağlı değilken; bkz. LinkActivity)
//   info            : televizyonun bilgileri
//   volume [düzey]  : ses düzeyini okur ya da ayarlar
//   action <ad>     : sistem eylemi (son uygulamalar, bildirimler, güç menüsü, ekran görüntüsü); telefondan fare izni gerekir
object TvCommands {
    private const val TILE_WIDTH = 240
    private const val TILE_HEIGHT = 135
    private const val ICON_SIZE = 96

    fun answer(context: Context, line: String): JSONObject {
        val parts = line.trim().split(' ', limit = 2)
        val argument = parts.getOrNull(1)?.trim().orEmpty()
        return try {
            when (parts[0]) {
                "apps" -> apps(context)
                "open" -> open(context, argument)
                "info" -> info(context)
                "volume" -> volume(context, argument.toIntOrNull())
                "action" -> action(argument)
                else -> error("Köprü TV bu komutu bilmiyor. Köprü TV'yi güncelleyin.")
            }
        } catch (e: RuntimeException) {
            error(e.message ?: "Köprü TV komutu yapamadı.")
        }
    }

    private fun error(text: String) = JSONObject().put("error", text)

    private fun ok() = JSONObject().put("ok", true)

    // Televizyonun ana ekranında görünen uygulamalar. Bannerı olan uygulama geniş kutuyla, olmayan simgesiyle gelir.
    private fun apps(context: Context): JSONObject {
        val manager = context.packageManager
        val found = LinkedHashMap<String, JSONObject>()
        for (category in listOf(Intent.CATEGORY_LEANBACK_LAUNCHER, Intent.CATEGORY_LAUNCHER)) {
            val query = Intent(Intent.ACTION_MAIN).addCategory(category)
            for (item in manager.queryIntentActivities(query, 0)) {
                val info = item.activityInfo ?: continue
                if (info.packageName == context.packageName || info.packageName in found) continue
                val banner = info.loadBanner(manager) ?: info.applicationInfo.loadBanner(manager)
                val image = banner?.let { picture(it, TILE_WIDTH, TILE_HEIGHT) } ?: picture(info.loadIcon(manager), ICON_SIZE, ICON_SIZE)
                found[info.packageName] = JSONObject()
                    .put("package", info.packageName)
                    .put("name", item.loadLabel(manager).toString())
                    .put("wide", banner != null)
                    .put("image", image)
            }
        }
        val list = JSONArray()
        found.values.sortedBy { it.getString("name").lowercase() }.forEach { list.put(it) }
        return ok().put("apps", list).put("canOpen", PointerService.isOn)
    }

    private fun picture(drawable: Drawable, width: Int, height: Int): String {
        val bitmap = Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888)
        drawable.setBounds(0, 0, width, height)
        drawable.draw(Canvas(bitmap))
        val bytes = ByteArrayOutputStream()
        bitmap.compress(Bitmap.CompressFormat.PNG, 100, bytes)
        bitmap.recycle()
        return Base64.encodeToString(bytes.toByteArray(), Base64.NO_WRAP)
    }

    // Arka plandaki uygulama başka uygulama açamaz; telefondan fare (erişilebilirlik) açıkken Android izin verir.
    // Kumanda bağlıysa telefon bunun yerine koprutv://app/<paket> açtırır (bkz. LinkActivity).
    private fun open(context: Context, packageName: String): JSONObject {
        val intent = launchIntent(context.packageManager, packageName) ?: return error("Bu uygulama televizyonda bulunamadı.")
        if (!PointerService.isOn) return error("Kumanda bağlı değil. Uygulama açmak için kumandayı bağlayın ya da telefondan fare iznini açın.")
        context.startActivity(intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
        return ok()
    }

    fun launchIntent(manager: PackageManager, packageName: String): Intent? =
        manager.getLeanbackLaunchIntentForPackage(packageName) ?: manager.getLaunchIntentForPackage(packageName)

    private fun info(context: Context): JSONObject {
        val memory = ActivityManager.MemoryInfo().also { context.getSystemService(ActivityManager::class.java).getMemoryInfo(it) }
        val storage = StatFs(Environment.getDataDirectory().path)
        val display = context.getSystemService(DisplayManager::class.java).getDisplay(Display.DEFAULT_DISPLAY)
        val version = context.packageManager.getPackageInfo(context.packageName, 0).versionName
        return ok()
            .put("name", Settings.Global.getString(context.contentResolver, Settings.Global.DEVICE_NAME) ?: Build.MODEL)
            .put("model", "${Build.MANUFACTURER} ${Build.MODEL}".trim())
            .put("android", Build.VERSION.RELEASE)
            .put("address", localAddress(context))
            .put("uptime", SystemClock.elapsedRealtime())
            .put("storageFree", storage.availableBytes)
            .put("storageTotal", storage.totalBytes)
            .put("memoryFree", memory.availMem)
            .put("memoryTotal", memory.totalMem)
            .put("width", display?.mode?.physicalWidth ?: 0)
            .put("height", display?.mode?.physicalHeight ?: 0)
            .put("app", version)
            .put("pointer", PointerService.isOn)
            .put("sharing", TvState.sharing)
    }

    // Ses düzeyi medya akışınınki. Bazı televizyonlarda (ses sisteme bağlıysa) uygulamalar düzeyi değiştiremez.
    private fun volume(context: Context, level: Int?): JSONObject {
        val audio = context.getSystemService(AudioManager::class.java)
        val stream = AudioManager.STREAM_MUSIC
        if (level != null) {
            if (audio.isVolumeFixed) return error("Bu televizyonda ses düzeyi uygulamalara kapalı. Ses tuşlarını kullanın.")
            audio.setStreamVolume(stream, level.coerceIn(0, audio.getStreamMaxVolume(stream)), AudioManager.FLAG_SHOW_UI)
        }
        return ok()
            .put("level", audio.getStreamVolume(stream))
            .put("max", audio.getStreamMaxVolume(stream))
            .put("muted", audio.isStreamMute(stream))
            .put("fixed", audio.isVolumeFixed)
    }

    private fun action(name: String): JSONObject {
        val id = when (name) {
            "recents" -> AccessibilityService.GLOBAL_ACTION_RECENTS
            "notifications" -> AccessibilityService.GLOBAL_ACTION_NOTIFICATIONS
            "quick-settings" -> AccessibilityService.GLOBAL_ACTION_QUICK_SETTINGS
            "power" -> AccessibilityService.GLOBAL_ACTION_POWER_DIALOG
            "screenshot" -> if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                AccessibilityService.GLOBAL_ACTION_TAKE_SCREENSHOT
            } else {
                return error("Ekran görüntüsü için Android 9 ya da üstü gerekir.")
            }
            else -> return error("Bilinmeyen eylem.")
        }
        if (!PointerService.globalAction(id)) {
            return error("Bunun için televizyonda Köprü TV'nin telefondan fare izni açık olmalı (Ayarlar > Erişilebilirlik).")
        }
        return ok()
    }

    fun localAddress(context: Context): String? {
        val manager = context.getSystemService(ConnectivityManager::class.java) ?: return null
        val properties = manager.getLinkProperties(manager.activeNetwork) ?: return null
        return properties.linkAddresses.map { it.address }
            .firstOrNull { it is Inet4Address && !it.isLoopbackAddress }?.hostAddress
    }
}
