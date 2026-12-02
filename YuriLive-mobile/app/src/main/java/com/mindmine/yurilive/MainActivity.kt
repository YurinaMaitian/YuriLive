package com.mindmine.yurilive

import android.content.ComponentName
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.provider.Settings
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.widget.Toast
import androidx.activity.ComponentActivity
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.compose.setContent
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.animation.core.FastOutSlowInEasing
import androidx.compose.animation.core.RepeatMode
import androidx.compose.animation.core.animateFloat
import androidx.compose.animation.core.infiniteRepeatable
import androidx.compose.animation.core.rememberInfiniteTransition
import androidx.compose.animation.core.tween
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.detectDragGesturesAfterLongPress
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.zIndex
import androidx.compose.ui.viewinterop.AndroidView
import androidx.core.content.ContextCompat
import androidx.lifecycle.lifecycleScope
import androidx.media3.common.MediaItem
import androidx.media3.common.MediaMetadata
import androidx.media3.common.Player
import androidx.media3.session.MediaController
import androidx.media3.session.SessionToken
import androidx.media3.ui.PlayerView
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import org.json.JSONObject
import java.net.HttpURLConnection
import java.net.URL
import java.net.URLEncoder
import kotlin.math.abs

const val API = "https://live.mindmine.site"
const val TOL_S = 8.0

data class VideoItem(val name: String, val path: String)

private val PinkScheme = lightColorScheme(
    primary = Color(0xFFEF4C7E),
    onPrimary = Color.White,
    primaryContainer = Color(0xFFFDEEF3),
    onPrimaryContainer = Color(0xFF4A1028),
    secondary = Color(0xFF8F887E),
    background = Color(0xFFF5F4F1),
    surface = Color.White,
)

fun fmtClock(s: Float): String {
    if (!s.isFinite() || s < 0) return "--:--"
    val i = s.toInt()
    return "%02d:%02d".format(i / 60, i % 60)
}

class MainActivity : ComponentActivity() {

    private lateinit var prefs: android.content.SharedPreferences
    private lateinit var yuri: YuriClient
    private var controller: MediaController? = null
    private var listenerAttached = false
    private val mainHandler = Handler(Looper.getMainLooper())

    // ================= 状态(单一可信源, UI 自动观察) =================
    private var videos by mutableStateOf<List<VideoItem>>(emptyList())
    private var queue by mutableStateOf<List<String>>(emptyList())
    private var count by mutableStateOf(1)
    private var following by mutableStateOf(false)
    private var roleHost by mutableStateOf(false)
    private var hostActive by mutableStateOf(false)
    private var hostOnline by mutableStateOf(false)
    private var hostAway by mutableStateOf(false)
    private var hostLeft by mutableStateOf(false)
    private var curPath by mutableStateOf("")
    private var curName by mutableStateOf("")
    private var hostPaused by mutableStateOf(false)
    private var localPaused by mutableStateOf(false)
    private var audioMode by mutableStateOf(true)
    private var sliderPos by mutableStateOf(0f)     // 秒
    private var duration by mutableStateOf(0f)      // 秒
    private var dragging by mutableStateOf(false)
    private var isPlaying by mutableStateOf(false)
    private var myName by mutableStateOf("观众")
    private var keyInput by mutableStateOf("")
    private var showKeyDialog by mutableStateOf(false)
    private var showPicker by mutableStateOf(false)
    private var pickFilter by mutableStateOf("")

    private var lastState: PlayerState? = null
    private var clockOffset = 0L
    private var sendThrottle = 0L
    private var pendingRecover = false
    private var graceJob: kotlinx.coroutines.Job? = null

    private var lastCheckPos = -1f
    private var stillCount = 0

    // 程序触发的播放控制标记: Player.Listener 据此区分"用户操作/程序行为"
    private var programmaticPause = false
    private var programmaticPlay = false
    private fun progPause() { if (isPlaying) { programmaticPause = true; controller?.pause() } }
    private fun progPlay()  { if (!isPlaying) { programmaticPlay = true; controller?.play() } }

