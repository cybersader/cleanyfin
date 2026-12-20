package com.cleanyfin.tvcompanion

import android.graphics.Bitmap
import android.graphics.Color
import java.nio.charset.StandardCharsets
import kotlin.math.abs
import kotlin.math.max

/**
 * Pure-Kotlin, zero-dependency ISO/IEC 18004 QR code encoder (byte mode, versions 1..6,
 * ECC level M then L) ported from Cleanyfin's verified configPage QR encoder.
 *
 * Versions 1..6 cover up to 134 UTF-8 bytes (more than enough for LAN/HTTPS `<server>/cleanyfin`
 * URLs while keeping modules large and scannable from 10+ feet on a TV screen).
 */
object QrEncoder {
    data class Matrix(val version: Int, val level: Char, val size: Int, val modules: BooleanArray) {
        fun isDark(row: Int, col: Int): Boolean = modules[row * size + col]
    }

    private data class BlockSpec(val dataPerBlock: Int, val blocks: Int, val ecPerBlock: Int)
    private data class Spec(val version: Int, val level: Char, val block: BlockSpec)

    // Per version 1..6: (data codewords per block, number of blocks, EC codewords per block).
    private val tableM = arrayOf(
        BlockSpec(16, 1, 10),
        BlockSpec(28, 1, 16),
        BlockSpec(44, 1, 26),
        BlockSpec(32, 2, 18),
        BlockSpec(43, 2, 24),
        BlockSpec(27, 4, 16),
    )
    private val tableL = arrayOf(
        BlockSpec(19, 1, 7),
        BlockSpec(34, 1, 10),
        BlockSpec(55, 1, 15),
        BlockSpec(80, 1, 20),
        BlockSpec(108, 1, 26),
        BlockSpec(68, 2, 18),
    )

    private val exp = IntArray(512)
    private val log = IntArray(256)

    init {
        var x = 1
        for (i in 0 until 255) {
            exp[i] = x
            log[x] = i
            x = x shl 1
            if ((x and 256) != 0) x = x xor 0x11d
        }
        for (i in 255 until 512) {
            exp[i] = exp[i - 255]
        }
    }

    private fun gmul(a: Int, b: Int): Int = if (a != 0 && b != 0) exp[log[a] + log[b]] else 0

    private fun ecc(data: IntArray, n: Int): IntArray {
        var gen = intArrayOf(1)
        for (i in 0 until n) {
            val next = IntArray(gen.size + 1)
            for (j in next.indices) {
                val a = if (j < gen.size) gen[j] else 0
                val b = if (j > 0) gmul(gen[j - 1], exp[i]) else 0
                next[j] = a xor b
            }
            gen = next
        }
        val rem = IntArray(n)
        for (byteVal in data) {
            val f = byteVal xor rem[0]
            for (j in 0 until n - 1) rem[j] = rem[j + 1]
            rem[n - 1] = 0
            for (j in 0 until n) {
                rem[j] = rem[j] xor gmul(gen[j + 1], f)
            }
        }
        return rem
    }

    private fun pickSpec(byteLen: Int): Spec? {
        if (byteLen <= 0) return null
        for ((level, table) in listOf('M' to tableM, 'L' to tableL)) {
            for (v in 1..6) {
                val b = table[v - 1]
                // 4-bit mode + 8-bit count (versions 1..9) + data bytes must fit data capacity.
                if (4 + 8 + 8 * byteLen <= 8 * b.dataPerBlock * b.blocks) {
                    return Spec(v, level, b)
                }
            }
        }
        return null
    }

