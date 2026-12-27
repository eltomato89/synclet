package tech.jensk.synclet.ui.preview

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class PdfPageTest {
    @Test fun anOrdinaryPageFillsTheWidth() {
        assertEquals(1440 to 2037, pdfBitmapSize(595, 842, 1440))
        assertEquals(595f / 842f, pdfPageRatio(595, 842))
    }

    /** A web page printed to one long page: a bitmap above 100 MB cannot be drawn and ends the app. */
    @Test fun aVeryLongPageIsRenderedSmaller() {
        val (width, height) = pdfBitmapSize(600, 14_400, 1440)
        assertTrue(width.toLong() * height * 4 <= 64L shl 20)
        assertEquals(24.0, height.toDouble() / width, 0.1)
        assertTrue(pdfBitmapSize(1, 14_400, 1440).let { (w, h) -> w >= 1 && w.toLong() * h * 4 <= 64L shl 20 })
    }

    @Test fun aPageWithoutASizeHasAUsableRatio() {
        for ((width, height) in listOf(0 to 0, 0 to 800, 600 to 0)) {
            assertEquals(0.707f, pdfPageRatio(width, height))
            assertTrue(pdfBitmapSize(width, height, 1440).let { (w, h) -> w > 0 && h > 0 })
        }
        assertTrue(pdfPageRatio(1, 14_400) >= 0.02f)
    }
}
