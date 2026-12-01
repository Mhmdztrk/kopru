package com.muhammed.kopru

import kotlin.math.abs
import kotlin.math.hypot
import kotlin.math.max
import kotlin.math.min

enum class TwoFingerMove { UNDECIDED, PINCH, SCROLL }

// İki parmağın başlangıçtan beri yer değiştirmesine bakarak sıkıştırma ile paralel kaydırmayı ayırır.
// spread: parmaklar arası uzaklığın değişimi. slop: karar için gereken en az hareket.
fun classifyTwoFingers(ax: Float, ay: Float, bx: Float, by: Float, spread: Float, slop: Float): TwoFingerMove {
    val a = hypot(ax, ay)
    val b = hypot(bx, by)
    val far = max(a, b)
    if (far < slop) return TwoFingerMove.UNDECIDED

    // Bir parmak duruyor: öteki ya ondan uzaklaşıyordur (sıkıştırma) ya da yanından geçiyordur.
    if (min(a, b) < slop * RESTING_FINGER) {
        return when {
            spread >= slop * LONE_FINGER_PINCH -> TwoFingerMove.PINCH
            far >= slop * LONE_FINGER_SCROLL -> TwoFingerMove.SCROLL
            else -> TwoFingerMove.UNDECIDED
        }
    }

    val sameWay = (ax * bx + ay * by) / (a * b) > PARALLEL_COSINE
    val travel = hypot((ax + bx) / 2, (ay + by) / 2)
    return if (sameWay && spread < travel * MAX_SPREAD_PER_TRAVEL) TwoFingerMove.SCROLL else TwoFingerMove.PINCH
}

private const val RESTING_FINGER = 0.5f
private const val LONE_FINGER_PINCH = 1.5f
private const val LONE_FINGER_SCROLL = 2f
private const val PARALLEL_COSINE = 0.5f
private const val MAX_SPREAD_PER_TRAVEL = 1f

// Parmak hareketini fare tekerleği adımına çevirir. Küsurat sonraki harekete kalır.
// Doğal yönde sayfa parmakla birlikte gider: parmak aşağı inince tekerlek yukarı döner.
class ScrollNotches(private val pixelsPerNotch: Float, private val natural: Boolean) {
    private var carry = 0f

    fun add(dy: Float): Int {
        carry += if (natural) dy else -dy
        val notches = (carry / pixelsPerNotch).toInt()
        carry -= notches * pixelsPerNotch
        return notches
    }

    fun reset() {
        carry = 0f
    }

    companion object {
        private const val NOTCH_DP = 14f

        fun forSpeed(density: Float, speed: Float, natural: Boolean) =
            ScrollNotches(NOTCH_DP * density / speed, natural)
    }
}

// Dokunmatik yüzey (bilgisayar ve televizyon için): tek parmak imleci gezdirir, iki parmak kaydırır. Parmak
// kaymadan kısa dokunma tıklamadır (kaç parmakla dokunulduğu bildirilir), tek parmakla basılı tutup bırakmak uzun
// basmadır. Hareketler piksel olarak bildirilir; hız ve yön çevirisi çağıranın işi. Android'e bağlı değildir:
// zaman ve parmakların ortalama konumu dışarıdan gelir.
class TouchpadGestures(density: Float, private val output: Output) {

    interface Output {
        fun onMove(dx: Float, dy: Float)
        fun onScroll(dx: Float, dy: Float)
        fun onTap(fingers: Int)
        fun onLongPress() = Unit
    }

    var tapToClick = true

    private val tapSlop = TAP_SLOP_DP * density
    private var startX = 0f
    private var startY = 0f
    private var lastX = 0f
    private var lastY = 0f
    private var downTime = 0L
    private var moved = false
    private var maxPointers = 0

    fun down(time: Long, x: Float, y: Float) {
        startX = x
        startY = y
        lastX = x
        lastY = y
        downTime = time
        moved = false
        maxPointers = 1
    }

