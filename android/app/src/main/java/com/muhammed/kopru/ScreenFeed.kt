package com.muhammed.kopru

import android.app.Activity
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.RectF
import java.io.BufferedInputStream
import java.io.DataInputStream
import java.io.EOFException
import java.io.IOException
import java.util.concurrent.ExecutorService
import java.util.concurrent.Executors
import kotlin.concurrent.thread

// Bilgisayar ekranının canlı akışı: "Ekranı gör" ve tabletteki ekrana çizme kullanır.
// Bilgisayar 4.25 ve sonrasıysa yeni akış gelir (bkz. bilgisayardaki ScreenStream): ekran parçalar halinde, sadece
// değişenler; her kare ekrana konunca bilgisayara 1 bayt onay gider. Bilgisayar onay gelmeden yeni kare yollamadığı
// için bağlantı yavaşlasa da kareler birikmez, görüntü geride kalmaz. Eski bilgisayarda eski akış: bütün kare JPEG.
// 4.26 ve sonrası (3. sürüm) ayrıca: imleç görüntüye çizilmez, şekli ve yeri ayrı gelir; ekran seçilebilir; görünen
// (yakınlaştırılan) bölge bilgisayara bildirilir, orası önce ve tam boyda netleşir. Parça yerinden küçük gelebilir
// (bağlantı yavaşken hareket yarım boyda gider), o zaman yerine büyütülerek çizilir.
// Görüntü tek bir değişebilir bitmap'te tutulur ve yerinde güncellenir. Parçalar çözülürken aynı bitmap'ler yeniden
// kullanılır: her karede bellek ayrılıp çöp toplayıcı yorulmaz, görüntü takılmaz.
class ScreenFeed(
    private val activity: Activity,
    private val listener: Listener,
    @Volatile private var screen: Int = 0,
    // Bilgisayar yerine başka bir kaynağa (televizyondaki Köprü TV) bağlanmak için: selamı da gönderilmiş bağlantıyı
    // açar. Verilmezse eşleşilen bilgisayara bağlanılır.
    private val opener: (() -> Connection)? = null,
    // Kaynağa göre değişen durum yazıları. Verilmezse bilgisayar için olanlar kullanılır.
    private val disabledText: String? = null,
    private val failedText: String? = null,
) {

    interface Listener {
        fun onScreenStatus(text: String)

        // Yeni boyutta tuval: görünüme bu bitmap konur. Sonraki kareler aynı bitmap'i günceller.
        fun onScreenCanvas(bitmap: Bitmap)

        // Tuval güncellendi, görünüm yeniden çizilmeli.
        fun onScreenUpdated()

        // İmlecin şekli (sıcak nokta bitmap içinde) ve tuvaldeki yeri. Sadece 3. sürümde gelir.
        fun onCursorShape(bitmap: Bitmap, hotX: Int, hotY: Int) {}

        fun onCursor(x: Int, y: Int, visible: Boolean) {}

        fun onScreens(layout: ScreenLayout) {}

        // Karşı taraf ekran paylaşımının kapalı olduğunu bildirdi. Bağlantı birazdan yeniden denenir.
        fun onScreenDisabled() {}

        // Bağlanılamadı ya da bağlantı koptu. Kabul edilmeyen bağlantıda hata RejectedException olur.
        fun onScreenFailed(error: IOException) {}
    }

    // Karşı taraf bağlantıyı akış başlamadan kapattı: anahtar geçersiz sayıldı.
    class RejectedException : IOException("Bağlantı kabul edilmedi")

    // Akışta olamayacak bir uzunluk ya da boyut geldi: bağlantı kesilir, bellek taşmaz.
    private class BadStreamException : IOException("Ekran akışı bozuk")

    private class Part(val x: Int, val y: Int, val width: Int, val height: Int, val bitmap: Bitmap)

    @Volatile private var running = false
    @Volatile private var connection: Connection? = null
    @Volatile private var upstream: ExecutorService? = null
    @Volatile private var view: IntArray? = null
    private var reader: Thread? = null
    private val pool = ArrayDeque<Bitmap>()
    private var data = ByteArray(256 * 1024)
    private val target = RectF()
    private val scalePaint = Paint(Paint.FILTER_BITMAP_FLAG)

    // Sadece arayüz iş parçacığından.
    var bitmap: Bitmap? = null
        private set

    // Bilgisayar imleci ayrı yolluyor (3. sürüm): imleç görüntüde yok, istemci çizer.
    @Volatile var separateCursor = false
        private set

    fun start() {
        if (running) return
        running = true
        reader = thread(name = "ekran") { loop() }
    }

    fun stop() {
        running = false
        connection?.let { open -> thread(name = "ekran-kapat") { open.close() } }
        reader?.interrupt()
        reader = null
    }

    // Ekranlardan biri seçilir (0 ana ekran). Bağlantı yeniden kurulunca da bu ekran istenir.
    fun selectScreen(index: Int) {
        screen = index
        send(byteArrayOf(SCREEN_REQUEST.toByte(), index.toByte()))
    }

    // Telefonda görünen bölge, tuval pikseli olarak.
    fun setView(x: Int, y: Int, width: Int, height: Int) {
        val area = intArrayOf(x, y, width, height)
        if (area.contentEquals(view)) return
        view = area
        send(viewRequest(area))
    }

    private fun viewRequest(area: IntArray): ByteArray {
        val bytes = ByteArray(9)
        bytes[0] = VIEW_REQUEST.toByte()
        for (i in 0 until 4) {
            val value = area[i].coerceIn(0, 0xFFFF)
            bytes[1 + i * 2] = value.toByte()
            bytes[2 + i * 2] = (value shr 8).toByte()
        }
        return bytes
    }

    // Onay ve istekler ağ işi: arayüz iş parçacığında yazılamaz, sırayla tek iş parçacığından gider.
    private fun send(bytes: ByteArray) {
        val open = connection ?: return
        val writer = upstream ?: return
        if (!separateCursor && bytes[0].toInt() != ACK) return
        try {
            writer.execute {
                try {
                    open.output.write(bytes)
                    open.output.flush()
                } catch (_: IOException) {
                    // Bağlantı kapandı; okuma tarafı fark eder.
                }
            }
        } catch (_: java.util.concurrent.RejectedExecutionException) {
            // Bağlantı kapanıyor.
        }
    }

    private fun loop() {
        val prefs = Prefs(activity)
        if (opener == null && prefs.mode == LinkMode.BLUETOOTH) {
            status(activity.getString(R.string.status_needs_network))
            return
        }
        while (running) {
            try {
                val open = opener?.invoke() ?: Links.openPaired(prefs, Links.SCREEN_STREAM, version = VERSION)
                connection = open
                val input = DataInputStream(BufferedInputStream(open.input, BUFFER_BYTES))
                val first = ByteArray(4)
                try {
                    input.readFully(first)
                } catch (_: EOFException) {
                    throw RejectedException()
                }
                when {
                    first.contentEquals(MAGIC3) -> readParts(input, extended = true)
                    first.contentEquals(MAGIC2) -> readParts(input, extended = false)
                    else -> readLegacy(input, first)
                }
            } catch (e: IOException) {
                if (running) {
                    status(failedText ?: activity.getString(R.string.screen_failed))
                    activity.runOnUiThread { if (running) listener.onScreenFailed(e) }
                }
            } finally {
                connection?.close()
                connection = null
            }
            if (running) {
                try {
                    Thread.sleep(RETRY_DELAY_MS)
                } catch (_: InterruptedException) {
                    return
                }
            }
        }
    }

    // Yeni akış: [tür][uzunluk][içerik] iletileri.
    private fun readParts(input: DataInputStream, extended: Boolean) {
        val writer = Executors.newSingleThreadExecutor()
        upstream = writer
        separateCursor = extended
        if (extended) {
            if (screen != 0) send(byteArrayOf(SCREEN_REQUEST.toByte(), screen.toByte()))
            view?.let { send(viewRequest(it)) }
        }
        try {
            while (running) {
                val type = input.readUnsignedByte()
                val length = Integer.reverseBytes(input.readInt())
                if (length < 0 || length > MAX_MESSAGE_BYTES) throw BadStreamException()
                when (type) {
                    SIZE -> {
                        if (length < 4) throw BadStreamException()
                        val width = readShort(input)
                        val height = readShort(input)
                        checkCanvas(width, height)
                        input.skipFully(length - 4)
                        activity.runOnUiThread { if (running) newCanvas(width, height) }
                    }
                    FRAME -> {
                        val count = readShort(input)
                        val parts = ArrayList<Part>(count)
                        repeat(count) {
                            val x = readShort(input)
                            val y = readShort(input)
                            val width = readShort(input)
                            val height = readShort(input)
                            val size = Integer.reverseBytes(input.readInt())
                            readImage(input, size)
                            decode(size, width, height)?.let { parts += Part(x, y, width, height, it) }
                        }
                        activity.runOnUiThread {
                            draw(parts)
                            send(byteArrayOf(ACK.toByte()))
                        }
                    }
                    DISABLED -> {
                        status(disabledText ?: activity.getString(R.string.screen_disabled))
                        activity.runOnUiThread { if (running) listener.onScreenDisabled() }
                        return
                    }
                    CURSOR_SHAPE -> {
                        if (length > MAX_CURSOR_BYTES) throw BadStreamException()
                        val bytes = ByteArray(length)
                        input.readFully(bytes)
                        cursorShape(bytes)?.let { (shape, hotX, hotY) ->
                            activity.runOnUiThread { if (running) listener.onCursorShape(shape, hotX, hotY) }
                        }
                    }
                    CURSOR -> {
                        if (length < 5) throw BadStreamException()
                        val x = readShort(input).toShort().toInt()
                        val y = readShort(input).toShort().toInt()
                        val visible = input.readUnsignedByte() != 0
                        input.skipFully(length - 5)
                        activity.runOnUiThread { if (running) listener.onCursor(x, y, visible) }
                    }
                    SCREENS -> {
                        if (length > MAX_LAYOUT_BYTES) throw BadStreamException()
                        val bytes = ByteArray(length)
                        input.readFully(bytes)
                        val layout = ScreenLayout.read(bytes) ?: throw BadStreamException()
                        activity.runOnUiThread { if (running) listener.onScreens(layout) }
                    }
                    else -> input.skipFully(length)
                }
            }
        } finally {
            upstream = null
            writer.shutdown()
        }
    }

    // Eski akış: [4 bayt uzunluk][2 bayt en][2 bayt boy][JPEG], onay yok.
    private fun readLegacy(input: DataInputStream, first: ByteArray) {
        separateCursor = false
        var length = (first[0].toInt() and 0xFF) or ((first[1].toInt() and 0xFF) shl 8) or
            ((first[2].toInt() and 0xFF) shl 16) or ((first[3].toInt() and 0xFF) shl 24)
        while (running) {
            if (length == 0) {
                status(activity.getString(R.string.screen_disabled))
                return
            }
            val width = readShort(input)
            val height = readShort(input)
            readImage(input, length)
            val frame = decode(length, width, height)
            if (frame != null) {
                activity.runOnUiThread {
                    if (bitmap?.width != frame.width || bitmap?.height != frame.height) newCanvas(frame.width, frame.height)
                    draw(listOf(Part(0, 0, frame.width, frame.height, frame)))
                }
            }
            length = Integer.reverseBytes(input.readInt())
        }
    }

    // JPEG'i data'ya okur. Uzunluk bir ekran görüntüsü için olamayacak kadar büyükse bağlantı kesilir.
    private fun readImage(input: DataInputStream, size: Int) {
        if (size <= 0 || size > MAX_IMAGE_BYTES) throw BadStreamException()
        if (data.size < size) data = ByteArray(minOf(size.toLong() + size / 4, MAX_IMAGE_BYTES.toLong()).toInt())
        input.readFully(data, 0, size)
    }

    // Tuval bir ekrandan büyük olamaz: 8K'nın biraz üstü sınır, yoksa bitmap için bellek yetmez.
    private fun checkCanvas(width: Int, height: Int) {
        if (width <= 0 || height <= 0 || width.toLong() * height > MAX_CANVAS_PIXELS) throw BadStreamException()
    }

    private fun newCanvas(width: Int, height: Int) {
        val canvas = Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888)
        canvas.eraseColor(Color.BLACK)
        // Yoğunluk ayarı resmi ölçeklemesin: yerleşim hesabı kare boyutuna göre yapılıyor.
        canvas.density = Bitmap.DENSITY_NONE
        bitmap = canvas
        listener.onScreenCanvas(canvas)
    }

    private fun draw(parts: List<Part>) {
        val target = bitmap
        if (target != null && running) {
            val canvas = Canvas(target)
            for (part in parts) {
                if (part.bitmap.width == part.width && part.bitmap.height == part.height) {
                    canvas.drawBitmap(part.bitmap, part.x.toFloat(), part.y.toFloat(), null)
                } else {
                    this.target.set(part.x.toFloat(), part.y.toFloat(), (part.x + part.width).toFloat(), (part.y + part.height).toFloat())
                    canvas.drawBitmap(part.bitmap, null, this.target, scalePaint)
                }
            }
        }
        for (part in parts) release(part.bitmap)
        if (target != null && running) listener.onScreenUpdated()
    }

    // Havuzda yeterince büyük bir bitmap varsa JPEG onun belleğine çözülür. Resmin kendi boyutu önce okunur:
    // bir ekrandan büyük resim çözülmez (bellek taşmasın).
    private fun decode(length: Int, width: Int, height: Int): Bitmap? {
        val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
        BitmapFactory.decodeByteArray(data, 0, length, bounds)
        if (bounds.outWidth <= 0 || bounds.outHeight <= 0) return null
        checkCanvas(bounds.outWidth, bounds.outHeight)
        val options = BitmapFactory.Options().apply {
            inMutable = true
            inPreferredConfig = Bitmap.Config.ARGB_8888
        }
        val needed = width.toLong() * height * 4
        synchronized(pool) {
            pool.firstOrNull { it.allocationByteCount >= needed }?.let {
                pool.remove(it)
                options.inBitmap = it
            }
        }
        return try {
            BitmapFactory.decodeByteArray(data, 0, length, options)
        } catch (_: IllegalArgumentException) {
            options.inBitmap = null
            BitmapFactory.decodeByteArray(data, 0, length, options)
        }
    }

    // Havuzda en büyükleri kalır: küçük bitmap büyük parçaya yetmez.
    private fun release(bitmap: Bitmap) {
        synchronized(pool) {
            pool.addLast(bitmap)
            if (pool.size > POOL_SIZE) pool.remove(pool.minBy { it.allocationByteCount })
        }
    }

    // İçerik: sıcak nokta x, y, en, boy (2'şer bayt), sonra BGRA pikseller (saydamlık ön çarpımsız).
    private fun cursorShape(bytes: ByteArray): Triple<Bitmap, Int, Int>? {
        if (bytes.size < 8) return null
        fun short(at: Int) = (bytes[at].toInt() and 0xFF) or ((bytes[at + 1].toInt() and 0xFF) shl 8)
        val width = short(4)
        val height = short(6)
        if (width == 0 || height == 0 || bytes.size < 8L + width.toLong() * height * 4) return null
        val colors = IntArray(width * height) { i ->
            val o = 8 + i * 4
            ((bytes[o + 3].toInt() and 0xFF) shl 24) or ((bytes[o + 2].toInt() and 0xFF) shl 16) or
                ((bytes[o + 1].toInt() and 0xFF) shl 8) or (bytes[o].toInt() and 0xFF)
        }
        val shape = Bitmap.createBitmap(colors, width, height, Bitmap.Config.ARGB_8888)
        shape.density = Bitmap.DENSITY_NONE
        return Triple(shape, short(0), short(2))
    }

    private fun status(text: String) = activity.runOnUiThread { if (running) listener.onScreenStatus(text) }

    private fun readShort(input: DataInputStream): Int =
        input.readUnsignedByte() or (input.readUnsignedByte() shl 8)

    private fun DataInputStream.skipFully(count: Int) {
        var left = count
        while (left > 0) {
            val skipped = skipBytes(left)
            if (skipped <= 0) {
                readUnsignedByte()
                left--
            } else {
                left -= skipped
            }
        }
    }

    companion object {
        // Bilgisayardaki ScreenStream.Version ve imzalarıyla aynı olmalı.
        const val VERSION = 3

        // Bozuk ya da kötü niyetli akışa karşı üst sınırlar.
        private const val MAX_MESSAGE_BYTES = 64 * 1024 * 1024
        private const val MAX_IMAGE_BYTES = 32 * 1024 * 1024
        private const val MAX_CURSOR_BYTES = 1024 * 1024
        private const val MAX_LAYOUT_BYTES = 64 * 1024
        private const val MAX_CANVAS_PIXELS = 40_000_000L
        private val MAGIC2 = "KSC2".toByteArray(Charsets.US_ASCII)
        private val MAGIC3 = "KSC3".toByteArray(Charsets.US_ASCII)
        private const val SIZE = 1
        private const val FRAME = 2
        private const val DISABLED = 3
        private const val CURSOR_SHAPE = 5
        private const val CURSOR = 6
        private const val SCREENS = 7
        private const val ACK = 1
        private const val VIEW_REQUEST = 2
        private const val SCREEN_REQUEST = 3
        private const val POOL_SIZE = 4
        private const val BUFFER_BYTES = 64 * 1024
        private const val RETRY_DELAY_MS = 2000L
    }
}

