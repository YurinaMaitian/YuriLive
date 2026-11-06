<template>
  <view class="page">
    <view class="hd">
      <view class="hd-left">
        <text class="logo">YuriLive</text>
      </view>
      <view class="hd-right">
        <text class="badge" :class="{ host: hostActive, off: isHost && !hostActive }">{{ badgeText }}</text>
        <text class="viewers">{{ count }} 在线</text>
      </view>
    </view>

    <!-- 视频模式(与 Web 端一致) -->
    <video
      v-if="mode === 'video' && curPath"
      id="player"
      class="screen"
      :src="videoSrc"
      :controls="hostActive"
      :show-fullscreen-btn="true"
      :enable-progress-gesture="false"
      :show-center-play-btn="false"
      @play="onVideoPlay"
      @pause="onVideoPause"
      @seeked="sendState"
      @timeupdate="onVideoTime"
    ></video>

    <!-- 音频模式卡片 -->
    <view v-if="mode === 'audio'" class="audio-card">
      <view class="eq"><i v-for="n in 5" :key="n" :style="{ animationDelay: (n * 0.15) + 's' }"></i></view>
      <text class="audio-name">{{ curName || '音频模式' }}</text>
      <text class="audio-sub">{{ hostActive ? '主持人' : followText }} · 息屏继续播</text>
    </view>

    <!-- 控制台 -->
    <view class="dock">
      <block v-if="hostActive">
        <picker :range="videoNames" @change="onPickVideo">
          <view class="pick-btn">{{ curName || '选择影片 ▾' }}</view>
        </picker>
        <view v-if="duration > 0" class="slider-wrap">
          <slider :value="sliderPos" :max="duration" block-size="16"
                  activeColor="#ef4c7e" @changing="onDragChanging" @change="onSeekSlider" />
          <view v-if="dragTip.show" class="drag-tip" :style="{ left: dragTip.percent + '%' }">
            {{ fmtClock(dragTip.value) }}
          </view>
        </view>
        <view class="row">
          <button class="btn primary sm grow" @click="togglePlay">{{ hostPlayLabel }}</button>
          <button class="btn ghost sm" @click="sendState">同步给大家</button>
          <button class="btn ghost sm" @click="hostDown">暂离</button>
          <button class="btn ghost sm" @click="toggleMode">切{{ mode === 'audio' ? '视频' : '音频' }}</button>
        </view>
        <text class="time">{{ fmtClock(sliderPos) }} / {{ fmtClock(duration) }}</text>
      </block>
      <block v-else-if="isHost">
        <view class="row spread">
          <text class="now">已下线 · 跟随中</text>
          <text class="follow" :class="{ off: !following }">{{ followText }}</text>
        </view>
        <button class="btn primary join" @click="hostUp">上线接管</button>
        <view class="row">
          <button class="btn ghost sm grow" @click="toggleMode">切{{ mode === 'audio' ? '视频' : '音频' }}</button>
        </view>
      </block>
      <block v-else>
        <view class="row spread">
          <text class="now">{{ curName || '等待主持人选片…' }}</text>
          <text class="follow" :class="{ off: !following, paused: hostPaused && !localPaused }">{{ followText }}</text>
        </view>
        <button v-if="needJoin" class="btn primary join" @click="join">点击加入观看</button>
        <block v-else>
          <view class="row">
            <button class="btn primary sm grow" @click="toggleFollow">{{ localPaused ? '继续跟随' : '暂停跟随' }}</button>
            <button class="btn ghost sm grow" @click="toggleMode">切{{ mode === 'audio' ? '视频' : '音频' }}</button>
          </view>
          <text class="hint">{{ localPaused ? '已暂停 · 点「继续跟随」跳回主持人进度' : '本地暂停 · 不影响主持人与其他观众' }}</text>
        </block>
      </block>
    </view>

    <!-- 保活设置入口 -->
    <button class="btn ghost sm keepalive" @click="showKeepAliveTips">后台播放会断？点这里设置</button>

    <!-- host 登录 -->
    <view v-if="!isHost" class="login">
      <input v-model="keyInput" password class="key-input" placeholder="host key" />
      <button class="btn ghost sm" @click="applyKey">主持人登录</button>
    </view>
  </view>
</template>

