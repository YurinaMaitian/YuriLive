package com.mindmine.yurilive

import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import org.json.JSONObject
import java.net.URLEncoder
import kotlin.random.Random

// ================= 数据模型 =================

data class PlayerState(
    val v: String, val playing: Boolean, val pos: Double,
    val srvTs: Long, val next: String
)

data class HelloInfo(
    val role: String, val name: String, val active: Boolean,
    val hostOnline: Boolean, val state: PlayerState?, val queue: List<String>
)

sealed interface YuriEvent {
    data class Hello(val info: HelloInfo) : YuriEvent
    data class State(val s: PlayerState) : YuriEvent
    data class Queue(val items: List<String>) : YuriEvent
    data class Count(val n: Int) : YuriEvent
    data class HostActive(val device: String) : YuriEvent
    data class HostInactive(val by: String) : YuriEvent
    object HostGone : YuriEvent
    data class Pong(val cts: Long, val sts: Long) : YuriEvent
}

// ================= WS 信令层 =================
/** 协议与 server.py 对齐: hello/state/queue/ping/pong/count/hb/host_active/host_inactive/host_gone */
class YuriClient(
    private val onEvent: (YuriEvent) -> Unit,
    private val onConnection: (Boolean) -> Unit,
) {
    private val http = OkHttpClient.Builder().build()
    private var ws: WebSocket? = null
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private var heartbeatJob: Job? = null
    @Volatile private var lastMsgAt = 0L
    @Volatile private var stopped = false
    private var lastKey = ""
    private var lastName = ""
    // ★ 时钟校准(Snapcast 穷人版): 最近 N 次偏移采样取中位数, RTT 离群弃样,
    //   单次校准移动钳制 ±100ms——为将来 TOL_S 收紧铺路, 校准跳变不会误导修正
    @Volatile private var offsetInternal = 0L
    private val offsetSamples = ArrayDeque<Long>()
    private val rttSamples = ArrayDeque<Long>()
    private var failCount = 0
    val clockOffset: Long get() = offsetInternal

    fun connect(key: String, name: String) {
        lastKey = key; lastName = name
        stopped = false
        teardown()
        val url = "wss://live.mindmine.site/ws?key=${enc(key)}&name=${enc(name)}"
        ws = http.newWebSocket(Request.Builder().url(url).build(), object : WebSocketListener() {
            override fun onOpen(webSocket: WebSocket, response: okhttp3.Response) {
                lastMsgAt = System.currentTimeMillis()
                failCount = 0   // 连接成功, 退避复位
                onConnection(true)
                startHeartbeat()
            }
            override fun onMessage(webSocket: WebSocket, text: String) {
                lastMsgAt = System.currentTimeMillis()
                parse(text)?.let(onEvent)
            }
            override fun onFailure(webSocket: WebSocket, t: Throwable, response: okhttp3.Response?) {
                onConnection(false)
                reconnectLater()
            }
            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                onConnection(false)
                if (!stopped) reconnectLater()
            }
        })
    }

    fun send(obj: JSONObject) {
        ws?.send(obj.toString())
    }

    fun close() {
        stopped = true
        teardown()
    }

    /** 息屏/后台回来调用: 连接已死(>40s 无消息)则主动 close 触发重连循环。
     *  ★ lastMsgAt==0 表示"从未连接过"(冷启动), 此时绝不许踢——否则 app 一启动就掐死新连接,
     *    重连 hello 被连环踢丢, 播放列表等 hello 数据将长时间为空 */
    fun kickIfStale() {
        if (lastMsgAt > 0 && System.currentTimeMillis() - lastMsgAt > 40_000) {
            scope.launch { ws?.close(1000, "kick stale") }
        }
    }

    private fun teardown() {
        heartbeatJob?.cancel()
        ws?.close(1000, null)
        ws = null
    }

    /** 15s 应用层心跳 + 35s 假死看门狗(收不到任何消息主动断开触发重连) */
    private fun startHeartbeat() {
        heartbeatJob?.cancel()
        heartbeatJob = scope.launch {
            while (true) {
                delay(15000)
                send(JSONObject().put("t", "ping").put("cts", System.currentTimeMillis()))
                if (System.currentTimeMillis() - lastMsgAt > 35000) {
                    ws?.close(1000, "watchdog")
                    return@launch
                }
            }
        }
    }

    /** 指数退避+抖动: 2s→4s→8s→16s→30s 封顶, 抖动 0~1s 防全体 client 齐刷刷重试打爆小 VPS */
    private fun reconnectLater() {
        if (stopped) return
        scope.launch {
            failCount++
            val base = minOf(2000L shl minOf(failCount, 4), 30_000)
            delay(base + Random.nextLong(0, 1000))
            if (!stopped) connect(lastKey, lastName)
        }
    }

    /** 偏移采样: RTT 超 1.5×中位+50ms 弃样; 中位数为目标, 单次移动钳 ±100ms */
    private fun calibrateOffset(offset: Long, rtt: Long?) {
        rtt?.let {
            rttSamples.addLast(it)
            if (rttSamples.size > 20) rttSamples.removeFirst()
            val med = rttSamples.sorted()[rttSamples.size / 2]
            if (it > med * 3 / 2 + 50) return
        }
        offsetSamples.addLast(offset)
        if (offsetSamples.size > 10) offsetSamples.removeFirst()
        val s = offsetSamples.sorted()
        val target = if (s.size % 2 == 1) s[s.size / 2]
        else (s[s.size / 2 - 1] + s[s.size / 2]) / 2
        offsetInternal += (target - offsetInternal).coerceIn(-100, 100)
    }

    private fun parse(text: String): YuriEvent? = try {
        val m = JSONObject(text)
        when (m.optString("t")) {
            "hello" -> YuriEvent.Hello(HelloInfo(
                role = m.optString("role"),
                name = m.optString("name"),
                active = m.optBoolean("active"),
                hostOnline = m.optBoolean("host_online"),
                state = m.optJSONObject("state")?.let { parseState(it) },
                queue = m.optJSONArray("queue")?.let { a ->
                    (0 until a.length()).map { a.getString(it) }
                } ?: emptyList()
            ))
            "state" -> YuriEvent.State(parseState(m))
            "queue" -> YuriEvent.Queue(m.optJSONArray("items")?.let { a ->
                (0 until a.length()).map { a.getString(it) }
            } ?: emptyList())
            "count" -> YuriEvent.Count(m.optInt("n", 1))
            "host_active" -> YuriEvent.HostActive(m.optString("device"))
            "host_inactive" -> YuriEvent.HostInactive(m.optString("by"))
            "host_gone" -> YuriEvent.HostGone
            // 服务端 sts 是 time.time()(秒, float): 须转毫秒再与客户端 currentTimeMillis 同域,
            // 否则 clockOffset ≈ -1.73e12, expectedPos 天文负, 同步周期性回退
            "pong" -> {
                val cts = m.optLong("cts")
                val stsMs = (m.optDouble("sts") * 1000).toLong()
                calibrateOffset(stsMs - cts, System.currentTimeMillis() - cts)
                YuriEvent.Pong(cts, stsMs)
            }
            "hb" -> {
                // 服务端 25s 心跳带 sts: 白嫖时钟校准(RTT 未知, 只进中位数池)
                if (m.has("sts")) calibrateOffset((m.optDouble("sts") * 1000).toLong() - System.currentTimeMillis(), null)
                null
            }
            else -> null   // hb 等无需处理
        }
    } catch (e: Exception) {
        null
    }

    private fun parseState(m: JSONObject) = PlayerState(
        v = m.optString("v"),
        playing = m.optBoolean("playing"),
        pos = m.optDouble("pos"),
        srvTs = (m.optDouble("srv_ts") * 1000).toLong(),
        next = m.optString("next")
    )

    private fun enc(s: String) = URLEncoder.encode(s, "UTF-8")
}