    private fun buildCodewords(bytes: ByteArray, spec: Spec): IntArray {
        val capacity = spec.block.dataPerBlock * spec.block.blocks
        val bits = ArrayList<Int>(capacity * 8)
        fun put(value: Int, count: Int) {
            for (k in count - 1 downTo 0) {
                bits.add((value ushr k) and 1)
            }
        }
        put(4, 4) // Byte mode indicator
        put(bytes.size, 8)
        for (b in bytes) put(b.toInt() and 0xFF, 8)
        put(0, minOf(4, capacity * 8 - bits.size))
        while (bits.size % 8 != 0) bits.add(0)

        val data = IntArray(capacity)
        var dataIdx = 0
        var bitIdx = 0
        while (bitIdx < bits.size) {
            var v = 0
            for (k in 0 until 8) v = (v shl 1) or bits[bitIdx + k]
            data[dataIdx++] = v
            bitIdx += 8
        }
        var padIdx = 0
        while (dataIdx < capacity) {
            data[dataIdx++] = if (padIdx % 2 == 0) 0xEC else 0x11
            padIdx++
        }

        val blocks = Array(spec.block.blocks) { i ->
            data.copyOfRange(i * spec.block.dataPerBlock, (i + 1) * spec.block.dataPerBlock)
        }
        val ecs = Array(spec.block.blocks) { i -> ecc(blocks[i], spec.block.ecPerBlock) }

        val out = IntArray(capacity + spec.block.blocks * spec.block.ecPerBlock)
        var outIdx = 0
        for (i in 0 until spec.block.dataPerBlock) {
            for (j in 0 until spec.block.blocks) out[outIdx++] = blocks[j][i]
        }
        for (i in 0 until spec.block.ecPerBlock) {
            for (j in 0 until spec.block.blocks) out[outIdx++] = ecs[j][i]
        }
        return out
    }

    private fun maskMatches(mask: Int, r: Int, c: Int): Boolean = when (mask) {
        0 -> (r + c) % 2 == 0
        1 -> r % 2 == 0
        2 -> c % 3 == 0
        3 -> (r + c) % 3 == 0
        4 -> ((r / 2) + (c / 3)) % 2 == 0
        5 -> (r * c) % 2 + (r * c) % 3 == 0
        6 -> ((r * c) % 2 + (r * c) % 3) % 2 == 0
        else -> ((r + c) % 2 + (r * c) % 3) % 2 == 0
    }

    private fun buildGrid(spec: Spec, words: IntArray, mask: Int): BooleanArray {
        val size = 17 + 4 * spec.version
        val m = BooleanArray(size * size)
        val fn = BooleanArray(size * size)

        fun set(row: Int, col: Int, dark: Boolean) {
            m[row * size + col] = dark
            fn[row * size + col] = true
        }

        fun finder(row: Int, col: Int) {
            for (dr in -1..7) {
                for (dc in -1..7) {
                    val y = row + dr
                    val x = col + dc
                    if (y < 0 || x < 0 || y >= size || x >= size) continue
                    val ring = max(abs(dr - 3), abs(dc - 3))
                    set(y, x, ring != 2 && ring != 4)
                }
            }
        }

        finder(0, 0)
        finder(0, size - 7)
        finder(size - 7, 0)

        for (i in 8 until size - 8) {
            set(6, i, i % 2 == 0)
            set(i, 6, i % 2 == 0)
        }

        if (spec.version > 1) {
            val p = 4 * spec.version + 10
            for (dr in -2..2) {
                for (dc in -2..2) {
                    set(p + dr, p + dc, max(abs(dr), abs(dc)) != 1)
                }
            }
        }

        for (i in 0 until 9) {
            fn[8 * size + i] = true
            fn[i * size + 8] = true
        }
        for (i in 0 until 8) {
            fn[8 * size + (size - 1 - i)] = true
            fn[(size - 1 - i) * size + 8] = true
        }
        set(size - 8, 8, true)

        var bit = 0
        val totalBits = words.size * 8
        var up = true
        var right = size - 1
        while (right >= 1) {
            if (right == 6) right = 5
            for (k in 0 until size) {
                val row = if (up) size - 1 - k else k
                for (j in 0..1) {
                    val col = right - j
                    if (fn[row * size + col]) continue
                    var dark = if (bit < totalBits) ((words[bit ushr 3] ushr (7 - (bit and 7))) and 1) == 1 else false
                    bit++
                    if (maskMatches(mask, row, col)) dark = !dark
                    m[row * size + col] = dark
                }
            }
            up = !up
            right -= 2
        }

        val eclBits = if (spec.level == 'L') 1 else 0
        val fmt = (eclBits shl 3) or mask
        var rem = fmt
        for (i in 0 until 10) {
            rem = (rem shl 1) xor ((rem ushr 9) * 0x537)
        }
        val f = ((fmt shl 10) or rem) xor 0x5412
        fun fb(n: Int): Boolean = ((f ushr n) and 1) == 1

        for (i in 0..5) m[i * size + 8] = fb(i)
        m[7 * size + 8] = fb(6)
        m[8 * size + 8] = fb(7)
        m[8 * size + 7] = fb(8)
        for (i in 9 until 15) m[8 * size + (14 - i)] = fb(i)
        for (i in 0 until 8) m[8 * size + (size - 1 - i)] = fb(i)
        for (i in 8 until 15) m[(size - 15 + i) * size + 8] = fb(i)
        m[(size - 8) * size + 8] = true

        return m
    }