    // ================= 生命周期 =================

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        prefs = getSharedPreferences("yl", MODE_PRIVATE)
        // ★ 前台服务先拉起: 息屏后进程不被冻结/杀死, WS 长连接与播放才能活着
        ContextCompat.startForegroundService(this, Intent(this, PlaybackService::class.java))
        // WS 回调在 OkHttp 后台线程, 全部投递回主线程再动 UI
        yuri = YuriClient(
            onEvent = { ev -> mainHandler.post { onEvent(ev) } },
            onConnection = { open -> mainHandler.post { following = open } }
        )
        audioMode = prefs.getBoolean("yl-audio", true)
        connect()
        loadVideos()
        bindPlayer()
        setContent { Screen() }
    }

    override fun onDestroy() {
        graceJob?.cancel()
        yuri.close()
        controller?.release()
        super.onDestroy()
    }

    /** 息屏/后台回来: 连接已死(>40s 无消息)则主动断开触发重连, hello 会带最新 state 自动追 */
    override fun onResume() {
        super.onResume()
        yuri.kickIfStale()
    }

    private fun bindPlayer() {
        val token = SessionToken(this, ComponentName(this, PlaybackService::class.java))
        val future = MediaController.Builder(this, token).buildAsync()
        future.addListener({
            controller = future.get().also { attachListener(it) }
            // 绑定完成是 sync 的触发器之一: 早于绑定的 hello/state 已存入 lastState, 这里重放
            syncToPlayer()
        }, ContextCompat.getMainExecutor(this))
    }

    private fun attachListener(p: Player) {
        if (listenerAttached) return
        listenerAttached = true
        p.addListener(object : Player.Listener {
            /** 双条目窗口内切歌(自动衔接/通知栏⏭/物理键): 不产生 STATE_ENDED,
             *  必须由这里续装 [新当前, 队列下一首] 并广播——否则通知栏⏭点一次就消失,
             *  且全场要等节流广播才知道换了歌 */
            override fun onMediaItemTransition(mediaItem: MediaItem?, reason: Int) {
                val id = mediaItem?.mediaId ?: return
                if (reason == Player.MEDIA_ITEM_TRANSITION_REASON_PLAYLIST_CHANGED) return
                if (!hostActive || id == curPath) return
                playHostPath(id, true)   // 续装窗口
                hostSendState()          // 物理切歌也是 host 意图, 立即广播
            }

            override fun onIsPlayingChanged(playing: Boolean) {
                isPlaying = playing
                if (playing) {
                    if (programmaticPlay) programmaticPlay = false
                    // 无程序标记的恢复 = 用户(APP内/通知栏)点的播放 → 继续跟随
                    else if (!hostActive) localPaused = false
                } else {
                    if (programmaticPause) programmaticPause = false
                    // ★ 无程序标记的暂停分两种:
                    //   playbackState==BUFFERING → 缓冲(典型: 切歌瞬间下一片未缓存)——不是用户意图,
                    //   绝不置 localPaused, 否则跟随被锁死, 5s 对账永不自动恢复;
                    //   其余 → 用户(APP内/通知栏)点的暂停 → 暂停跟随
                    //   (不这么归因的话, 5s 对账会把它当"系统静默暂停"重新拉起,
                    //    表现为"通知点暂停没反应")
                    else if (!hostActive && p.playbackState != Player.STATE_BUFFERING) localPaused = true
                }
                if (hostActive) hostSendState()          // 播放/暂停事件即广播
            }
            override fun onPlaybackStateChanged(state: Int) {
                when (state) {
                    Player.STATE_READY -> {
                        val d = p.duration
                        if (d > 0) duration = d / 1000f
                        sliderPos = p.currentPosition / 1000f
                    }
                    Player.STATE_ENDED -> onMediaEnded()
                }
            }
            override fun onPositionDiscontinuity(
                oldPos: Player.PositionInfo, newPos: Player.PositionInfo, reason: Int
            ) {
                if (hostActive) hostSendState()          // 拖动 seek 即广播
            }
        })
    }

    // ================= 连接与事件 =================

    private fun connect() {
        val key = prefs.getString("yl-key", "") ?: ""
        myName = if (key.isNotEmpty()) prefs.getString("yl-dev", "安卓端") ?: "安卓端"
        else "观众-" + (1000..9999).random()
        yuri.connect(key, myName)
    }

    private fun onEvent(ev: YuriEvent) {
        when (ev) {
            is YuriEvent.Hello -> {
                roleHost = ev.info.role == "host"
                hostActive = roleHost && ev.info.active
                hostOnline = ev.info.hostOnline
                myName = ev.info.name
                queue = ev.info.queue
                // 重连补偿: 若点歌时的 queue 消息曾落在 host 权限生效前的空档被服务端静默丢弃,
                // hello 会带回空队列——此时用本机队列补发一次(幂等, 服务端权威+广播)
                if (hostActive && queue.isEmpty() && curPath.isNotEmpty()) {
                    val local = buildQueueFrom(curPath)
                    if (local.isNotEmpty()) sendQueueNow(local)
                }
                hostAway = false; graceJob?.cancel()
                val st = ev.info.state
                if (hostActive) {
                    hostLeft = false
                    st?.let { takeOver(it) }
                } else if (st != null && st.v.isNotEmpty()) {
                    hostLeft = false
                    lastState = st
                    syncToPlayer()          // controller 未就绪时空跑, 绑定完成会重放
                }
            }
            is YuriEvent.State -> {
                if (pendingRecover) { pendingRecover = false; takeOver(ev.s) }
                else if (hostActive) applyHostEcho(ev.s)
                else {
                    if (ev.s.v.isEmpty()) return
                    lastState = ev.s
                    syncToPlayer()
                }
            }
            is YuriEvent.Queue -> queue = ev.items
            is YuriEvent.Count -> count = ev.n
            is YuriEvent.Pong -> clockOffset = yuri.clockOffset
            is YuriEvent.HostActive -> {
                hostOnline = true; hostAway = false; hostLeft = false; graceJob?.cancel()
                if (roleHost && !hostActive) { hostActive = true; pendingRecover = true }
            }
            is YuriEvent.HostInactive -> {
                if (roleHost && hostActive) {
                    hostActive = false
                    controller?.pause()
                    localPaused = false
                    toast("已在其他设备(${ev.by})上线, 转为观众")
                }
            }
            is YuriEvent.HostGone -> {
                hostOnline = false
                if (!hostActive) {
                    hostAway = true
                    graceJob?.cancel()
                    graceJob = lifecycleScope.launch {
                        delay(60000)
                        if (!hostOnline) {
                            hostAway = false; hostLeft = true
                            controller?.pause()
                        }
                    }
                }
            }
        }
    }

    // ================= 跟随状态机 =================

    private fun expectedPos(s: PlayerState): Double {
        if (!s.playing) return s.pos
        var exp = s.pos + ((System.currentTimeMillis() + clockOffset - s.srvTs).coerceAtLeast(0)) / 1000.0
        // 陈旧 state 防护: srv_ts 过旧时 exp 会超出片长, 封顶到接近结尾(对齐 web 端语义)
        if (duration > 0) exp = exp.coerceAtMost(duration.toDouble())
        return exp
    }

    /** 意图 → 播放器的唯一同步通道(根因修复: 事件与资源就绪顺序无关)。
     *  事件到达、controller 绑定完成、定时巡检都只是本函数的触发器;
     *  资源未就绪时意图保留在 lastState, 就绪后调用本函数即可重放。幂等。 */
    private fun syncToPlayer(forceReload: Boolean = false) {
        if (hostActive) return                       // host 走控制流(playHostPath)
        val p = controller ?: return                 // 资源未就绪: 等绑定完成的触发
        val s = lastState ?: return
        if (s.v.isEmpty()) return
        if (hostLeft || hostAway) {                  // 正常 state 同步 = 主持人活着(兜底清离屏)
            hostLeft = false; hostAway = false; hostOnline = true; graceJob?.cancel()
        }
        hostPaused = !s.playing
        // 播放窗口(当前列表里的 mediaId): 用于"已在队列中"判定
        val window = (0 until p.mediaItemCount).map { p.getMediaItemAt(it).mediaId }
        when {
            forceReload || !window.contains(s.v) -> {
                // 全新装载: 跳播/补载/模式切换。把 next 作为第二项入队,
                // client 落后时等物理播完自动衔接(不截尾巴), 也顺带实现无缝连播
                curPath = s.v
                curName = nameOf(s.v)
                val items = mutableListOf(buildItem(s.v))
                if (s.next.isNotEmpty() && s.next != s.v) items += buildItem(s.next)
                p.setMediaItems(items)
                p.prepare()
                p.playWhenReady = s.playing && !localPaused
                val exp = expectedPos(s)
                if (exp > 0.5) p.seekTo((exp * 1000).toLong())
            }
            p.currentMediaItem?.mediaId == s.v -> {   // 正在播它: 容差对齐 + 播放态对齐
                // UI 补正: 掉线期间播放器可能靠队列自动衔接播到了 s.v,
                // 而 curName 还停在旧曲(衔接不经过 curPath 更新)
                if (curPath != s.v) { curPath = s.v; curName = nameOf(s.v) }
                val exp = expectedPos(s)
                val cur = p.currentPosition / 1000.0
                if (abs(cur - exp) > TOL_S) p.seekTo((exp * 1000).toLong())
                if (s.playing && !isPlaying && !localPaused) progPlay()
                if (!s.playing && isPlaying) progPause()
            }
            // else: s.v 已在队列中排在当前项之后(如 client 落后, host 已切到 next)
            // → 什么都不做, 等 ExoPlayer 物理播完当前曲自动衔接, 不截断尾巴
        }
    }

    /** 媒体源前缀: 纯音频文件永远直通 /media/(无损零延迟); 仅视频文件的音频模式才走 /audio/(服务端预抽音轨) */
    private fun mediaPrefix(path: String): String
    {
        val audioFile = path.substringAfterLast('.', "").lowercase() in
                setOf("flac", "mp3", "wav", "m4a", "aac", "ogg", "opus")
        return when {
            audioFile -> "$API/media/"
            audioMode -> "$API/audio/"
            else -> "$API/media/"
        }
    }

    private fun buildItem(path: String): MediaItem {
        val enc = URLEncoder.encode(path, "UTF-8").replace("+", "%20")
        val prefix = mediaPrefix(path)
        return MediaItem.Builder().setUri(prefix + enc).setMediaId(path)
            .setMediaMetadata(MediaMetadata.Builder()
                .setTitle(nameOf(path)).setArtist("YuriLive").build())
            .build()
    }

    /** host 回声: 只接受与本地一致的回声, 过期快照拒绝并反推纠正 */
    private fun applyHostEcho(s: PlayerState) {
        if (s.v.isEmpty()) return
        val localBusy = curPath.isNotEmpty() && controller?.currentMediaItem != null
        if (localBusy && s.v != curPath) {
            // 过期回声(服务端还是旧曲): 不盲报——本机这次播放动作随后必然触发
            // onIsPlayingChanged, 由事件带真实状态上去纠正, 避免缓冲期误报 playing:false
        } else {
            curPath = s.v; curName = nameOf(s.v)
        }
    }

    /** 上线接管: 本机在播且快照不一致 = 过期状态, 不覆盖, 反推纠正 */
    private fun takeOver(s: PlayerState) {
        val p = controller ?: return
        val localBusy = curPath.isNotEmpty() && p.currentMediaItem != null
        if (localBusy && s.v != curPath) {
            // 过期快照: 不盲报——本机在播, 随后的 Player 事件会带真实状态纠正服务端
            return
        }
        lastState = s
        hostLeft = false
        playHostPath(s.v, s.playing)               // host 控制流: 装载
        p.seekTo((s.pos * 1000).toLong())          // 接管seek到快照位置
        // 广播交给 Playing/Paused 事件(真实出声/停声才报), 不在此提前盲报
    }

    // ================= host 行为 =================

    private fun hostSendState() {
        if (!hostActive || curPath.isEmpty()) return
        val p = controller ?: return
        yuri.send(JSONObject()
            .put("t", "state")
            .put("v", curPath)
            .put("playing", isPlaying)
            .put("pos", p.currentPosition / 1000.0))
    }

    private fun throttledSend() {
        val now = System.currentTimeMillis()
        if (now - sendThrottle < 3000) return
        sendThrottle = now
        hostSendState()
    }

    private fun onMediaEnded() {
        if (!hostActive) return
        val qn = nextInQueue(curPath)
        if (qn != null) { playHostPath(qn, true); return }
        val next = dictNext(curPath)
        if (next != null && next != curPath) playHostPath(next, true)
        else hostSendState()
    }

    private fun playHostPath(path: String, autoplay: Boolean) {
        curPath = path
        curName = nameOf(path)
        val p = controller ?: return
        // ★ 装载"当前+队列下一首"双条目: 单条目装载时 ExoPlayer 无 SEEK_TO_NEXT 能力,
        //   Media3 媒体通知会隐藏"下一首"键; 双条目让通知栏的 ⏭ 可用, 且播完自动衔接
        val items = mutableListOf(buildItem(path))
        val nxt = nextInQueue(path)
        if (nxt != null && nxt != path) items += buildItem(nxt)
        p.setMediaItems(items)
        p.prepare()
        p.playWhenReady = autoplay
        // ★ 不在此提前广播: 300ms 时多半还在缓冲, isPlaying=false 会被误报为"暂停",
        //   全场 client 跟着暂停/恢复的抖动就是"播一下停一下"循环的来源。
        //   广播唯一来源 = Player 事件(onIsPlayingChanged), 真实出声才报——对齐桌面端原则
    }

    /** 点歌 → 生成以所点项开头的旋转队列(循环) */
    private fun buildQueueFrom(p: String): List<String> {
        val list = videos.filter { !it.name.contains("_merged") }.sortedBy { it.path }
        val i = list.indexOfFirst { it.path == p }
        val rotated = if (i >= 0) list.drop(i) + list.take(i) else list
        return rotated.map { it.path }
    }

    private fun nextInQueue(p: String): String? {
        val i = queue.indexOf(p)
        if (i < 0 || queue.isEmpty()) return null
        return queue[(i + 1) % queue.size]
    }

    private fun dictNext(p: String): String? {
        val list = videos.filter { !it.name.contains("_merged") }.sortedBy { it.path }
        val i = list.indexOfFirst { it.path == p }
        return list.getOrNull(i + 1)?.path
    }

    private fun pickLibrary(path: String) {
        // ★ 先乐观更新本地队列再装载: playHostPath 要靠它算"下一首"来双条目装载,
        //   若等服务端 QueueEv 广播回来, 此刻本地队列还是 hello 的旧值(常为空),
        //   nextInQueue 返回 null → 单条目 → SEEK_TO_NEXT 能力缺失 → 通知栏没有 ⏭
        val rotated = buildQueueFrom(path)
        queue = rotated
        sendQueueNow(rotated)
        playHostPath(path, true)
        showPicker = false
    }

    private fun toggleMode() {
        val p = controller ?: return
        val t = p.currentPosition
        val wasPlaying = isPlaying
        audioMode = !audioMode
        prefs.edit().putBoolean("yl-audio", audioMode).apply()
        if (curPath.isEmpty()) return
        syncToPlayer(forceReload = true)   // 模式切换 = 换源重载
        p.seekTo(t)
        // 广播交给 Player 事件; 暂停态切换无需广播(跟随端看 state.playing 自会同步)
    }

    private fun toggleFollow() {
        localPaused = !localPaused
        val p = controller ?: return
        if (localPaused) p.pause()
        else syncToPlayer()     // 继续跟随: 对齐(若 mediaItem 未装载会补载)
    }

    private fun hostUp() = yuri.send(JSONObject().put("t", "host_up"))
    private fun hostDown() {
        controller?.pause()
        hostActive = false
        yuri.send(JSONObject().put("t", "host_down"))
    }

    private fun applyKey() {
        if (keyInput.isBlank()) return
        prefs.edit().putString("yl-key", keyInput.trim()).apply()
        showKeyDialog = false
        toast("正在以主持人身份重连…")
        connect()
    }

    private fun logoutHost() {
        prefs.edit().remove("yl-key").apply()
        keyInput = ""
        toast("已退出主持")
        connect()
    }

    // ================= 数据与工具 =================

    private fun loadVideos() {
        lifecycleScope.launch {
            try {
                val json = kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) {
                    val conn = URL("$API/api/videos").openConnection() as HttpURLConnection
                    conn.connectTimeout = 10000
                    conn.inputStream.bufferedReader().use { JSONObject(it.readText()) }
                }
                val arr = json.getJSONArray("files")
                videos = (0 until arr.length()).map { i ->
                    val o = arr.getJSONObject(i)
                    VideoItem(o.getString("name"), o.getString("path"))
                }
            } catch (e: Exception) {
                toast("片库加载失败: ${e.message}")
            }
        }
    }

    private fun nameOf(p: String): String =
        videos.find { it.path == p }?.name ?: p.substringAfterLast('/')

    private fun toast(msg: String) = Toast.makeText(this, msg, Toast.LENGTH_SHORT).show()

    // ================= 后台巡检(5s) =================

    private fun driftTick() {
        val p = controller ?: return
        if (hostActive) { throttledSend(); return }
        syncToPlayer()                              // 巡检也是 sync 的触发器(容差对齐在其中)
        val s = lastState ?: return
        val shouldPlay = s.playing && !localPaused && !hostPaused
        val cur = p.currentPosition / 1000f
        // 播放对账: host 在播且本机应跟随但进度冻结 ~10s → 系统静默暂停过, 无条件拉起
        if (shouldPlay) {
            if (abs(cur - lastCheckPos) < 0.01f) {
                stillCount++
                if (stillCount >= 2) { stillCount = 0; progPlay() }
            } else stillCount = 0
            if (!isPlaying) progPlay()
        } else stillCount = 0
        lastCheckPos = cur
    }

    // ================= UI =================

    private fun followText(): String = when {
        hostLeft -> "主持人已离开"
        hostAway -> "主持人暂离"
        localPaused -> "已暂停"
        !following -> "重连中"
        hostPaused -> "主持人已暂停"
        else -> "跟随中"
    }

    @Composable
    fun Screen() {
        LaunchedEffect(Unit) { while (true) { delay(5000); driftTick() } }
        // 进度条平滑刷新: 1s 轮询(driftTick 只管对账, 不管 UI)
        LaunchedEffect(isPlaying) {
            while (isPlaying) {
                delay(1000)
                if (!dragging) {
                    controller?.let {
                        sliderPos = it.currentPosition / 1000f
                        val d = it.duration
                        if (d > 0) duration = d / 1000f
                    }
                }
            }
        }

        val notifLauncher = rememberLauncherForActivityResult(
            ActivityResultContracts.RequestPermission()
        ) { }

        MaterialTheme(colorScheme = PinkScheme) {
            // statusBarsPadding/navigationBarsPadding: 内容让出系统状态栏与底部手势条(全面屏适配)
            Column(Modifier.fillMaxSize().statusBarsPadding().navigationBarsPadding().padding(16.dp)) {
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Text("YuriLive", style = MaterialTheme.typography.headlineSmall)
                    Spacer(Modifier.weight(1f))
                    RoleBadge(hostActive, roleHost && !hostActive)
                    Text(" $count 在线", style = MaterialTheme.typography.labelMedium)
                    Spacer(Modifier.width(8.dp))
                    if (roleHost) {
                        TextButton(onClick = { if (hostActive) hostDown() else hostUp() }) {
                            Text(if (hostActive) "暂离下线" else "上线接管")
                        }
                        TextButton(onClick = { logoutHost() }) { Text("退出主持") }
                    } else {
                        TextButton(onClick = { keyInput = ""; showKeyDialog = true }) { Text("主持登录") }
                    }
                }

                if (audioMode) AudioCard() else VideoPane()

                Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.padding(vertical = 8.dp)) {
                    Text(if (hostActive) "主持人" else "正在放映: $curName",
                        Modifier.weight(1f),
                        style = MaterialTheme.typography.titleSmall, maxLines = 1)
                    Text(followText(), style = MaterialTheme.typography.labelMedium,
                        color = if (following) MaterialTheme.colorScheme.primary
                        else MaterialTheme.colorScheme.error)
                    TextButton(onClick = { toggleFollow() }) { Text(if (localPaused) "继续跟随" else "暂停跟随") }
                    TextButton(onClick = { toggleMode() }) { Text(if (audioMode) "切视频" else "切音频") }
                }

                if (hostActive) {
                    Row {
                        TextButton(onClick = { pickFilter = ""; showPicker = true }) { Text("选择影片 ▾") }
                        TextButton(onClick = { hostSendState(); toast("已同步给所有人") }) { Text("同步给大家") }
                    }
                }

                QueuePanel()

                TextButton(onClick = { requestBatteryIgnore() }) { Text("电池优化设置") }
                TextButton(onClick = {
                    if (Build.VERSION.SDK_INT >= 33 &&
                        checkSelfPermission(android.Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
                    ) notifLauncher.launch(android.Manifest.permission.POST_NOTIFICATIONS)
                    else toast("通知权限正常")
                }) { Text("没声音/会断? 点这里检查权限") }
            }
        }

        if (showKeyDialog) KeyDialog()
        if (showPicker) PickerDialog()
    }

    @Composable
    fun RoleBadge(active: Boolean, offline: Boolean) {
        val text = when { active -> "主持人"; offline -> "已下线"; else -> myName }
        val color = when {
            active -> MaterialTheme.colorScheme.primary
            offline -> MaterialTheme.colorScheme.outline
            else -> MaterialTheme.colorScheme.secondary
        }
        Surface(color = color, shape = MaterialTheme.shapes.small) {
            Text(" $text ", Modifier.padding(horizontal = 6.dp, vertical = 2.dp),
                color = Color.White, style = MaterialTheme.typography.labelMedium)
        }
    }

    @Composable
    fun EqBars() {
        val transition = rememberInfiniteTransition(label = "eq")
        Row(horizontalArrangement = Arrangement.spacedBy(5.dp),
            verticalAlignment = Alignment.Bottom, modifier = Modifier.height(40.dp)) {
            for (i in 0 until 5) {
                val h by transition.animateFloat(
                    initialValue = 0.25f, targetValue = 1f,
                    animationSpec = infiniteRepeatable(
                        tween(500 + i * 90, easing = FastOutSlowInEasing), RepeatMode.Reverse),
                    label = "bar$i")
                val hh = if (isPlaying) h else 0.25f
                Box(Modifier.width(6.dp).height((40 * hh).dp)
                    .background(MaterialTheme.colorScheme.primary, MaterialTheme.shapes.small))
            }
        }
    }

    @Composable
    fun AudioCard() {
        Box(Modifier.fillMaxWidth().height(250.dp)
            .background(Brush.verticalGradient(listOf(Color(0xFF1C1420), Color(0xFF2A1A24))),
                MaterialTheme.shapes.medium),
            contentAlignment = Alignment.Center) {
            Column(horizontalAlignment = Alignment.CenterHorizontally,
                verticalArrangement = Arrangement.spacedBy(8.dp),
                modifier = Modifier.padding(12.dp)) {
                EqBars()
                Text(curName.ifEmpty { "音频模式" }, color = Color.White,
                    style = MaterialTheme.typography.titleMedium, maxLines = 1)
                Text(if (hostActive) "主持人" else followText(), color = Color(0x99FFFFFF),
                    style = MaterialTheme.typography.labelMedium)
                Slider(
                    enabled = hostActive,   // ★ guest 不许拖: 进度权威在 host, 拖动只会本地跳变再被拉回
                    value = sliderPos.coerceIn(0f, duration.coerceAtLeast(1f)),
                    onValueChange = { dragging = true; sliderPos = it },
                    onValueChangeFinished = {
                        dragging = false
                        if (!hostActive) return@Slider
                        controller?.seekTo((sliderPos * 1000).toLong())
                        hostSendState()
                    },
                    valueRange = 0f..duration.coerceAtLeast(1f),
                    modifier = Modifier.padding(horizontal = 12.dp)
                )
                Row(verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(16.dp)) {
                    Text("${fmtClock(sliderPos)} / ${fmtClock(duration)}",
                        color = Color(0xB3FFFFFF), style = MaterialTheme.typography.labelSmall)
                    Button(onClick = {
                        val pl = controller ?: return@Button
                        if (hostActive) {
                            // host: 直接控制, 事件监听会广播
                            if (isPlaying) pl.pause() else pl.play()
                        } else {
                            // guest: 暂停的本质是"暂停跟随"(置 localPaused),
                            // 直接 pause() 会被 5s 对账巡检当作"系统静默暂停"重新拉起
                            toggleFollow()
                        }
                    }) {
                        Text(when {
                            hostActive -> if (isPlaying) "暂停" else "播放"
                            localPaused -> "继续跟随"
                            else -> "暂停跟随"
                        })
                    }
                }
            }
        }
    }

    @Composable
    fun VideoPane() {
        AndroidView(
            factory = { ctx ->
                PlayerView(ctx).apply {
                    useController = hostActive
                    player = controller
                }
            },
            update = {
                it.player = controller                // controller 异步就绪后刷新
                it.useController = hostActive         // host 上下线后同步播控层
            },
            modifier = Modifier.fillMaxWidth().height(250.dp)
        )
    }

    @Composable
    fun KeyDialog() {
        AlertDialog(
            onDismissRequest = { showKeyDialog = false },
            title = { Text("主持人登录") },
            text = { TextField(value = keyInput, onValueChange = { keyInput = it },
                label = { Text("host key") }, singleLine = true) },
            confirmButton = { TextButton(onClick = { applyKey() }) { Text("连接") } },
            dismissButton = { TextButton(onClick = { showKeyDialog = false }) { Text("取消") } }
        )
    }

    @Composable
    fun PickerDialog() {
        AlertDialog(
            onDismissRequest = { showPicker = false },
            title = { TextField(value = pickFilter, onValueChange = { pickFilter = it },
                label = { Text("搜索影片") }, singleLine = true) },
            text = {
                val filtered = videos.filter { pickFilter.isEmpty() || it.name.contains(pickFilter) }
                LazyColumn(Modifier.height(400.dp)) {
                    items(filtered) { v ->
                        Text(v.name, Modifier.fillMaxWidth().clickable { pickLibrary(v.path) }
                            .padding(vertical = 10.dp), maxLines = 1)
                    }
                }
            },
            confirmButton = { TextButton(onClick = { showPicker = false }) { Text("取消") } }
        )
    }

    @Composable
    fun QueuePanel() {
        if (queue.isEmpty()) return
        Text("播放列表 (${queue.size})", style = MaterialTheme.typography.titleSmall,
            modifier = Modifier.padding(top = 4.dp))
        val itemH = 40.dp
        val itemHPx = with(LocalDensity.current) { itemH.toPx() }
        var dragIdx by remember { mutableStateOf(-1) }
        var dragOffset by remember { mutableStateOf(0f) }

        LazyColumn(Modifier.fillMaxWidth().heightIn(max = 220.dp)) {
            itemsIndexed(queue, key = { _, item -> item }) { i, item ->
                val isCur = item == curPath
                val isDragging = i == dragIdx
                Row(
                    Modifier
                        .fillMaxWidth()
                        .height(itemH)
                        .animateItem()   // 置顶/重排平滑滑动(LazyItemScope 成员, 新版 API)
                        .zIndex(if (isDragging) 1f else 0f)
                        .graphicsLayer { translationY = if (isDragging) dragOffset else 0f }
                        .background(
                            if (isCur || isDragging) MaterialTheme.colorScheme.primaryContainer
                            else Color.Transparent,
                            MaterialTheme.shapes.small)
                        .clickable(enabled = hostActive && !isCur) { playHostPath(item, true) }
                        .pointerInput(hostActive) {
                            if (!hostActive) return@pointerInput
                            detectDragGesturesAfterLongPress(
                                onDragStart = { dragIdx = i; dragOffset = 0f },
                                onDrag = { change, amount ->
                                    change.consume()
                                    if (dragIdx < 0) return@detectDragGesturesAfterLongPress
                                    dragOffset += amount.y
                                    val shift = (dragOffset / itemHPx).toInt()
                                    if (shift != 0) {
                                        val target = (dragIdx + shift).coerceIn(queue.indices)
                                        if (target != dragIdx) {
                                            queue = queue.toMutableList().apply {
                                                add(target, removeAt(dragIdx))
                                            }
                                            dragIdx = target
                                            dragOffset -= shift * itemHPx
                                        }
                                    }
                                },
                                onDragEnd = {
                                    if (dragIdx >= 0) sendQueueNow()
                                    dragIdx = -1; dragOffset = 0f
                                },
                                onDragCancel = { dragIdx = -1; dragOffset = 0f }
                            )
                        }
                        .padding(horizontal = 8.dp),
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    // 下一首播放(对齐 web/桌面 ↑ 语义): 内层 clickable 优先, 不触发整行播放。
                    // ripple 指示置空: 默认涟漪会在 ↑ 的矩形边界画出方框, 视觉很脏
                    if (hostActive && !isCur) {
                        Text(
                            "↑",
                            Modifier
                                .clickable(
                                    interactionSource = remember { MutableInteractionSource() },
                                    indication = null
                                ) { playNext(i) }
                                .padding(end = 6.dp),
                            color = MaterialTheme.colorScheme.outline,
                            fontSize = 15.sp
                        )
                    }
                    Text("${i + 1}", Modifier.width(24.dp),
                        style = MaterialTheme.typography.labelSmall,
                        color = MaterialTheme.colorScheme.outline)
                    Text(nameOf(item), Modifier.weight(1f), maxLines = 1,
                        style = if (isCur) MaterialTheme.typography.titleSmall
                        else MaterialTheme.typography.bodyMedium,
                        color = if (isCur) MaterialTheme.colorScheme.primary
                        else MaterialTheme.colorScheme.onSurface)
                    if (isCur) Text("播放中", style = MaterialTheme.typography.labelSmall,
                        color = MaterialTheme.colorScheme.primary)
                }
            }
        }
    }

    /** 下一首播放: 把第 i 项移到"正在播放"的下一位置(与桌面 PlayNext 同序, 服务端权威+广播) */
    private fun playNext(i: Int) {
        if (!hostActive || i < 0 || i >= queue.size) return
        val items = queue.toMutableList()
        val cur = items.indexOf(curPath)
        val moved = items.removeAt(i)
        val insertAt = if (cur < 0) 0 else if (i < cur) cur else cur + 1
        items.add(insertAt, moved)
        queue = items
        sendQueueNow()
    }

    /** 拖拽松手后把本地重排结果发服务端(服务端权威+广播) */
    private fun sendQueueNow(items: List<String> = queue) {
        yuri.send(JSONObject().put("t", "queue")
            .put("items", org.json.JSONArray(items)))
    }

    private fun requestBatteryIgnore() {
        try {
            startActivity(Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS,
                Uri.parse("package:$packageName")))
        } catch (e: Exception) {
            try {
                startActivity(Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS,
                    Uri.parse("package:$packageName")))
            } catch (e2: Exception) { toast("请手动到设置里关闭电池优化") }
        }
    }
}