<script>
// ================= 配置 =================
const API = 'https://live.mindmine.site'
const TOLERANCE = 8       // 秒: 弱网容差, 与 Web 版一致
const HEARTBEAT_MS = 3000 // host 播放中心跳间隔
const GRACE_MS = 60000    // host 掉线宽限: 继续播, 超时暂停占位

let bgm = null
let lastState = null      // 最近收到的 state
let lastNext = ''         // 服务端广播的下一片(自动连播用)
let expBase = 0           // 上次 state 的理论位置(用于检测 host 硬跳)
let clockOffset = 0       // 服务器时间 - 本地时间
let hbTimer = null
let pingTimer = null
let driftTimer = null
let reconnectTimer = null
let sendThrottle = 0
let handlersBound = false
let lastMsgAt = 0         // 任何服务端消息都刷新, 假死看门狗用
let graceTimer = null
let recoverPending = false
let endedFired = false    // 自动连播防抖
let connecting = false    // 建连中标志: 防 onLoad/onShow 双连造成僵尸连接(观众数+=2)

export default {
  data() {
    return {
      isHost: false,       // host 身份(key 正确)
      hostActive: false,   // 是否有播放控制权(唯一 active)
      hostOnline: false,   // 服务端是否存在 active host
      hostAway: false,     // 宽限中
      hostLeft: false,     // 宽限超时
      myName: '',
      count: 1,
      videos: [],
      curPath: '',
      curName: '',
      mode: uni.getStorageSync('yl-mode') || 'audio',
      playing: false,
      duration: 0,
      sliderPos: 0,
      dragging: false,
      dragTip: { show: false, value: 0, percent: 0 },
      needJoin: true,
      following: false,
      keyInput: '',
      videoPlaying: false,
      videoTime: 0,
      localPaused: false,
      hostPaused: false,
      batteryPrompted: false,
      notifPrompted: false,
      notifAsked: false,
    }
  },
  computed: {
    badgeText() {
      if (this.hostActive) return '主持人'
      if (this.isHost) return '已下线'
      return this.myName
    },
    followText() {
      if (this.hostLeft) return '主持人已离开'
      if (this.hostAway) return '主持人暂离'
      if (this.localPaused) return '已暂停'
      if (!this.following) return '重连中'
      if (this.hostPaused) return '主持人已暂停'
      return '跟随中'
    },
    hostPlayLabel() {
      if (this.mode === 'video') return this.videoPlaying ? '暂停' : '播放'
      return this.playing ? '暂停' : '播放'
    },
    videoNames() { return this.videos.map(f => f.name) },
    videoSrc() { return this.curPath ? API + '/media/' + encodeURI(this.curPath) : '' },
    audioSrc() { return this.curPath ? API + '/audio/' + encodeURI(this.curPath) : '' },
  },
  onLoad() {
    if (!uni.getStorageSync('yl-name')) {
      uni.setStorageSync('yl-name', '观众-' + Math.random().toString(36).slice(2, 6))
    }
    this.bindSocket()
    this.connect()
    this.loadVideos()
    this.initBgm()
    pingTimer = setInterval(() => this.send({ t: 'ping', cts: Date.now() }), 15000)
    driftTimer = setInterval(() => this.driftCheck(), 5000)
  },
  onShow() {
    this.checkBatteryOptimizations()
    this.checkNotifJustGranted()
    this.requestNotificationPermission()
    // 切前台: WS 可能已被系统杀掉, 未连接则立即重连
    if (!this.following && !connecting) this.connect()
  },
  onUnload() {
    clearTimeout(reconnectTimer)
    clearTimeout(graceTimer)
    clearInterval(hbTimer); clearInterval(pingTimer); clearInterval(driftTimer)
    uni.closeSocket()
    if (bgm) bgm.stop()
  },

  methods: {
    // ---------- WebSocket ----------
    bindSocket() {
      if (handlersBound) return
      handlersBound = true
      uni.onSocketOpen(() => { connecting = false; this.following = true; lastMsgAt = Date.now() })
      uni.onSocketClose(() => {
        connecting = false
        this.following = false
        clearTimeout(reconnectTimer)
        reconnectTimer = setTimeout(() => this.connect(), 2000)
      })
      uni.onSocketMessage(res => {
        lastMsgAt = Date.now()
        let m
        try { m = JSON.parse(res.data) } catch (e) { return }
        if (m.t === 'hello') {
          this.isHost = m.role === 'host'
          this.hostActive = this.isHost && !!m.active
          this.hostOnline = !!m.host_online
          this.myName = m.name
          this.hostAway = false
          clearTimeout(graceTimer)
          if (this.hostActive) {
            this.needJoin = false
            if (m.state && m.state.v) this.takeOver(m.state)
          } else if (m.state && m.state.v) {
            this.hostLeft = false
            this.onState(m.state, true)
          }
        } else if (m.t === 'state') {
          if (recoverPending) {
            recoverPending = false
            this.hostActive = true
            if (m.v) { this.needJoin = false; this.takeOver(m); return }
          }
          this.onState(m, false)
        } else if (m.t === 'count') {
          this.count = m.n
        } else if (m.t === 'pong') {
          clockOffset = m.sts - m.cts
        } else if (m.t === 'host_active') {
          this.hostOnline = true
          this.hostAway = false
          this.hostLeft = false
          clearTimeout(graceTimer)
          if (this.isHost && !this.hostActive) {
            // 自己上线: 等紧随的 state 恢复播放
            recoverPending = true
            this.needJoin = false
          }
        } else if (m.t === 'host_inactive') {
          if (this.isHost && this.hostActive) {
            this.hostActive = false
            if (bgm) bgm.pause()
            this.videoCtx().pause()
            this.localPaused = false
            uni.showToast({ title: `已在其他设备(${m.by || '新设备'})上线`, icon: 'none' })
          }
        } else if (m.t === 'host_gone') {
          this.hostOnline = false
          if (this.hostActive) return
          this.hostAway = true
          clearTimeout(graceTimer)
          graceTimer = setTimeout(() => {
            if (!this.hostOnline) {
              this.hostAway = false
              this.hostLeft = true
              if (bgm) bgm.pause()
              this.videoCtx().pause()
            }
          }, GRACE_MS)
        }
      })
    },
    connect() {
      clearTimeout(reconnectTimer)
      // onLoad 发起连接后 onShow 紧跟执行, 此刻 following 仍为 false,
      // 无防重入会建立第二条连接: 观众数 +=2, 僵尸连接要等看门狗 45s 才踢(-=1)
      if (connecting) return
      connecting = true
      setTimeout(() => { connecting = false }, 10000)  // 兜底: 异常无回调时允许重试
      const key = uni.getStorageSync('yl-key') || ''
      const name = key
        ? (uni.getStorageSync('yl-dev') || '手机端')
        : (uni.getStorageSync('yl-name') || '')
      const proto = API.startsWith('https') ? 'wss' : 'ws'
      uni.connectSocket({
        url: `${proto}://${API.replace(/^https?:\/\//, '')}/ws?key=${encodeURIComponent(key)}&name=${encodeURIComponent(name)}`,
      })
    },
    send(obj) { uni.sendSocketMessage({ data: JSON.stringify(obj) }) },

    // ---------- host 上线/下线 ----------
    hostUp() { this.send({ t: 'host_up' }) },
    hostDown() {
      if (bgm) bgm.pause()
      this.videoCtx().pause()
      this.hostActive = false
      this.send({ t: 'host_down' })
    },
    /** host 上线接管: 用全局 state 恢复选片/进度/播放态, 随后广播 */
    takeOver(s) {
      this.curPath = s.v
      this.curName = this.nameOf(s.v)
      const t = Math.max(0, s.pos || 0)
      if (this.mode === 'audio') {
        if (this._bgmSrc !== this.audioSrc) {
          this._bgmSrc = this.audioSrc
          bgm.title = this.curName
          bgm.coverImgUrl = '/static/logo.png'
          bgm.src = this.audioSrc
        }
        bgm.seek(t)
        if (s.playing) bgm.play()
      } else {
        setTimeout(() => {
          const ctx = this.videoCtx()
          ctx.seek(t)
          if (s.playing) ctx.play()
        }, 600)
      }
      setTimeout(() => this.sendState(), 500)
    },

    // ---------- 后台音频 ----------
    initBgm() {
      bgm = uni.getBackgroundAudioManager()
      bgm.title = 'YuriLive'
      bgm.singer = 'YuriLive 放映厅'
      bgm.coverImgUrl = '/static/logo.png'
      bgm.onPlay(() => {
        this.playing = true
        // src 刚变化时 seek 会被吞: 延迟到真正开播后再对位置
        if (this._pendingSeek != null && bgm.duration) {
          if (Math.abs((bgm.currentTime || 0) - this._pendingSeek) > 3) bgm.seek(this._pendingSeek)
          this._pendingSeek = null
        }
      })
      bgm.onPause(() => { this.playing = false })
      bgm.onStop(() => { this.playing = false })
      bgm.onTimeUpdate(() => {
        this.duration = bgm.duration || 0
        if (!this.dragging) this.sliderPos = bgm.currentTime || 0
        // BackgroundAudioManager 无 ended 回调: 用时间检测触发分片连播
        if (this.hostActive && this.playing && bgm.duration &&
            bgm.currentTime >= bgm.duration - 1) this.autoNext()
        if (this.hostActive) this.throttledSend()
      })
    },

    // ---------- 状态机 ----------
    expectedPos(s, at) {
      if (!s.playing) return s.pos
      return s.pos + Math.max(0, (at + clockOffset - s.srv_ts * 1000) / 1000)
    },
    onState(s, force) {
      if (this.hostActive) {
        if (s.v) { this.curPath = s.v; this.curName = this.nameOf(s.v) }
        return
      }
      if (!s.v) return
      // 兜底: 正常 state 到来即说明主持人活着
      if (this.hostLeft || this.hostAway) {
        this.hostLeft = false
        this.hostAway = false
        this.hostOnline = true
        clearTimeout(graceTimer)
      }
      lastState = s
      if (s.next) lastNext = s.next
      this.hostPaused = !s.playing
      const exp = this.expectedPos(s, Date.now())
      const jump = expBase > 0 && Math.abs(s.pos - expBase) > 4
      expBase = exp
      if (s.v !== this.curPath || force) {
        this.switchVideo(s)
      } else {
        this.adjust(s, exp, jump)
      }
    },
    switchVideo(s) {
      this.curPath = s.v
      this.curName = this.nameOf(s.v)
      // 换源瞬间先归零
      this.sliderPos = 0
      this.videoTime = 0
      if (this.mode === 'audio') {
        if (this._bgmSrc !== this.audioSrc) {
          // 未加入/本地暂停: 不设 src——bgm 赋值 src 会自动播放, 会破坏加入门槛
          if (this.needJoin || this.localPaused) {
            this._bgmSrc = ''
            return
          }
          // 换源: src 就绪前 seek/play 都会被吞, 位置对齐交给 onPlay 的 pendingSeek
          this._bgmSrc = this.audioSrc
          this._srcChangedAt = Date.now()
          this._pendingSeek = Math.max(0, this.expectedPos(s, Date.now()))
          bgm.title = this.curName
          bgm.coverImgUrl = '/static/logo.png'
          bgm.src = this.audioSrc
          if (s.playing && !this.needJoin && !this.localPaused) bgm.play()
        } else {
          // 同源: 正常对齐
          bgm.seek(Math.max(0, this.expectedPos(s, Date.now())))
          if (s.playing && !this.needJoin && !this.localPaused) bgm.play()
        }
        if (!s.playing) bgm.pause()
      } else {
        // 视频模式: 等 video 组件渲染, 由后续 state 消息/硬跳检测对齐
        setTimeout(() => this.videoCtx().seek(this.expectedPos(s, Date.now())), 600)
        if (!s.playing) setTimeout(() => this.videoCtx().pause(), 700)
      }
    },
    adjust(s, exp, jump) {
      if (this.mode === 'audio') {
        const cur = bgm.currentTime || 0
        // 换源后 5s 内不 seek: src 未就绪时 seek 被吞, 对齐由 onPlay 的 pendingSeek 完成
        const srcFresh = Date.now() - (this._srcChangedAt || 0) < 5000
        if (!srcFresh && (jump || Math.abs(cur - exp) > TOLERANCE)) bgm.seek(Math.max(0, exp))
        // 片尾不拉起: host 掉线宽限内防 bgm 被重连对齐反复重播
        const bgmAtEnd = bgm.duration && bgm.currentTime >= bgm.duration - 1
        if (s.playing && !this.playing && !this.localPaused && !bgmAtEnd) { if (!this.needJoin) bgm.play() }
        if (!s.playing && this.playing) bgm.pause()
      } else {
        const ctx = this.videoCtx()
        if (jump) ctx.seek(Math.max(0, exp))
        const atEnd = this.duration > 0 && this.videoTime >= this.duration - 1
        if (s.playing && !this.videoPlaying && !this.localPaused && !atEnd) ctx.play()
        if (!s.playing && this.videoPlaying) ctx.pause()
      }
    },
    driftCheck() {
      // 假死看门狗: 35s 无任何消息 → 主动 close 走 onSocketClose 重连
      if (Date.now() - lastMsgAt > 35000) {
        uni.closeSocket()
        lastMsgAt = Date.now()
        return
      }
      if (this.hostActive || !lastState) return
      const exp = this.expectedPos(lastState, Date.now())
      if (this.mode === 'audio') {
        const cur = bgm.currentTime || 0
        if (Math.abs(cur - exp) > TOLERANCE) bgm.seek(Math.max(0, exp))
      }
    },

    // ---------- 分片自动连播 ----------
    nextOf(p) {
      if (!p) return ''
      const list = this.videos
        .filter(f => f.name.indexOf('_merged') === -1)
        .sort((a, b) => (a.path < b.path ? -1 : a.path > b.path ? 1 : 0))
      const i = list.findIndex(f => f.path === p)
      if (i >= 0) return i + 1 < list.length ? list[i + 1].path : ''
      for (const f of list) if (f.path > p) return f.path
      return ''
    },
    autoNext() {
      if (endedFired) return
      endedFired = true
      setTimeout(() => { endedFired = false }, 8000)
      const next = lastNext || this.nextOf(this.curPath)
      if (!next) {
        // 最后一片: 停止
        const pos = this.mode === 'audio' ? (bgm.currentTime || 0) : this.videoTime
        this.send({ t: 'state', v: this.curPath, playing: false, pos })
        return
      }
      const f = this.videos.find(x => x.path === next)
      if (!f) return
      uni.showToast({ title: '自动切换下一片', icon: 'none' })
      this.pickPath(f, true)
    },
    pickPath(f, autoplay = false) {
      this.curPath = f.path
      this.curName = f.name
      this.hostPaused = !autoplay
      // 换源瞬间先归零: onTimeUpdate 要等加载播放后才触发,旧片结尾会残留
      this.sliderPos = 0
      this.videoTime = 0
      if (this.mode === 'audio') {
        this._bgmSrc = this.audioSrc
        bgm.title = f.name
        bgm.coverImgUrl = '/static/logo.png'
        bgm.src = this.audioSrc
        bgm.seek(0)
        if (autoplay) bgm.play()
      } else {
        this.videoPlaying = false
        setTimeout(() => {
          const ctx = this.videoCtx()
          ctx.seek(0)
          if (autoplay) ctx.play()
        }, 600)
      }
      setTimeout(() => this.sendState(), 400)
    },

    // ---------- host 行为 ----------
    throttledSend() {
      const now = Date.now()
      if (now - sendThrottle < HEARTBEAT_MS) return
      sendThrottle = now
      this.sendState()
    },
    sendState() {
      if (!this.hostActive || !this.curPath) return
      const pos = this.mode === 'audio' ? (bgm.currentTime || 0) : this.videoTime
      this.send({ t: 'state', v: this.curPath, playing: this.playing, pos })
    },
    togglePlay() {
      if (this.mode === 'audio') {
        this.playing ? bgm.pause() : bgm.play()
      } else {
        this.videoPlaying ? this.videoCtx().pause() : this.videoCtx().play()
      }
      setTimeout(() => this.sendState(), 300)
    },
    onDragChanging(e) {
      this.dragging = true
      const v = e.detail.value
      this.dragTip = {
        show: true,
        value: v,
        percent: this.duration > 0 ? (v / this.duration) * 100 : 0,
      }
    },
    onSeekSlider(e) {
      this.dragging = false
      this.dragTip.show = false
      const t = e.detail.value
      if (this.mode === 'audio') bgm.seek(t)
      else this.videoCtx().seek(t)
      setTimeout(() => this.sendState(), 300)
    },
    onPickVideo(e) {
      const f = this.videos[e.detail.value]
      if (f) this.pickPath(f, false)
    },
    applyKey() {
      if (!this.keyInput) return
      uni.setStorageSync('yl-key', this.keyInput)
      uni.showToast({ title: '重连中…', icon: 'none' })
      uni.closeSocket()
    },

    // ---------- 视频模式事件 ----------
    videoCtx() { return uni.createVideoContext('player', this) },
    onVideoPlay() { this.videoPlaying = true; this.sendState() },
    onVideoPause() { this.videoPlaying = false; this.sendState() },
    onVideoTime(e) {
      this.videoTime = e.detail.currentTime
      this.duration = e.detail.duration
      if (!this.dragging) this.sliderPos = e.detail.currentTime
      if (this.hostActive && this.videoPlaying && e.detail.duration &&
          e.detail.currentTime >= e.detail.duration - 1) this.autoNext()
      if (this.hostActive) this.throttledSend()
    },

    // ---------- 公共 ----------
    join() {
      this.needJoin = false
      this.localPaused = false
      if (lastState && lastState.v) this.onState(lastState, true)
    },
    toggleFollow() {
      this.localPaused = !this.localPaused
      if (this.localPaused) {
        if (this.mode === 'audio' && bgm) bgm.pause()
        if (this.mode === 'video') this.videoCtx().pause()
      } else if (lastState) {
        this.onState(lastState, true)
      }
    },
    toggleMode() {
      const wasPlaying = this.mode === 'audio' ? this.playing : this.videoPlaying
      const t = this.mode === 'audio' ? (bgm.currentTime || 0) : (this.videoTime || 0)
      this.mode = this.mode === 'audio' ? 'video' : 'audio'
      uni.setStorageSync('yl-mode', this.mode)
      if (!this.curPath) return
      if (this.mode === 'audio') {
        if (this._bgmSrc !== this.audioSrc) {
          this._bgmSrc = this.audioSrc
          bgm.title = this.curName
          bgm.coverImgUrl = '/static/logo.png'
          bgm.src = this.audioSrc
        }
        bgm.seek(t)
        if (wasPlaying) bgm.play()
        if (this.hostActive) setTimeout(() => this.sendState(), 400)
        // bgm 无 error 回调: 20s 仍未开播则提示(大概率音轨未就绪)
        setTimeout(() => {
          if (this.mode === 'audio' && !this.playing && this.curPath && bgm.currentTime === 0) {
            uni.showToast({ title: '音轨加载较慢, 稍候或切回视频', icon: 'none' })
          }
        }, 20000)
      } else {
        if (bgm) bgm.stop()
        this.videoPlaying = false
        setTimeout(() => {
          this.videoCtx().seek(t)
          if (this.hostActive && wasPlaying) this.videoCtx().play()
        }, 600)
      }
    },
    nameOf(p) {
      const f = this.videos.find(x => x.path === p)
      return f ? f.name : p.split('/').pop()
    },
    loadVideos() {
      uni.request({
        url: API + '/api/videos',
        success: res => {
          this.videos = res.data.files || []
          if (!this.curPath && res.data.state && res.data.state.v) {
            this.curPath = res.data.state.v
            this.curName = this.nameOf(res.data.state.v)
          }
        },
      })
    },
    /** 检测是否已关闭电池优化, 未关闭则引导 */
    checkBatteryOptimizations() {
      // #ifdef APP-PLUS
      if (this.batteryPrompted) return
      try {
        const main = plus.android.runtimeMainActivity()
        plus.android.importClass('android.os.PowerManager')
        const pm = main.getSystemService('power')
        const ignored = pm.isIgnoringBatteryOptimizations(main.getPackageName())
        if (!ignored) {
          this.batteryPrompted = true
          uni.showModal({
            title: '需要关闭电池优化',
            content: '否则息屏或切后台后声音会中断。点「去设置」并在弹窗中选择「允许」',
            confirmText: '去设置',
            cancelText: '以后再说',
            success: r => { if (r.confirm) this.openBatterySettings() },
          })
        }
      } catch (e) { console.warn('battery check failed', e) }
      // #endif
    },
    /** 安卓13+ 通知权限: BackgroundAudioManager 无声的头号原因, 授权后需重启 APP 生效 */
    requestNotificationPermission() {
      // #ifdef APP-PLUS
      if (this.notifPrompted) return
      try {
        const Build = plus.android.importClass('android.os.Build')
        if (Build.VERSION.SDK_INT < 33) return
        const main = plus.android.runtimeMainActivity()
        const pm = main.getPackageManager()
        if (pm.checkPermission('android.permission.POST_NOTIFICATIONS', main.getPackageName()) === 0) return
        this.notifPrompted = true
        this.notifAsked = true   // 标记: 等下次 onShow 检查授权结果, 引导重启
        main.requestPermissions(['android.permission.POST_NOTIFICATIONS'], 1001)
        uni.showToast({ title: '媒体通知权限用于后台播放', icon: 'none', duration: 3000 })
      } catch (e) { console.warn('notif perm failed', e) }
      // #endif
    },
    /** 检测"刚授予通知权限": 媒体会话需重建, 主动引导重启 */
    checkNotifJustGranted() {
      // #ifdef APP-PLUS
      if (!this.notifAsked) return
      try {
        const Build = plus.android.importClass('android.os.Build')
        if (Build.VERSION.SDK_INT < 33) return
        const main = plus.android.runtimeMainActivity()
        const pm = main.getPackageManager()
        if (pm.checkPermission('android.permission.POST_NOTIFICATIONS', main.getPackageName()) === 0) {
          this.notifAsked = false
          uni.showModal({
            title: '需要重启以激活声音',
            content: '通知权限已授予。部分机型必须重启应用后后台播放才出声',
            confirmText: '立即重启',
            cancelText: '稍后',
            success: r => { if (r.confirm) plus.runtime.restart() },
          })
        }
      } catch (e) {}
      // #endif
    },
    /** 跳系统设置: 优先直接弹电池优化授权, 不支持则退到应用详情页 */
    openBatterySettings() {
      // #ifdef APP-PLUS
      const openDetails = () => {
        try {
          const main = plus.android.runtimeMainActivity()
          const Intent = plus.android.importClass('android.content.Intent')
          const Uri = plus.android.importClass('android.net.Uri')
          const Settings = plus.android.importClass('android.provider.Settings')
          const it = new Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS)
          it.setData(Uri.parse('package:' + main.getPackageName()))
          main.startActivity(it)
        } catch (e) {}
      }
      try {
        const main = plus.android.runtimeMainActivity()
        const Intent = plus.android.importClass('android.content.Intent')
        const Uri = plus.android.importClass('android.net.Uri')
        const Settings = plus.android.importClass('android.provider.Settings')
        const it = new Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS)
        it.setData(Uri.parse('package:' + main.getPackageName()))
        main.startActivity(it)
      } catch (e) { openDetails() }
      // #endif
    },
    /** 保活设置总入口: 通用指南 + 跳设置 */
    showKeepAliveTips() {
      uni.showModal({
        title: '保活设置指南',
        content: '若息屏/切后台声音中断，请在系统设置中对 YuriLive 开启：\n1. 通知权限（媒体控制条）\n2. 自启动\n3. 省电策略 → 无限制\n4. 后台数据联网\n\n不同品牌位置不同，点「去设置」从应用详情进入',
        confirmText: '去设置',
        cancelText: '知道了',
        success: r => { if (r.confirm) this.openBatterySettings() },
      })
    },
    fmtClock(s) {
      if (!isFinite(s)) return '--:--'
      const p = n => String(n).padStart(2, '0')
      const h = Math.floor(s / 3600)
      return h > 0
        ? p(h) + ':' + p(Math.floor(s / 60) % 60) + ':' + p(Math.floor(s % 60))
        : p(Math.floor(s / 60)) + ':' + p(Math.floor(s % 60))
    },
  },
}
</script>