// Bilgisayarın ekranları: seçili olanı ve hepsini kapsayan alan (gerçek piksel).
class ScreenLayout(
    val selected: Int,
    private val areaX: Int,
    private val areaY: Int,
    private val areaWidth: Int,
    private val areaHeight: Int,
    val screens: List<Screen>,
) {
    class Screen(val x: Int, val y: Int, val width: Int, val height: Int, val primary: Boolean)

    val current: Screen
        get() = screens[selected.coerceIn(0, screens.size - 1)]

    // Seçili ekranda 0-1 arası konum, bütün ekranları kapsayan alanda 0-1 arası konuma çevrilir.
    fun toVirtual(x: Float, y: Float): Pair<Float, Float> {
        val screen = current
        return Pair(
            (screen.x - areaX + x * screen.width) / areaWidth,
            (screen.y - areaY + y * screen.height) / areaHeight,
        )
    }

    companion object {
        // İçerik eksikse null.
        fun read(bytes: ByteArray): ScreenLayout? {
            fun int(at: Int) = (bytes[at].toInt() and 0xFF) or ((bytes[at + 1].toInt() and 0xFF) shl 8) or
                ((bytes[at + 2].toInt() and 0xFF) shl 16) or ((bytes[at + 3].toInt() and 0xFF) shl 24)
            fun short(at: Int) = (bytes[at].toInt() and 0xFF) or ((bytes[at + 1].toInt() and 0xFF) shl 8)
            if (bytes.size < 18) return null
            val count = bytes[0].toInt() and 0xFF
            if (bytes.size < 18 + count * 13) return null
            val screens = (0 until count).map { i ->
                val at = 18 + i * 13
                Screen(int(at), int(at + 4), short(at + 8), short(at + 10), bytes[at + 12].toInt() != 0)
            }.ifEmpty { listOf(Screen(0, 0, 1, 1, true)) }
            return ScreenLayout(bytes[1].toInt() and 0xFF, int(2), int(6), maxOf(1, int(10)), maxOf(1, int(14)), screens)
        }
    }
}
