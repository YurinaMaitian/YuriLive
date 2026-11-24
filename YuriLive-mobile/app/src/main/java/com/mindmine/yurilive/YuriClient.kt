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

    fun connect(key: String, name: String) {
        lastKey = key; lastName = name
        stopped = false
        teardown()
        val url = "wss://live.mindmine.site/ws?key=${enc(key)}&name=${enc(name)}"
        ws = http.newWebSocket(Request.Builder().url(url).build(), object : WebSocketListener() {
            override fun onOpen(webSocket: WebSocket, response: okhttp3.Response) {
                lastMsgAt = System.currentTimeMillis()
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

    private fun reconnectLater() {
        if (stopped) return
        scope.launch {
            delay(2000)
            if (!stopped) connect(lastKey, lastName)
        }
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
            "pong" -> YuriEvent.Pong(m.optLong("cts"), (m.optDouble("sts") * 1000).toLong())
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