<style>
page { background: #f5f4f1; }
</style>

<style scoped>
.page { min-height: 100vh; background: #f5f4f1; padding: 0 30rpx 40rpx; }

.hd {
  display: flex; justify-content: space-between; align-items: center;
  padding-top: calc(var(--status-bar-height, 0px) + 16rpx);
  padding-bottom: 24rpx;
}
.hd-left { display: flex; align-items: baseline; gap: 14rpx; }
.logo { font-size: 42rpx; font-weight: 900; color: #26221e; letter-spacing: 2rpx; }
.tagline { font-size: 20rpx; letter-spacing: 10rpx; color: #8f887e; }
.hd-right { display: flex; align-items: center; gap: 12rpx; }
.badge { font-size: 22rpx; padding: 6rpx 22rpx; border-radius: 999rpx; border: 1rpx solid rgba(38,34,30,.15); color: #26221e; background: #fff; }
.badge.host { background: #ef4c7e; color: #fff; border-color: transparent; font-weight: 700; }
.badge.off { color: #8f887e; border-style: dashed; }
.viewers { font-size: 22rpx; color: #8f887e; }

.screen { width: 100%; height: 400rpx; border-radius: 20rpx; background: #000; }

.audio-card {
  border-radius: 24rpx; padding: 60rpx 30rpx;
  background: linear-gradient(160deg, #241b26, #332028 55%, #241b26);
  display: flex; flex-direction: column; align-items: center; gap: 18rpx;
}
.eq { display: flex; align-items: flex-end; gap: 10rpx; height: 70rpx; }
.eq i { width: 10rpx; border-radius: 6rpx; background: #ef4c7e; animation: eqbar 1s ease-in-out infinite; }
@keyframes eqbar { 0%, 100% { height: 20rpx; opacity: .65; } 50% { height: 70rpx; opacity: 1; } }
.audio-name { font-size: 32rpx; font-weight: 700; color: #fff; max-width: 90%; }
.audio-sub { font-size: 22rpx; color: rgba(255,255,255,.55); }

.dock {
  margin-top: 26rpx; background: #fff; border-radius: 24rpx;
  padding: 32rpx 28rpx; display: flex; flex-direction: column; gap: 22rpx;
  box-shadow: 0 8rpx 30rpx -14rpx rgba(38,34,30,.14);
}
.row { display: flex; align-items: center; gap: 16rpx; }
.row.spread { justify-content: space-between; }
.grow { flex: 1; }
.now { font-size: 28rpx; font-weight: 600; color: #26221e; max-width: 62%; overflow: hidden; white-space: nowrap; text-overflow: ellipsis; }
.follow { font-size: 24rpx; color: #3fbf6b; }
.follow.off { color: #d05555; }
.follow.paused { color: #d9a441; }

.pick-btn {
  background: #f5f4f1; border-radius: 16rpx; padding: 22rpx 28rpx;
  font-size: 28rpx; color: #26221e;
  max-width: 100%; overflow: hidden; white-space: nowrap; text-overflow: ellipsis;
}

.time { font-size: 24rpx; color: #8f887e; text-align: center; font-variant-numeric: tabular-nums; }

.slider-wrap { position: relative; }
.drag-tip {
  position: absolute; top: -56rpx; transform: translateX(-50%);
  background: rgba(20, 16, 12, .92); color: #fff;
  font-size: 24rpx; padding: 8rpx 20rpx; border-radius: 12rpx;
  white-space: nowrap; pointer-events: none;
  font-variant-numeric: tabular-nums;
}
.drag-tip::after {
  content: ''; position: absolute; left: 50%; bottom: -10rpx;
  transform: translateX(-50%);
  border: 10rpx solid transparent; border-top-color: rgba(20, 16, 12, .92);
  border-bottom: none;
}
.join { width: 100%; border-radius: 999rpx; }
.hint { font-size: 24rpx; color: #8f887e; text-align: center; }

.btn { border-radius: 14rpx; font-size: 28rpx; padding: 18rpx 32rpx; line-height: 1.4; }
.btn.sm { font-size: 26rpx; padding: 16rpx 26rpx; }
.btn.primary { background: #ef4c7e; color: #fff; font-weight: 700; }
.btn.ghost { background: #f5f4f1; color: #26221e; border: 1rpx solid rgba(38,34,30,.1); }
.btn::after { border: none; }

.login { margin-top: 24rpx; display: flex; gap: 16rpx; align-items: center; }
.keepalive { margin-top: 30rpx; align-self: center; font-size: 24rpx; color: #8f887e; }
.key-input {
  flex: 1; background: #fff; border: 1rpx solid rgba(38,34,30,.12);
  border-radius: 16rpx; padding: 18rpx 24rpx; font-size: 28rpx;
}

@media (prefers-reduced-motion: reduce) { .eq i { animation: none; height: 30rpx; } }
</style>
