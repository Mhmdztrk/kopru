package com.muhammed.kopru

import kotlin.math.min

// Ekranı gör görüntüsünün telefonda nerede ve ne büyüklükte durduğunu tutar. Dokunuşlar buradan bilgisayar
// ekranındaki konuma çevrilir (0-1 arası). Android'e bağlı değildir.
class ScreenViewport {

    // Görünen resmin sol üst köşesi, görünüm içinde piksel olarak.
    var left = 0f
        private set
    var top = 0f
        private set
    var zoom = 1f
        private set

    private var viewWidth = 0f
    private var viewHeight = 0f
    private var frameWidth = 0f
    private var frameHeight = 0f

    val ready: Boolean
        get() = viewWidth > 0f && viewHeight > 0f && frameWidth > 0f && frameHeight > 0f

    val isZoomed: Boolean
        get() = zoom > MIN_ZOOM + ZOOM_EPSILON

    val scale: Float
        get() = if (ready) min(viewWidth / frameWidth, viewHeight / frameHeight) * zoom else 1f

    val shownWidth: Float
        get() = frameWidth * scale

    val shownHeight: Float
        get() = frameHeight * scale

    // Boyut değişince ekranın ortasındaki yer aynı kalır. Değişiklik olduysa true döner.
    fun setView(width: Int, height: Int): Boolean {
        if (width.toFloat() == viewWidth && height.toFloat() == viewHeight) return false
        keepingCenter {
            viewWidth = width.toFloat()
            viewHeight = height.toFloat()
        }
        return true
    }

    // Kalite değişince kare boyutu değişebilir, görüntünün yeri korunur.
    fun setFrame(width: Int, height: Int): Boolean {
        if (width.toFloat() == frameWidth && height.toFloat() == frameHeight) return false
        keepingCenter {
            frameWidth = width.toFloat()
            frameHeight = height.toFloat()
        }
        return true
    }

    // Parmakların altındaki nokta yerinde kalacak şekilde büyütür.
    fun zoomAround(factor: Float, x: Float, y: Float) {
        if (!ready) return
        val target = (zoom * factor).coerceIn(MIN_ZOOM, MAX_ZOOM)
        val change = target / zoom
        zoom = target
        left = x - (x - left) * change
        top = y - (y - top) * change
        clamp()
    }

    fun panBy(dx: Float, dy: Float) {
        if (!ready) return
        left += dx
        top += dy
        clamp()
    }

    // Çift dokunma: sığdırılmışsa dokunulan yere yaklaşır, yakınsa sığdırmaya döner.
    fun toggleZoom(x: Float, y: Float) {
        val factor = if (isZoomed) MIN_ZOOM / zoom else DOUBLE_TAP_ZOOM / zoom
        zoomAround(factor, x, y)
    }

    fun contains(x: Float, y: Float) =
        ready && x >= left && x <= left + shownWidth && y >= top && y <= top + shownHeight

    fun frameX(x: Float) = if (ready) ((x - left) / shownWidth).coerceIn(0f, 1f) else 0f

    fun frameY(y: Float) = if (ready) ((y - top) / shownHeight).coerceIn(0f, 1f) else 0f

    fun viewX(frameX: Float) = left + frameX * shownWidth

    fun viewY(frameY: Float) = top + frameY * shownHeight

    // Dokunmatik yüzey biçiminde imleç görünür kalsın diye görüntü imleci izler. Görüntü kaydıysa true döner.
    fun keepVisible(frameX: Float, frameY: Float): Boolean {
        if (!ready || !isZoomed) return false
        val marginX = viewWidth * FOLLOW_MARGIN
        val marginY = viewHeight * FOLLOW_MARGIN
        val x = viewX(frameX)
        val y = viewY(frameY)
        val dx = when {
            x < marginX -> marginX - x
            x > viewWidth - marginX -> viewWidth - marginX - x
            else -> 0f
        }
        val dy = when {
            y < marginY -> marginY - y
            y > viewHeight - marginY -> viewHeight - marginY - y
            else -> 0f
        }
        if (dx == 0f && dy == 0f) return false
        panBy(dx, dy)
        return true
    }

    private inline fun keepingCenter(change: () -> Unit) {
        val wasReady = ready
        val centerX = frameX(viewWidth / 2)
        val centerY = frameY(viewHeight / 2)
        change()
        if (!ready) return
        if (wasReady) {
            left = viewWidth / 2 - centerX * shownWidth
            top = viewHeight / 2 - centerY * shownHeight
        }
        clamp()
    }

    // Resim görünümden küçükse ortalanır, büyükse kenarından boşluk kalmaz.
    private fun clamp() {
        left = if (shownWidth <= viewWidth) (viewWidth - shownWidth) / 2 else left.coerceIn(viewWidth - shownWidth, 0f)
        top = if (shownHeight <= viewHeight) (viewHeight - shownHeight) / 2 else top.coerceIn(viewHeight - shownHeight, 0f)
    }

    companion object {
        const val MIN_ZOOM = 1f
        const val MAX_ZOOM = 5f
        const val DOUBLE_TAP_ZOOM = 2.5f
        private const val ZOOM_EPSILON = 0.01f
        private const val FOLLOW_MARGIN = 0.12f
    }
}
