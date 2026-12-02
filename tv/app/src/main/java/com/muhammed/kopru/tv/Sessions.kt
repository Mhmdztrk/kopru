package com.muhammed.kopru.tv

import android.content.Context
import java.io.IOException
import java.net.Socket
import java.util.concurrent.ConcurrentHashMap
import kotlin.concurrent.thread

// Eşleşmiş cihazların açık bağlantıları: ekranı izleme (TSCR), yönetme (TPTR) ve tek seferlik komut (TCMD).
// Televizyonda bir cihaz "Kaldır"ılınca bağlantıları hemen kapanır. Ekranda kimin izlediği ve yönettiği de buradan
// gösterilir.
object Sessions {
    enum class Kind { WATCH, CONTROL, COMMAND }

    class Session(val token: String, val name: String, val kind: Kind, val socket: Socket) {
        // İzlemede görüntü gerçekten gitmeye başlayınca true olur (paylaşım kapalıyken bağlanıp hemen kapanan
        // denemeler ekranda görünmesin). Yönetmede baştan true.
        @Volatile var inUse = false
            private set

        fun startUse() {
            inUse = true
            TvState.changed()
        }
    }

    private val open = ConcurrentHashMap.newKeySet<Session>()

    // Bağlantıyı kaydeder. Anahtar tanınmıyorsa ya da bu arada kaldırıldıysa null döner; bağlantı kapatılmalı.
    fun start(context: Context, token: String, kind: Kind, socket: Socket): Session? {
        val name = Pairings.name(context, token) ?: return null
        val session = Session(token, name, kind, socket)
        open += session
        // Kaldırma, kayıttan hemen önce olduysa close() bu oturumu görmemiş olabilir: kayıttan sonra yeniden bakılır.
        if (!Pairings.isKnown(context, token)) {
            open -= session
            return null
        }
        if (kind == Kind.CONTROL) session.startUse()
        return session
    }

    fun end(session: Session) {
        open -= session
        if (session.inUse) TvState.changed()
    }

    // Şu an bu türde kullanan cihazların adları (aynı ad bir kez).
    fun names(kind: Kind): List<String> = open.filter { it.kind == kind && it.inUse }.map { it.name }.distinct()

    // Kaldırılan cihazın bağlantılarını kapatır. TLS bağlantısını kapatmak ağa yazabildiği için ayrı iş parçacığında.
    fun close(token: String) {
        val closing = open.filter { it.token == token }
        if (closing.isEmpty()) return
        thread(name = "kopru-tv-kapat") {
            for (session in closing) {
                try {
                    session.socket.close()
                } catch (_: IOException) {
                }
            }
        }
    }
}
