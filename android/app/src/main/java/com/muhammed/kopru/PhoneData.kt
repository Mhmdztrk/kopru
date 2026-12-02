package com.muhammed.kopru

import android.Manifest
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.provider.ContactsContract
import android.provider.Telephony
import android.telephony.SmsManager
import android.telephony.TelephonyManager
import org.json.JSONArray
import org.json.JSONException
import org.json.JSONObject

// Hassas veriler: gelen aramalar, SMS ve rehber. Her biri her bilgisayar için ayarlardan ayrı açılır, hepsi kapalı
// başlar (bkz. Grants). Kapalı olan hiçbir şey okunmaz ve gönderilmez; izinler veriyi alacak bilgisayarınkidir.
// Bilgisayar bunları diske yazmaz, sadece bellekte tutar.
object PhoneData {
    private const val THREAD_LIMIT = 60
    private const val MESSAGE_LIMIT = 150
    private const val SCAN_LIMIT = 3000
    private const val SENT = 2

    fun granted(context: Context, vararg permissions: String) =
        permissions.all { context.checkSelfPermission(it) == PackageManager.PERMISSION_GRANTED }

    val CALL_PERMISSIONS = arrayOf(Manifest.permission.READ_PHONE_STATE, Manifest.permission.READ_CALL_LOG)
    val PAUSE_PERMISSIONS = arrayOf(Manifest.permission.READ_PHONE_STATE)
    val SMS_READ_PERMISSIONS = arrayOf(Manifest.permission.READ_SMS)
    val SMS_SEND_PERMISSIONS = arrayOf(Manifest.permission.SEND_SMS)
    val CONTACT_PERMISSIONS = arrayOf(Manifest.permission.READ_CONTACTS)

    // Android arama durumunu bu yayınla bildirir; numara sadece arama kaydı izni varken gelir ve aynı durum
    // iki kez (numaralı ve numarasız) gönderilebilir.
    class CallReceiver : BroadcastReceiver() {
        private var lastState = ""

        override fun onReceive(context: Context, intent: Intent) {
            if (intent.action != TelephonyManager.ACTION_PHONE_STATE_CHANGED) return
            val prefs = Prefs(context)
            val grants = prefs.linkedGrants
            if (!grants.calls && !prefs.pauseOnCall) return

            val state = when (intent.getStringExtra(TelephonyManager.EXTRA_STATE)) {
                TelephonyManager.EXTRA_STATE_RINGING -> "ringing"
                TelephonyManager.EXTRA_STATE_OFFHOOK -> "talking"
                TelephonyManager.EXTRA_STATE_IDLE -> "idle"
                else -> return
            }
            @Suppress("DEPRECATION")
            val number = if (grants.calls) intent.getStringExtra(TelephonyManager.EXTRA_INCOMING_NUMBER) else null
            if (state == lastState && number == null) return
            lastState = state

            val json = JSONObject().put("state", state).put("pause", prefs.pauseOnCall)
            if (grants.calls && state == "ringing") {
                json.put("number", number.orEmpty())
                if (grants.contacts && number != null) json.put("name", nameOf(context, number).orEmpty())
            }
            CompanionService.send("call", json.toString())
        }
    }

    // Bilgisayarın isteğine verilen yanıt: komut adıyla aynı adla döner.
    fun answer(context: Context, command: String, payload: String): String? {
        val grants = Prefs(context).linkedGrants
        val canRead = grants.smsRead && granted(context, *SMS_READ_PERMISSIONS)
        return try {
            when (command) {
                "sms-threads" -> if (canRead) threads(context, grants).toString() else refusal(context, R.string.data_sms_off)
                "sms-thread" -> if (canRead) messages(context, payload).toString() else refusal(context, R.string.data_sms_off)
                "sms-send" -> if (grants.smsSend && granted(context, *SMS_SEND_PERMISSIONS)) {
                    send(context, JSONObject(payload)).toString()
                } else {
                    refusal(context, R.string.data_sms_send_off)
                }
                "contacts" -> if (grants.contacts && granted(context, *CONTACT_PERMISSIONS)) {
                    contacts(context).toString()
                } else {
                    refusal(context, R.string.data_contacts_off)
                }
                else -> null
            }
        } catch (_: JSONException) {
            refusal(context, R.string.data_failed)
        } catch (e: RuntimeException) {
            JSONObject().put("error", e.message ?: context.getString(R.string.data_failed)).toString()
        }
    }

    private fun refusal(context: Context, message: Int) = JSONObject().put("error", context.getString(message)).toString()