    private fun penalty(m: BooleanArray, size: Int): Int {
        var score = 0
        val line = BooleanArray(size)
        fun scoreLines(horizontal: Boolean) {
            for (a in 0 until size) {
                for (b in 0 until size) {
                    line[b] = if (horizontal) m[a * size + b] else m[b * size + a]
                }
                var run = 1
                for (b in 1..size) {
                    if (b < size && line[b] == line[b - 1]) {
                        run++
                        continue
                    }
                    if (run >= 5) score += run - 2
                    run = 1
                }
                for (b in 0..(size - 7)) {
                    if (line[b] && !line[b + 1] && line[b + 2] && line[b + 3] && line[b + 4] && !line[b + 5] && line[b + 6]) {
                        var before = true
                        var after = true
                        for (i in 1..4) {
                            if (b - i >= 0 && line[b - i]) before = false
                            if (b + 6 + i < size && line[b + 6 + i]) after = false
                        }
                        if (before || after) score += 40
                    }
                }
            }
        }
        scoreLines(true)
        scoreLines(false)

        var dark = 0
        for (r in 0 until size) {
            for (c in 0 until size) {
                val cur = m[r * size + c]
                if (cur) dark++
                if (r + 1 < size && c + 1 < size &&
                    cur == m[(r + 1) * size + c] &&
                    cur == m[r * size + (c + 1)] &&
                    cur == m[(r + 1) * size + (c + 1)]
                ) {
                    score += 3
                }
            }
        }
        val total = size * size
        score += (abs(dark * 20 - total * 10) / total) * 10
        return score
    }

    /** Encodes UTF-8 text into a QR module matrix, or null if empty or longer than version 6 L capacity. */
    fun encode(text: String): Matrix? {
        if (text.isEmpty()) return null
        val bytes = text.toByteArray(StandardCharsets.UTF_8)
        val spec = pickSpec(bytes.size) ?: return null
        val words = buildCodewords(bytes, spec)
        val size = 17 + 4 * spec.version
        var bestScore = Int.MAX_VALUE
        var bestGrid: BooleanArray? = null
        for (mask in 0 until 8) {
            val grid = buildGrid(spec, words, mask)
            val s = penalty(grid, size)
            if (s < bestScore) {
                bestScore = s
                bestGrid = grid
            }
        }
        return Matrix(spec.version, spec.level, size, bestGrid!!)
    }

    /** Renders a crisp dark-on-white QR Bitmap with a 4-module quiet zone for 10-foot TV scanning. */
    fun renderBitmap(text: String, targetSizePx: Int = 360, quietModules: Int = 4): Bitmap? {
        val qr = encode(text) ?: return null
        val totalModules = qr.size + quietModules * 2
        val scale = max(1, targetSizePx / totalModules)
        val px = totalModules * scale
        val pixels = IntArray(px * px) { Color.WHITE }
        for (r in 0 until qr.size) {
            for (c in 0 until qr.size) {
                if (!qr.isDark(r, c)) continue
                val y0 = (r + quietModules) * scale
                val x0 = (c + quietModules) * scale
                for (dy in 0 until scale) {
                    val rowOff = (y0 + dy) * px + x0
                    for (dx in 0 until scale) {
                        pixels[rowOff + dx] = Color.BLACK
                    }
                }
            }
        }
        return Bitmap.createBitmap(pixels, px, px, Bitmap.Config.ARGB_8888)
    }
}
