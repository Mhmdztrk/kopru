package com.muhammed.kopru

import android.app.Activity
import android.app.PendingIntent
import android.content.Intent
import android.os.Build
import android.os.Bundle
import android.service.quicksettings.Tile
import android.service.quicksettings.TileService

// Bildirim panelindeki düğme: uygulamayı açmadan son seçimlerle başlatır ya da durdurur.
class MicTileService : TileService() {

    override fun onStartListening() {
        super.onStartListening()
        val tile = qsTile ?: return
        tile.state = if (MicBus.isWorking) Tile.STATE_ACTIVE else Tile.STATE_INACTIVE
        tile.updateTile()
    }

    @Suppress("DEPRECATION")
    override fun onClick() {
        super.onClick()
        val intent = Intent(this, ToggleActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            startActivityAndCollapse(PendingIntent.getActivity(this, 0, intent, PendingIntent.FLAG_IMMUTABLE))
        } else {
            startActivityAndCollapse(intent)
        }
    }
}

// Android mikrofon servisini ancak görünür bir ekrandan başlatmaya izin veriyor; bu ekran anında kapanır.
class ToggleActivity : Activity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        when {
            MicBus.isWorking -> MicControl.stop(this)
            MicControl.missingPermissions(this).isEmpty() && MicControl.isConfigured(this) -> MicControl.start(this)
            else -> startActivity(Intent(this, MainActivity::class.java))
        }
        finish()
    }
}