    // Yeni parmak: x, y bütün parmakların ortalaması.
    fun pointerDown(count: Int, x: Float, y: Float) {
        maxPointers = maxOf(maxPointers, count)
        startX = x
        startY = y
        lastX = x
        lastY = y
    }

    // Kalkan parmak ortalamadan çıkar: x, y kalanların ortalaması. Hesaba katılmazsa sayfa sıçrar.
    fun pointerUp(x: Float, y: Float) {
        lastX = x
        lastY = y
    }

    // count: ekrandaki parmak sayısı, x, y: ortalamaları.
    fun move(count: Int, x: Float, y: Float) {
        if (abs(x - startX) + abs(y - startY) > tapSlop) moved = true
        if (maxPointers >= 2) {
            // İki parmak kalktıktan sonra kalan parmak imleci oynatmaz: yoksa imleç son anda kayar.
            if (count < 2) return
            output.onScroll(x - lastX, y - lastY)
        } else {
            output.onMove(x - lastX, y - lastY)
        }
        lastX = x
        lastY = y
    }

    fun up(time: Long) {
        if (moved) return
        val held = time - downTime
        when {
            tapToClick && held < TAP_MS -> output.onTap(if (maxPointers >= 2) 2 else 1)
            maxPointers == 1 && held >= LONG_PRESS_MS -> output.onLongPress()
        }
    }

    companion object {
        const val TAP_SLOP_DP = 8f
        const val TAP_MS = 250L
        const val LONG_PRESS_MS = 450L
    }
}

// Ekranı gör dokunuşlarını hareketlere çevirir. Android'e bağlı değildir: zaman dışarıdan gelir, zamanlayıcıyı
// çağıran kurar (deadline). Böylece kararlar telefon olmadan da denenebilir.
//
// Tek parmak: dokunma, çift dokunma, sürme, basılı tutup bırakma (sağ tık), basılı tutup sürükleme.
// İki parmak: dokunma (sağ tık), sıkıştırma, paralel kaydırma. Karar bir kez verilir, parmaklar kalkana kadar değişmez.
class ScreenGestures(density: Float, private val output: Output) {

    interface Output {
        fun onTap(x: Float, y: Float)
        fun onDoubleTap(x: Float, y: Float)
        fun onMove(x: Float, y: Float, dx: Float, dy: Float)
        fun onHold(x: Float, y: Float)
        fun onRightClick(x: Float, y: Float)
        fun onDragStart(x: Float, y: Float)
        fun onDragMove(x: Float, y: Float, dx: Float, dy: Float)
        fun onDragEnd()
        fun onScrollStart(x: Float, y: Float)
        fun onScroll(dy: Float)
        fun onPinch(factor: Float, x: Float, y: Float, dx: Float, dy: Float)
    }

    private enum class State { IDLE, PRESSED, MOVING, HELD, DRAGGING, TWO_FINGERS, PINCHING, SCROLLING, FINISHED }

    // Açıkken tek dokunma, çift dokunma olup olmadığı anlaşılana kadar bekletilir. Kapalıyken hemen gönderilir ve
    // ikinci dokunma ilkinin yerine düşer: parmak biraz kaysa da Windows bunu çift tık sayar.
    var waitForDoubleTap = true

    private val tapSlop = TAP_SLOP_DP * density
    private val twoFingerSlop = TWO_FINGER_SLOP_DP * density
    private val doubleTapSlop = DOUBLE_TAP_SLOP_DP * density
    private val points = HashMap<Int, FloatArray>()

    private var state = State.IDLE
    private var firstId = 0
    private var downX = 0f
    private var downY = 0f
    private var lastX = 0f
    private var lastY = 0f
    private var holdAt = 0L

    private var tapKnown = false
    private var tapWaiting = false
    private var tapX = 0f
    private var tapY = 0f
    private var tapAt = 0L
    private var secondTap = false

