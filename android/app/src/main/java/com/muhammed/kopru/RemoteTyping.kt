package com.muhammed.kopru

import android.text.Editable
import android.text.TextWatcher
import android.view.KeyEvent
import android.widget.EditText

// Alandaki metin before iken after olduysa kaç karakter silinip ne yazılacağını bulur.
fun typedDelta(before: String, after: String): Pair<Int, String> {
    val common = before.commonPrefixWith(after).length
    return Pair(before.codePointCount(common, before.length), after.substring(common))
}

// Ekranı gör'de telefonun klavyesini bilgisayara bağlar, yazılanlar anında gider. Klavyeler metni farklı yollarla
// iletir (harf harf, kelime kelime, otomatik düzeltme), bu yüzden alandaki değişiklik karşılaştırılır.
// Alanın başında görünmez bir karakter durur: boş alanda geri silme de böylece fark edilir.
class RemoteTyping(private val field: EditText, private val send: (String) -> Unit) {
    private var typed = ""
    private var syncing = false

    init {
        clear()
        field.addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, start: Int, count: Int, after: Int) = Unit

            override fun onTextChanged(s: CharSequence?, start: Int, before: Int, count: Int) = Unit

            override fun afterTextChanged(s: Editable) {
                if (!syncing) onEdited(s)
            }
        })
        field.setOnEditorActionListener { _, _, event ->
            if (event == null || event.action == KeyEvent.ACTION_DOWN) {
                send("!key enter")
                clear()
            }
            true
        }
    }

    fun clear() {
        typed = ""
        syncing = true
        field.setText(GUARD)
        field.setSelection(field.length())
        syncing = false
    }

    private fun onEdited(editable: Editable) {
        val now = editable.toString()
        val guarded = now.startsWith(GUARD)
        val after = now.removePrefix(GUARD)

        val (deleted, added) = if (!guarded && after.isEmpty() && typed.isEmpty()) Pair(1, "") else typedDelta(typed, after)
        typed = after
        repeat(deleted) { send("!key backspace") }
        if (added.isNotEmpty()) send("!text " + ControlLink.encodeText(added))

        if (!guarded) {
            syncing = true
            editable.insert(0, GUARD)
            syncing = false
        }
    }

    private companion object {
        const val GUARD = "​"
    }
}
