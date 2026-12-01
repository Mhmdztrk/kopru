package com.muhammed.kopru

import org.junit.Assert.assertEquals
import org.junit.Test

class TouchpadGesturesTest {

    private class Recorder : TouchpadGestures.Output {
        val events = mutableListOf<String>()
        var moveX = 0f
        var moveY = 0f
        var scrollY = 0f

        override fun onMove(dx: Float, dy: Float) {
            moveX += dx
            moveY += dy
        }

        override fun onScroll(dx: Float, dy: Float) {
            scrollY += dy
        }

        override fun onTap(fingers: Int) {
            events += "tap$fingers"
        }

        override fun onLongPress() {
            events += "long"
        }
    }

    private val output = Recorder()
    private val gestures = TouchpadGestures(1f, output)

    @Test
    fun shortTapClicks() {
        gestures.down(0, 10f, 10f)
        gestures.up(100)
        assertEquals(listOf("tap1"), output.events)
    }

    @Test
    fun movingMovesCursorWithoutClick() {
        gestures.down(0, 10f, 10f)
        gestures.move(1, 30f, 15f)
        gestures.move(1, 50f, 20f)
        gestures.up(100)
        assertEquals(40f, output.moveX)
        assertEquals(10f, output.moveY)
        assertEquals(emptyList<String>(), output.events)
    }

    @Test
    fun holdingWithoutMovingIsLongPress() {
        gestures.down(0, 10f, 10f)
        gestures.up(600)
        assertEquals(listOf("long"), output.events)
    }

    @Test
    fun twoFingerTapIsReportedAsTwoFingers() {
        gestures.down(0, 10f, 10f)
        gestures.pointerDown(2, 20f, 10f)
        gestures.pointerUp(10f, 10f)
        gestures.up(150)
        assertEquals(listOf("tap2"), output.events)
    }

    @Test
    fun twoFingersScrollAndRemainingFingerDoesNotMoveCursor() {
        gestures.down(0, 10f, 10f)
        gestures.pointerDown(2, 20f, 10f)
        gestures.move(2, 20f, 40f)
        gestures.pointerUp(10f, 40f)
        gestures.move(1, 10f, 80f)
        gestures.up(400)
        assertEquals(30f, output.scrollY)
        assertEquals(0f, output.moveY)
        assertEquals(emptyList<String>(), output.events)
    }

    @Test
    fun noTapWhenTapToClickIsOff() {
        gestures.tapToClick = false
        gestures.down(0, 10f, 10f)
        gestures.up(100)
        assertEquals(emptyList<String>(), output.events)
    }
}