    private var secondId = 0
    private var twoStartAt = 0L
    private var twoTapPossible = false
    private val startA = FloatArray(2)
    private val startB = FloatArray(2)
    private var startDistance = 0f
    private var lastDistance = 0f
    private var lastCenterX = 0f
    private var lastCenterY = 0f

    // Çağıranın timer'ı çağırması gereken an. Yoksa null.
    val deadline: Long?
        get() = when {
            state == State.PRESSED -> holdAt
            state == State.IDLE && tapWaiting -> tapAt + DOUBLE_TAP_MS
            else -> null
        }

    fun down(time: Long, id: Int, x: Float, y: Float) {
        points.clear()
        points[id] = floatArrayOf(x, y)
        firstId = id
        downX = x
        downY = y
        lastX = x
        lastY = y
        holdAt = time + HOLD_MS
        state = State.PRESSED
        secondTap = tapKnown && time - tapAt <= DOUBLE_TAP_MS && hypot(x - tapX, y - tapY) <= doubleTapSlop
        if (!secondTap) settleTap()
    }

    fun pointerDown(time: Long, id: Int, x: Float, y: Float) {
        points[id] = floatArrayOf(x, y)
        if (state != State.PRESSED && state != State.MOVING && state != State.HELD) return
        settleTap()
        twoTapPossible = state == State.PRESSED
        twoStartAt = time
        secondId = id
        val a = points[firstId] ?: return
        a.copyInto(startA)
        points.getValue(id).copyInto(startB)
        startDistance = distance(a, startB)
        lastDistance = startDistance
        lastCenterX = (a[0] + x) / 2
        lastCenterY = (a[1] + y) / 2
        state = State.TWO_FINGERS
    }

    // Parmakların konumu tek tek verilir, ardından moved() çağrılır.
    fun update(id: Int, x: Float, y: Float) {
        points[id]?.let {
            it[0] = x
            it[1] = y
        }
    }

    fun moved() {
        when (state) {
            State.PRESSED -> movedPressed()
            State.MOVING -> emitOneFinger { x, y, dx, dy -> output.onMove(x, y, dx, dy) }
            State.HELD -> movedHeld()
            State.DRAGGING -> emitOneFinger { x, y, dx, dy -> output.onDragMove(x, y, dx, dy) }
            State.TWO_FINGERS -> decideTwoFingers()
            State.PINCHING, State.SCROLLING -> emitTwoFingers()
            State.IDLE, State.FINISHED -> Unit
        }
    }

    fun pointerUp(time: Long, id: Int) {
        when (state) {
            State.DRAGGING -> if (id == firstId) {
                output.onDragEnd()
                state = State.FINISHED
            }
            State.TWO_FINGERS -> if (id == firstId || id == secondId) {
                if (twoTapPossible && time - twoStartAt <= TWO_FINGER_TAP_MS) {
                    val (x, y) = center()
                    output.onRightClick(x, y)
                }
                state = State.FINISHED
            }
            State.PINCHING, State.SCROLLING -> if (id == firstId || id == secondId) state = State.FINISHED
            else -> Unit
        }
        points.remove(id)
    }

    fun up(time: Long, x: Float, y: Float) {
        when (state) {
            State.PRESSED -> if (time >= holdAt) {
                settleTap()
                output.onRightClick(downX, downY)
            } else {
                finishTap(time, x, y)
            }
            State.HELD -> output.onRightClick(downX, downY)
            State.DRAGGING -> output.onDragEnd()
            else -> Unit
        }
        state = State.IDLE
        points.clear()
    }

    // Dokunma sistem tarafından kesildi: tık üretilmez, basılı düğme bırakılır.
    fun cancel() {
        if (state == State.DRAGGING) output.onDragEnd()
        state = State.IDLE
        points.clear()
        tapKnown = false
        tapWaiting = false
    }

    fun timer(now: Long) {
        when {
            state == State.IDLE && tapWaiting && now >= tapAt + DOUBLE_TAP_MS -> settleTap()
            state == State.PRESSED && now >= holdAt -> {
                settleTap()
                state = State.HELD
                output.onHold(downX, downY)
            }
        }
    }

