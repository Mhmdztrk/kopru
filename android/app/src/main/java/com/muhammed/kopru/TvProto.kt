package com.muhammed.kopru

import java.io.ByteArrayOutputStream
import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream

// Google TV kumandasının konuştuğu protobuf biçiminin ihtiyaç duyulan küçük kısmı: sayı (varint) ve iç içe ileti
// (uzunluklu) alanları. Kütüphane eklenmedi, kod küçültülünce yansımaya dayanan bir şey kalmasın.
class ProtoWriter {
    private val out = ByteArrayOutputStream()

    fun number(field: Int, value: Long): ProtoWriter {
        writeVarint(out, (field.toLong() shl 3) or WIRE_VARINT)
        writeVarint(out, value)
        return this
    }

    fun number(field: Int, value: Int) = number(field, value.toLong())

    fun flag(field: Int, value: Boolean) = number(field, if (value) 1L else 0L)

    fun bytes(field: Int, value: ByteArray): ProtoWriter {
        writeVarint(out, (field.toLong() shl 3) or WIRE_LENGTH)
        writeVarint(out, value.size.toLong())
        out.write(value)
        return this
    }

    fun text(field: Int, value: String) = bytes(field, value.toByteArray(Charsets.UTF_8))

    fun message(field: Int, build: ProtoWriter.() -> Unit) = bytes(field, ProtoWriter().apply(build).toByteArray())

    fun toByteArray(): ByteArray = out.toByteArray()

    companion object {
        const val WIRE_VARINT = 0L
        const val WIRE_LENGTH = 2L
    }
}

// Çözülmüş ileti: alan numarasına göre değerler. Sayılar Long, uzunluklu alanlar ByteArray olarak durur.
class ProtoFields private constructor(private val values: Map<Int, List<Any>>) {

    fun has(field: Int) = values.containsKey(field)

    fun number(field: Int): Long = values[field]?.lastOrNull() as? Long ?: 0L

    fun bytes(field: Int): ByteArray? = values[field]?.lastOrNull() as? ByteArray

    fun text(field: Int): String = bytes(field)?.toString(Charsets.UTF_8).orEmpty()

    fun message(field: Int): ProtoFields? = bytes(field)?.let { parse(it) }

    fun messages(field: Int): List<ProtoFields> = values[field].orEmpty().filterIsInstance<ByteArray>().map { parse(it) }

    companion object {
        fun parse(data: ByteArray): ProtoFields {
            val values = HashMap<Int, MutableList<Any>>()
            var at = 0
            fun varint(): Long {
                var result = 0L
                var shift = 0
                while (true) {
                    if (at >= data.size) throw IOException("İleti yarım")
                    val byte = data[at++].toInt() and 0xFF
                    result = result or ((byte and 0x7F).toLong() shl shift)
                    if (byte and 0x80 == 0) return result
                    shift += 7
                    if (shift > 63) throw IOException("Sayı bozuk")
                }
            }
            while (at < data.size) {
                val key = varint()
                val field = (key ushr 3).toInt()
                val value: Any = when ((key and 7).toInt()) {
                    0 -> varint()
                    1 -> {
                        at += 8
                        0L
                    }
                    2 -> {
                        val length = varint().toInt()
                        if (length < 0 || at + length > data.size) throw IOException("İleti yarım")
                        data.copyOfRange(at, at + length).also { at += length }
                    }
                    5 -> {
                        at += 4
                        0L
                    }
                    else -> throw IOException("Bilinmeyen alan türü")
                }
                if (at > data.size) throw IOException("İleti yarım")
                values.getOrPut(field) { ArrayList() } += value
            }
            return ProtoFields(values)
        }
    }
}

// Her ileti başında uzunluğu (varint) ile gider.
object ProtoFrames {
    private const val MAX_MESSAGE = 1 shl 20

    fun write(output: OutputStream, message: ByteArray) {
        val framed = ByteArrayOutputStream(message.size + 5)
        writeVarint(framed, message.size.toLong())
        framed.write(message)
        output.write(framed.toByteArray())
        output.flush()
    }

    fun read(input: InputStream): ByteArray {
        var length = 0
        var shift = 0
        while (true) {
            val byte = input.read()
            if (byte < 0) throw EOFException()
            length = length or ((byte and 0x7F) shl shift)
            if (byte and 0x80 == 0) break
            shift += 7
            if (shift > 28) throw IOException("Uzunluk bozuk")
        }
        if (length < 0 || length > MAX_MESSAGE) throw IOException("İleti çok büyük")
        val message = ByteArray(length)
        var read = 0
        while (read < length) {
            val count = input.read(message, read, length - read)
            if (count < 0) throw EOFException()
            read += count
        }
        return message
    }
}

private fun writeVarint(out: OutputStream, value: Long) {
    var rest = value
    while (true) {
        if (rest and 0x7FL.inv() == 0L) {
            out.write(rest.toInt())
            return
        }
        out.write(((rest and 0x7F) or 0x80).toInt())
        rest = rest ushr 7
    }
}
