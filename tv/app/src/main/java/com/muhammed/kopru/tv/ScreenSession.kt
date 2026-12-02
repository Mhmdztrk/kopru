package com.muhammed.kopru.tv

import android.content.Context
import android.graphics.Bitmap
import android.os.SystemClock
import java.io.BufferedOutputStream
import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.io.IOException
import java.io.OutputStream
import java.net.Socket
import java.nio.IntBuffer
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.locks.ReentrantLock
import kotlin.concurrent.thread
import kotlin.concurrent.withLock

// Bir izleyiciye (telefon ya da bilgisayar) televizyon ekranını "KSC3" akışıyla yollar. Biçim bilgisayardaki
// ScreenStream.cs ile aynı, sadeleştirilmiş hali: imleç ve ekran listesi yok.
// Ekran 64 piksellik parçalara bölünür, sadece değişen parçalar JPEG olarak gider. Önce hareket kalitesinde gider;
// ekran 450 ms durunca aynı yerler net kalitede yeniden gider. İzleyici her kareyi gösterince bir bayt onay yollar.
// Yolda en çok iki kare olur, bağlantı yavaşlasa da kareler birikmez, görüntü geride kalmaz.
class ScreenSession(
    private val context: Context,
    private val socket: Socket,
    private val input: DataInputStream,
    private val capture: ScreenCapture,
    private val session: Sessions.Session,
) {
    private val output = BufferedOutputStream(socket.getOutputStream(), OUTPUT_BUFFER)
    private val inFlight = AtomicInteger()
    private val ackLock = ReentrantLock()
    private val acked = ackLock.newCondition()
    @Volatile private var closed = false

    private var width = 0
    private var height = 0
    private var columns = 0
    private var rows = 0
    private var current = IntArray(0)
    private var sent = IntArray(0)
    private var changed = BooleanArray(0)
    private var unrefined = BooleanArray(0)
    private var canvas: Bitmap? = null
    private val jpeg = ByteArrayOutputStream(256 * 1024)
    private val frame = ByteArrayOutputStream(256 * 1024)
    private var lastWriteAt = 0L
    private var lastChangeAt = 0L

    fun run() {
        output.write(MAGIC)
        if (!capture.active) {
            message(DISABLED, ByteArray(0))
            output.flush()
            return
        }
        output.flush()
        session.startUse()
        TvState.viewerJoined()
        capture.viewerJoined()
        val reader = thread(name = "ekran-onay") { readRequests() }
        try {
            loop()
        } finally {
            closed = true
            capture.viewerLeft()
            TvState.viewerLeft()
            canvas?.recycle()
            canvas = null
            try {
                socket.close()
            } catch (_: IOException) {
            }
            reader.interrupt()
        }
    }

    private fun loop() {
        var seen = -1L
        var checkedAt = 0L
        while (!closed) {
            if (!capture.active) {
                message(DISABLED, ByteArray(0))
                output.flush()
                return
            }
            val now = SystemClock.uptimeMillis()
            if (now - checkedAt >= KEEPALIVE_MS) {
                // Televizyonda "Kaldır" denen cihaz hemen kopar (Sessions.close bağlantıyı zaten kapatır).
                if (!Pairings.isKnown(context, session.token)) return
                checkedAt = now
            }
            if (capture.width != width || capture.height != height) {
                resize(capture.width, capture.height)
                seen = -1
            }
            if (inFlight.get() >= MAX_IN_FLIGHT) {
                ackLock.withLock { if (inFlight.get() >= MAX_IN_FLIGHT && !closed) acked.await(WAIT_MS, TimeUnit.MILLISECONDS) }
                continue
            }

            val latest = capture.waitFrame(seen, WAIT_MS)
            if (latest != seen && latest > 0) {
                val copied = capture.copyFrame(current)
                if (copied < 0) continue
                seen = copied
                val count = findChanges()
                if (count > 0) {
                    sendTiles(changed, count, MOTION_QUALITY, markUnrefined = true)
                    lastChangeAt = SystemClock.uptimeMillis()
                    continue
                }
            }
            val idle = SystemClock.uptimeMillis()
            if (idle - lastChangeAt >= REFINE_AFTER_MS && unrefined.any { it }) {
                sendTiles(unrefined, unrefined.count { it }, REFINE_QUALITY, markUnrefined = false)
                unrefined.fill(false)
            } else if (idle - lastWriteAt >= KEEPALIVE_MS) {
                message(KEEPALIVE, ByteArray(0))
                output.flush()
            }
        }
    }

    private fun resize(width: Int, height: Int) {
        this.width = width
        this.height = height
        columns = (width + TILE - 1) / TILE
        rows = (height + TILE - 1) / TILE
        current = IntArray(width * height)
        // Başta gönderilmiş görüntü boş sayılır: ilk karede her parça değişmiş görünür.
        sent = IntArray(width * height)
        changed = BooleanArray(columns * rows)
        unrefined = BooleanArray(columns * rows)
        canvas?.recycle()
        canvas = Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888)
        val size = ByteArray(4)
        writeShort(size, 0, width)
        writeShort(size, 2, height)
        message(SIZE, size)
        output.flush()
    }

    private fun findChanges(): Int {
        var count = 0
        for (row in 0 until rows) {
            val top = row * TILE
            val bottom = minOf(top + TILE, height)
            for (column in 0 until columns) {
                val left = column * TILE
                val right = minOf(left + TILE, width)
                var different = false
                var y = top
                while (y < bottom && !different) {
                    var i = y * width + left
                    val end = y * width + right
                    while (i < end) {
                        if (current[i] != sent[i]) {
                            different = true
                            break
                        }
                        i++
                    }
                    y++
                }
                changed[row * columns + column] = different
                if (different) count++
            }
        }
        return count
    }

    // Seçili parçalar dikdörtgenlere toplanır (satırdaki ardışık parçalar, alt satırda aynı aralık varsa birleşir).
    // Parçaların yarısından fazlası seçiliyse tek bir tam kare gider.
    private fun sendTiles(selected: BooleanArray, count: Int, quality: Int, markUnrefined: Boolean) {
        val whole = count * 2 > selected.size
        val rectangles = if (whole) listOf(intArrayOf(0, 0, width, height)) else gather(selected)
        val bitmap = canvas ?: return
        bitmap.copyPixelsFromBuffer(IntBuffer.wrap(current))

        frame.reset()
        writeShortTo(frame, rectangles.size)
        for ((x, y, w, h) in rectangles) {
            val full = x == 0 && y == 0 && w == width && h == height
            val part = if (full) bitmap else Bitmap.createBitmap(bitmap, x, y, w, h)
            jpeg.reset()
            part.compress(Bitmap.CompressFormat.JPEG, quality, jpeg)
            if (part !== bitmap) part.recycle()
            writeShortTo(frame, x)
            writeShortTo(frame, y)
            writeShortTo(frame, w)
            writeShortTo(frame, h)
            writeIntTo(frame, jpeg.size())
            jpeg.writeTo(frame)
        }
        inFlight.incrementAndGet()
        message(FRAME, frame)
        output.flush()

        // Hareket kalitesinde gidenler sonra net kalitede yeniden gidecek.
        if (markUnrefined) {
            if (whole) {
                unrefined.fill(true)
            } else {
                for (index in selected.indices) if (selected[index]) unrefined[index] = true
            }
            System.arraycopy(current, 0, sent, 0, current.size)
        }
    }

    private fun gather(selected: BooleanArray): List<IntArray> {
        val result = ArrayList<IntArray>()
        // Bir önceki satırda açık kalan dikdörtgenler: [başlangıç sütunu, bitiş sütunu] -> sonuçtaki yeri.
        var open = HashMap<Long, Int>()
        for (row in 0 until rows) {
            val next = HashMap<Long, Int>()
            var column = 0
            while (column < columns) {
                if (!selected[row * columns + column]) {
                    column++
                    continue
                }
                val start = column
                while (column < columns && selected[row * columns + column]) column++
                val key = start.toLong() shl 32 or column.toLong()
                val previous = open[key]
                if (previous != null) {
                    val rectangle = result[previous]
                    rectangle[3] = minOf((row + 1) * TILE, height) - rectangle[1]
                    next[key] = previous
                } else {
                    val left = start * TILE
                    val top = row * TILE
                    result += intArrayOf(left, top, minOf(column * TILE, width) - left, minOf(top + TILE, height) - top)
                    next[key] = result.size - 1
                }
            }
            open = next
        }
        return result
    }

    private fun readRequests() {
        try {
            while (!closed) {
                when (input.read()) {
                    ACK -> {
                        if (inFlight.decrementAndGet() < 0) inFlight.set(0)
                        ackLock.withLock { acked.signalAll() }
                    }
                    VIEW_REQUEST -> input.skipBytes(8)
                    SCREEN_REQUEST -> input.skipBytes(1)
                    else -> break
                }
            }
        } catch (_: IOException) {
            // Bağlantı kapandı.
        } finally {
            closed = true
            ackLock.withLock { acked.signalAll() }
        }
    }

    private fun message(type: Int, payload: ByteArray) {
        output.write(type)
        writeInt(output, payload.size)
        output.write(payload)
        lastWriteAt = SystemClock.uptimeMillis()
    }

    private fun message(type: Int, payload: ByteArrayOutputStream) {
        output.write(type)
        writeInt(output, payload.size())
        payload.writeTo(output)
        lastWriteAt = SystemClock.uptimeMillis()
    }

    private companion object {
        val MAGIC = "KSC3".toByteArray(Charsets.US_ASCII)
        const val SIZE = 1
        const val FRAME = 2
        const val DISABLED = 3
        const val KEEPALIVE = 4
        const val ACK = 1
        const val VIEW_REQUEST = 2
        const val SCREEN_REQUEST = 3
        const val TILE = 64
        const val MAX_IN_FLIGHT = 2
        const val MOTION_QUALITY = 70
        const val REFINE_QUALITY = 90
        const val REFINE_AFTER_MS = 450L
        const val KEEPALIVE_MS = 2000L
        const val WAIT_MS = 100L
        const val OUTPUT_BUFFER = 64 * 1024

        fun writeShort(bytes: ByteArray, at: Int, value: Int) {
            bytes[at] = value.toByte()
            bytes[at + 1] = (value shr 8).toByte()
        }

        fun writeShortTo(out: OutputStream, value: Int) {
            out.write(value and 0xFF)
            out.write((value shr 8) and 0xFF)
        }

        fun writeIntTo(out: OutputStream, value: Int) = writeInt(out, value)

        fun writeInt(out: OutputStream, value: Int) {
            out.write(value and 0xFF)
            out.write((value shr 8) and 0xFF)
            out.write((value shr 16) and 0xFF)
            out.write((value shr 24) and 0xFF)
        }
    }
}