    private fun movedPressed() {
        val point = points[firstId] ?: return
        if (hypot(point[0] - downX, point[1] - downY) <= tapSlop) return
        settleTap()
        state = State.MOVING
        lastX = point[0]
        lastY = point[1]
    }

    private fun movedHeld() {
        val point = points[firstId] ?: return
        if (hypot(point[0] - downX, point[1] - downY) <= tapSlop) return
        state = State.DRAGGING
        output.onDragStart(downX, downY)
        output.onDragMove(point[0], point[1], point[0] - downX, point[1] - downY)
        lastX = point[0]
        lastY = point[1]
    }

    private inline fun emitOneFinger(emit: (Float, Float, Float, Float) -> Unit) {
        val point = points[firstId] ?: return
        val dx = point[0] - lastX
        val dy = point[1] - lastY
        if (dx == 0f && dy == 0f) return
        emit(point[0], point[1], dx, dy)
        lastX = point[0]
        lastY = point[1]
    }

    private fun decideTwoFingers() {
        val a = points[firstId] ?: return
        val b = points[secondId] ?: return
        val spread = abs(distance(a, b) - startDistance)
        val choice = classifyTwoFingers(
            a[0] - startA[0], a[1] - startA[1],
            b[0] - startB[0], b[1] - startB[1],
            spread, twoFingerSlop,
        )
        if (choice == TwoFingerMove.UNDECIDED) return

        // Karar anından sonrası sayılır, böylece görüntü ya da sayfa birden sıçramaz.
        lastDistance = distance(a, b)
        val (x, y) = center()
        lastCenterX = x
        lastCenterY = y
        if (choice == TwoFingerMove.PINCH) {
            state = State.PINCHING
        } else {
            state = State.SCROLLING
            output.onScrollStart(x, y)
        }
    }

    private fun emitTwoFingers() {
        val a = points[firstId] ?: return
        val b = points[secondId] ?: return
        val (x, y) = center()
        if (state == State.SCROLLING) {
            val dy = y - lastCenterY
            if (dy != 0f) output.onScroll(dy)
        } else {
            val now = distance(a, b)
            val factor = if (lastDistance > 0f && now > 0f) now / lastDistance else 1f
            output.onPinch(factor, x, y, x - lastCenterX, y - lastCenterY)
            lastDistance = now
        }
        lastCenterX = x
        lastCenterY = y
    }

    private fun finishTap(time: Long, x: Float, y: Float) {
        if (secondTap) {
            // İkinci dokunma: çift dokunma ilkinin yerinde sayılır.
            if (tapWaiting) output.onDoubleTap(tapX, tapY) else output.onTap(tapX, tapY)
            tapKnown = false
            tapWaiting = false
            return
        }
        tapKnown = true
        tapX = x
        tapY = y
        tapAt = time
        if (waitForDoubleTap) tapWaiting = true else output.onTap(x, y)
    }

    // Bekleyen dokunma artık çift dokunma olamaz, tek dokunma olarak gönderilir.
    private fun settleTap() {
        if (tapWaiting) {
            tapWaiting = false
            output.onTap(tapX, tapY)
        }
        tapKnown = false
    }

    private fun center(): Pair<Float, Float> {
        val a = points[firstId]
        val b = points[secondId]
        if (a == null || b == null) return Pair(lastCenterX, lastCenterY)
        return Pair((a[0] + b[0]) / 2, (a[1] + b[1]) / 2)
    }

    private fun distance(a: FloatArray, b: FloatArray) = hypot(a[0] - b[0], a[1] - b[1])

    companion object {
        const val HOLD_MS = 450L
        const val DOUBLE_TAP_MS = 250L
        const val TWO_FINGER_TAP_MS = 300L
        const val TAP_SLOP_DP = 10f
        const val TWO_FINGER_SLOP_DP = 8f
        const val DOUBLE_TAP_SLOP_DP = 40f
    }
}