    // Konuşmalar: her konuşmanın son mesajı, en yeniden eskiye.
    private fun threads(context: Context, grants: Grants): JSONObject {
        val seen = LinkedHashMap<Long, JSONObject>()
        val names = grants.contacts && granted(context, *CONTACT_PERMISSIONS)
        context.contentResolver.query(
            Telephony.Sms.CONTENT_URI,
            arrayOf(Telephony.Sms.THREAD_ID, Telephony.Sms.ADDRESS, Telephony.Sms.BODY, Telephony.Sms.DATE, Telephony.Sms.READ),
            null, null, "${Telephony.Sms.DATE} DESC",
        )?.use { cursor ->
            var scanned = 0
            while (cursor.moveToNext() && seen.size < THREAD_LIMIT && scanned++ < SCAN_LIMIT) {
                val thread = cursor.getLong(0)
                if (thread in seen) continue
                val address = cursor.getString(1).orEmpty()
                seen[thread] = JSONObject()
                    .put("thread", thread)
                    .put("address", address)
                    .put("name", if (names) nameOf(context, address).orEmpty() else "")
                    .put("snippet", cursor.getString(2).orEmpty())
                    .put("date", cursor.getLong(3))
                    .put("unread", cursor.getInt(4) == 0)
            }
        }
        return JSONObject().put("threads", JSONArray(seen.values))
    }

    private fun messages(context: Context, payload: String): JSONObject {
        val thread = payload.trim().toLong()
        val list = mutableListOf<JSONObject>()
        context.contentResolver.query(
            Telephony.Sms.CONTENT_URI,
            arrayOf(Telephony.Sms.BODY, Telephony.Sms.DATE, Telephony.Sms.TYPE, Telephony.Sms.ADDRESS),
            "${Telephony.Sms.THREAD_ID} = ?", arrayOf(thread.toString()), "${Telephony.Sms.DATE} DESC",
        )?.use { cursor ->
            while (cursor.moveToNext() && list.size < MESSAGE_LIMIT) {
                list += JSONObject()
                    .put("body", cursor.getString(0).orEmpty())
                    .put("date", cursor.getLong(1))
                    .put("sent", cursor.getInt(2) == SENT)
                    .put("address", cursor.getString(3).orEmpty())
            }
        }
        return JSONObject().put("thread", thread).put("messages", JSONArray(list.reversed()))
    }

    // Varsayılan SMS uygulaması olmayan uygulamanın gönderdiğini Android kendisi mesaj kutusuna yazar.
    private fun send(context: Context, request: JSONObject): JSONObject {
        val address = request.optString("address").trim()
        val text = request.optString("text")
        if (address.isEmpty() || text.isBlank()) return JSONObject().put("error", context.getString(R.string.data_sms_empty))
        val manager = context.getSystemService(SmsManager::class.java)
        val parts = manager.divideMessage(text)
        if (parts.size > 1) manager.sendMultipartTextMessage(address, null, parts, null, null) else manager.sendTextMessage(address, null, text, null, null)
        return JSONObject().put("ok", true).put("address", address)
    }

    private fun contacts(context: Context): JSONObject {
        val byName = sortedMapOf<String, MutableSet<String>>(String.CASE_INSENSITIVE_ORDER)
        context.contentResolver.query(
            ContactsContract.CommonDataKinds.Phone.CONTENT_URI,
            arrayOf(ContactsContract.CommonDataKinds.Phone.DISPLAY_NAME, ContactsContract.CommonDataKinds.Phone.NUMBER),
            null, null, null,
        )?.use { cursor ->
            while (cursor.moveToNext()) {
                val name = cursor.getString(0) ?: continue
                val number = cursor.getString(1) ?: continue
                byName.getOrPut(name) { linkedSetOf() } += number
            }
        }
        val list = JSONArray()
        byName.forEach { (name, numbers) -> list.put(JSONObject().put("name", name).put("numbers", JSONArray(numbers.toList()))) }
        return JSONObject().put("contacts", list)
    }

    private fun nameOf(context: Context, number: String): String? {
        if (number.isBlank() || !granted(context, *CONTACT_PERMISSIONS)) return null
        val uri = Uri.withAppendedPath(ContactsContract.PhoneLookup.CONTENT_FILTER_URI, Uri.encode(number))
        return try {
            context.contentResolver.query(uri, arrayOf(ContactsContract.PhoneLookup.DISPLAY_NAME), null, null, null)?.use {
                if (it.moveToFirst()) it.getString(0) else null
            }
        } catch (_: RuntimeException) {
            null
        }
    }
}
