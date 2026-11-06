<template>
  <div ref="pageEl" class="cinema">
    <header class="hd">
      <div class="hd-brand">
        <span class="logo">YuriLive</span>
        <span class="tagline">一起看 · 放映厅</span>
      </div>
      <div class="hd-right">
        <span class="badge" :class="{ host: hostActive, off: isHost && !hostActive }">{{ badgeText }}</span>
        <span class="viewers"><i></i>{{ viewerCount }} 在线</span>
        <template v-if="isHost">
          <button v-if="hostActive" class="btn ghost sm" @click="hostDown">暂离下线</button>
          <button v-else class="btn primary sm" @click="hostUp">上线接管</button>
          <button class="btn ghost sm" @click="logoutHost">退出主持</button>
        </template>
        <button v-else class="btn ghost sm" @click="keyDialog = true">主持人登录</button>
      </div>
    </header>

    <main class="main">
      <div ref="stageEl" class="stage" @click="stageTap">
        <video ref="videoEl" class="screen" :controls="hostActive"
               playsinline webkit-playsinline :class="{ guest: !hostActive }"></video>

        <div v-if="!hostActive && (needJoin || hostLeft)" class="mask" @click.stop="hostLeft || join()">
          <div class="mask-card">
            <div class="mask-title">{{ hostLeft ? '主持人已离开' : '放映即将开始' }}</div>
            <div class="mask-sub">{{ hostLeft ? '等待主持人上线后自动恢复' : (curName ? `主持人正在播放《${curName}》` : '等待主持人开播…') }}</div>
            <button v-if="!hostLeft" class="btn primary lg">点击加入观看</button>
            <div v-if="!hostLeft" class="mask-hint">点击后即可自动跟随播放与暂停</div>
          </div>
        </div>

        <div v-if="audioMode" class="audio-card">
          <div class="eq"><i></i><i></i><i></i><i></i><i></i></div>
          <div class="audio-name">{{ curName || '音频模式' }}</div>
          <div class="audio-sub">仅播放声音 · 进度与主持人同步</div>
          <div v-if="hostActive" class="audio-ctrl" @click.stop>
            <button class="btn primary sm" @click="audioTogglePlay">{{ audioPlaying ? '暂停' : '播放' }}</button>
            <el-slider v-if="duration > 0" v-model="audioSliderPos" :max="duration"
                       :show-tooltip="true" :format-tooltip="fmtClock" class="audio-seek"
                       @update:model-value="audioDragging = true"
                       @change="audioSeek" />
            <span class="audio-time">{{ fmtClock(videoTime) }} / {{ fmtClock(duration) }}</span>
            <el-slider v-model="audioVol" :max="100" :show-tooltip="false"
                       class="audio-vol" @input="applyVol" />
          </div>
        </div>

        <div v-if="!hostActive && mutedByPolicy" class="mute-pill" @click.stop="unmute">
          <span class="dot"></span>浏览器限制已静音 · 点击恢复声音
        </div>
      </div>

      <div class="dock">
        <template v-if="hostActive">
          <div class="ctrl-row">
            <el-select v-model="curPath" filterable placeholder="选择影片" class="pick"
                       @change="onSelectVideo">
              <el-option v-for="f in videos" :key="f.path" :label="f.name" :value="f.path" />
            </el-select>
            <el-upload :http-request="doUpload" :show-file-list="false" accept="video/*">
              <button class="btn ghost" :disabled="uploading">{{ uploading ? '上传中…' : '上传影片' }}</button>
            </el-upload>
            <button class="btn ghost" :disabled="fetching" @click="fetchDialog = true">
              {{ fetching ? `下载中 ${fetchPct}%…` : '爬取B站' }}
            </button>
            <button class="btn ghost" @click="toggleAudio">{{ audioMode ? '切回视频' : '音频模式' }}</button>
            <button class="btn primary" @click="syncNow">同步给大家</button>
          </div>
        </template>
        <template v-else-if="isHost">
          <div class="ctrl-row">
            <div class="now">
              <span class="now-label">已下线 · 跟随中</span>
              <span class="now-title">{{ curName || '等待主持人选片…' }}</span>
            </div>
            <span class="spacer"></span>
            <button class="btn primary sm" @click="hostUp">上线接管</button>
            <button class="btn ghost sm" @click="toggleAudio">{{ audioMode ? '切回视频' : '音频模式' }}</button>
          </div>
        </template>
        <template v-else>
          <div class="ctrl-row">
            <div class="now">
              <span class="now-label">正在放映</span>
              <span class="now-title">{{ curName || '等待主持人选片…' }}</span>
            </div>
            <span class="spacer"></span>
            <button class="btn ghost sm" @click="toggleFollow">{{ localPaused ? '继续跟随' : '暂停跟随' }}</button>
            <span class="follow" :class="{ off: !following, paused: hostPaused && !localPaused }">
              <i></i>{{ localPaused ? '已暂停' : (!following ? '重连中…' : (hostPaused ? '主持人已暂停' : '跟随中')) }}
            </span>
            <button class="btn ghost" @click="toggleAudio">{{ audioMode ? '切回视频' : '音频模式' }}</button>
          </div>
        </template>
        <div v-if="hostAway && !hostActive" class="away-bar">
          <span class="dot"></span>主持人暂离 · 本机继续播放中, 等待重连…
        </div>
      </div>
    </main>

    <el-dialog v-model="fetchDialog" title="爬取 B站视频" width="440px">
      <el-input v-model="fetchUrl" placeholder="粘贴 BV 链接, 如 https://www.bilibili.com/video/BVxxxx 或 b23.tv 短链"
                @keyup.enter="doFetch" />
      <div class="fetch-tip">下载最高画质到片库(需装有 yt-dlp 与 ffmpeg), 完成后自动放映</div>
      <template #footer>
        <button class="btn ghost" @click="fetchDialog = false">取消</button>
        <button class="btn primary" :disabled="!fetchUrl.trim() || fetching" @click="doFetch">开始下载</button>
      </template>
    </el-dialog>

    <el-dialog v-model="keyDialog" title="主持人登录" width="320px">
      <el-input v-model="keyInput" type="password" show-password placeholder="输入 host key"
                @keyup.enter="applyKey" />
      <template #footer>
        <button class="btn ghost" @click="keyDialog = false">取消</button>
        <button class="btn primary" @click="applyKey">连接</button>
      </template>
    </el-dialog>
  </div>
</template>

<script setup>
import { computed, onMounted, onUnmounted, ref, watch } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'

const pageEl = ref(null)
const stageEl = ref(null)
const videoEl = ref(null)

const isHost = ref(false)        // host 身份(key 正确), 终态
const hostActive = ref(false)    // 是否有播放控制权(唯一 active)
const hostOnline = ref(false)    // 服务端当前是否存在 active host
const hostAway = ref(false)      // 宽限中: 主持人暂离, 本机继续播
const hostLeft = ref(false)      // 宽限超时: 暂停+占位
const badgeText = computed(() =>
  hostActive.value ? '主持人' : (isHost.value ? '已下线' : myName.value))
const myName = ref('')
const viewerCount = ref(1)
const videos = ref([])
const curPath = ref('')
const curName = ref('')
const uploading = ref(false)
const needJoin = ref(true)
const mutedByPolicy = ref(false)
const joined = ref(false)
const localPaused = ref(false)
const hostPaused = ref(false)
const following = ref(false)
const audioMode = ref(localStorage.getItem('yl-audio') === '1')
const keyDialog = ref(false)
const fetchDialog = ref(false)
const fetchUrl = ref('')
const fetching = ref(false)
const fetchPct = ref(0)
let fetchTimer = null
const keyInput = ref(localStorage.getItem('yl-key') || '')
const videoTime = ref(0)
const duration = ref(0)
const lastNext = ref('')         // 服务端广播的下一片(自动连播用)

const KEY = 'yl-key'

let ws = null, reconnectTimer = null, hbTimer = null, driftTimer = null
let sendThrottle = 0, clockOffset = 0, lastState = null, applyLock = false
let lastMsgAt = 0                // 任何服务端消息都刷新, 用于假死看门狗
let graceTimer = null            // host_gone 60s 宽限
let recoverState = null          // 上线接管时待恢复的全局 state
let recoverPending = false       // host_up 已发, 等紧随的 state

function guestName() {
  let n = localStorage.getItem('yl-name')
  if (!n) {
    n = '观众-' + Math.random().toString(36).slice(2, 6)
    localStorage.setItem('yl-name', n)
  }
  return n
}

function displayName() {
  // host 连接带设备名(可在控制台 localStorage.setItem('yl-dev','手机') 自定义)
  if (localStorage.getItem(KEY)) return localStorage.getItem('yl-dev') || '网页端'
  return guestName()
}

function connect() {
  // 防重连循环叠加: 清掉待触发的重连, 并摘掉旧socket的onclose(它会再排一个定时器)
  clearTimeout(reconnectTimer)
  if (ws) { ws.onclose = null; try { ws.close() } catch (e) {} }
  const key = localStorage.getItem(KEY) || ''
  const proto = location.protocol === 'https:' ? 'wss' : 'ws'
  ws = new WebSocket(`${proto}://${location.host}/ws?key=${encodeURIComponent(key)}&name=${encodeURIComponent(displayName())}`)
  ws.onmessage = ev => {
    lastMsgAt = performance.now()
    const m = JSON.parse(ev.data)
    if (m.t === 'hello') {
      isHost.value = m.role === 'host'
      hostActive.value = isHost.value && !!m.active
      hostOnline.value = !!m.host_online
      myName.value = m.name
      hostAway.value = false
      clearTimeout(graceTimer)
      if (hostActive.value) {
        needJoin.value = false
        hostLeft.value = false
        if (m.state && m.state.v) takeOver(m.state)
      } else if (m.state && m.state.v) {
        hostLeft.value = false
        applyState(m.state, true)
      }
    } else if (m.t === 'state') {
      // 自己刚上线: 紧随的这条 state 用于接管恢复, 不再走跟随
      if (recoverPending) {
        recoverPending = false
        hostActive.value = true
        if (m.v) { takeOver(m); return }
      }
      applyState(m, false)
    } else if (m.t === 'count') {
      viewerCount.value = m.n
    } else if (m.t === 'pong') {
      clockOffset = m.sts - m.cts
    } else if (m.t === 'host_active') {
      hostOnline.value = true
      hostAway.value = false
      hostLeft.value = false
      clearTimeout(graceTimer)
      if (isHost.value && !hostActive.value) {
        // 自己上线: 等紧随的 state 恢复播放
        recoverPending = true
        needJoin.value = false
      }
    } else if (m.t === 'host_inactive') {
      if (isHost.value && hostActive.value) {
        hostActive.value = false
        const v = videoEl.value
        if (v) v.pause()
        localPaused.value = false
        ElMessage.info(`已在其他设备(${m.by || '新设备'})上线, 已转为观众视角`)
      }
    } else if (m.t === 'host_gone') {
      hostOnline.value = false
      if (hostActive.value) return
      // 宽限 60s: 继续播, 新 host 上线自动恢复; 超时暂停占位
      hostAway.value = true
      clearTimeout(graceTimer)
      graceTimer = setTimeout(() => {
        if (!hostOnline.value) {
          hostAway.value = false
          hostLeft.value = true
          const v = videoEl.value
          if (v) v.pause()
        }
      }, 60000)
    }
  }
  ws.onclose = () => { following.value = false; reconnectTimer = setTimeout(connect, 2000) }
  ws.onopen = () => { following.value = true; lastMsgAt = performance.now() }
}

function send(obj) { if (ws && ws.readyState === 1) ws.send(JSON.stringify(obj)) }

function nameOf(p) { return videos.value.find(f => f.path === p)?.name || p.split('/').pop() }

/** host 上线接管: 用全局 state 恢复选片/进度/播放态, 然后广播接管 */
function takeOver(s) {
  recoverState = s
  curPath.value = s.v
  curName.value = nameOf(s.v)
  needJoin.value = false
  hostLeft.value = false
  loadVideo(s)
}

function hostUp() { send({ t: 'host_up' }) }

function hostDown() {
  const v = videoEl.value
  if (v) v.pause()
  hostActive.value = false
  send({ t: 'host_down' })
}

function expectedPos(s, atPerf) {
  if (!s.playing) return s.pos
  const exp = s.pos + Math.max(0, (atPerf + clockOffset - s.srv_ts * 1000) / 1000)
  const v = videoEl.value
  // srv_ts 陈旧时 exp 会超出时长, 钳到结尾附近(钳回旧 pos 会表现为"跳回很久以前")
  if (v && v.duration && exp > v.duration - 1) return Math.max(0, v.duration - 1)
  return exp
}

function applyState(s, force) {
  if (hostActive.value) {
    if (s.v) { curPath.value = s.v; curName.value = nameOf(s.v) }
    return
  }
  if (!s.v) return
  // 兜底: 正常 state 到来即说明主持人活着, 防止 host_active 广播丢失后提示永久挂起
  if (hostLeft.value || hostAway.value) {
    hostLeft.value = false
    hostAway.value = false
    hostOnline.value = true
    clearTimeout(graceTimer)
  }
  lastState = s
  if (s.next) lastNext.value = s.next
  hostPaused.value = !s.playing
  if (s.v !== curPath.value || force) {
    curPath.value = s.v
    curName.value = nameOf(s.v)
    loadVideo(s)
  } else {
    chase(s)
  }
}

const SYNC_TOLERANCE = 8   // 秒: 弱网下容忍client稳定落后, 避免硬跳死循环

function chase(s) {
  const v = videoEl.value
  if (!v || !v.duration) return
  const exp = expectedPos(s, performance.now())
  if (Math.abs(v.currentTime - exp) > SYNC_TOLERANCE) safeSeek(exp)
  // ended 不拉起: 冻结 state 下重连对齐只发生一次, 不会循环重播片尾
  if (s.playing && v.paused && !localPaused.value && !v.ended) tryPlay(v)
  if (!s.playing && !v.paused) v.pause()
}

/** 播放被拒 → 降级静音自动播放(保画面同步) → 再不行等用户点击 */
function tryPlay(v) {
  const p = v.play()
  if (p && p.catch) p.catch(() => {
    v.muted = true
    v.play().then(() => { mutedByPolicy.value = true }).catch(() => { needJoin.value = true })
  })
}

function stageTap() {
  if (hostActive.value) return
  // 静音状态: 点击恢复声音(优先)
  if (mutedByPolicy.value) { unmute(); return }
  // 有声状态: 点击切换全屏
  toggleVideoFS()
}

function toggleVideoFS() {
  const v = videoEl.value
  if (!v) return
  if (document.fullscreenElement) { document.exitFullscreen(); return }
  if (v.webkitEnterFullscreen) v.webkitEnterFullscreen()      // iOS Safari
  else if (v.requestFullscreen) v.requestFullscreen()
}

function unmute() {
  const v = videoEl.value
  v.muted = false
  mutedByPolicy.value = false
  if (lastState && lastState.playing) tryPlay(v)
}

function mediaURL(p) {
  return (audioMode.value ? '/audio/' : '/media/') + encodeURI(p)
}

const audioPlaying = ref(false)
const audioSliderPos = ref(0)
const audioDragging = ref(false)
const audioVol = ref(Math.round(parseFloat(localStorage.getItem('yl-vol') || '1') * 100))

function applyVol(val) {
  const v = videoEl.value
  if (!v) return
  v.muted = false
  v.volume = Math.min(1, Math.max(0, val / 100))
  localStorage.setItem('yl-vol', String(v.volume))
}

watch(videoTime, t => {
  // 拖动期间不被 timeupdate 拉回, 松手后归位
  if (!audioDragging.value) audioSliderPos.value = t
})

function audioTogglePlay() {
  const v = videoEl.value
  if (!v) return
  if (v.paused) v.play().catch(() => {})
  else v.pause()
  setTimeout(hostSendState, 300)
}

function audioSeek(t) {
  audioDragging.value = false
  const v = videoEl.value
  if (!v) return
  v.currentTime = t
  setTimeout(hostSendState, 300)
}

function toggleAudio() {
  const v = videoEl.value
  audioMode.value = !audioMode.value
  localStorage.setItem('yl-audio', audioMode.value ? '1' : '0')
  if (!curPath.value) { applyLock = false; return }
  // 无缝衔接: 记住当前进度, 换源后跳回去
  const t = v.currentTime
  const playing = !v.paused
  loadedSrc = mediaURL(curPath.value)
  applyLock = true
  v.src = mediaURL(curPath.value)
  v.load()
  let settled = false
  const onMeta = () => {
    if (settled) return
    settled = true
    v.removeEventListener('loadedmetadata', onMeta)
    applyLock = false
    v.currentTime = Math.min(t, v.duration || t)
    if (playing && hostActive.value) v.play().catch(() => {})
    if (hostActive.value) setTimeout(hostSendState, 400)
  }
  v.addEventListener('loadedmetadata', onMeta)
  // 看门狗: 20s 没拿到元数据(音轨抽取中/缓存异常), 解锁防卡死
  setTimeout(() => {
    if (settled) return
    settled = true
    v.removeEventListener('loadedmetadata', onMeta)
    applyLock = false
    loadedSrc = ''
    ElMessage.warning('音轨准备中或缓存异常, 请稍后再试')
  }, 20000)
}

let loadedSrc = ''   // 已加载的媒体 URL, 防止重复设置 src 导致重缓冲

/** takeOver 恢复播放(在元数据就绪后执行) */
function recoverInMeta(v) {
  const rs = recoverState
  recoverState = null
  const t = Math.max(0, Math.min(rs.pos || 0, (v.duration || 0) - 0.5))
  safeSeek(t)
  if (rs.playing) { v.play().catch(() => tryPlay(v)) }
  else { v.pause() }
  setTimeout(hostSendState, 500)
}

function loadVideo(s) {
  const v = videoEl.value
  if (!v) return
  const url = mediaURL(s.v)
  // 同源且元数据已就绪: 只追进度不重载(任何路径重复触发都安全)
  if (loadedSrc === url && v.readyState > 0) {
    if (recoverState && recoverState.v === s.v) { recoverInMeta(v); return }
    const start = Math.max(0, Math.min(expectedPos(s, performance.now()), (v.duration || 0) - 0.5))
    safeSeek(start)
    if (s.playing) {
      if (needJoin.value) return
      tryPlay(v)
    } else {
      v.pause()
    }
    return
  }
  let attempts = 0
  const tryLoad = () => {
    if (curPath.value !== s.v) return  // 期间又切了片, 本次加载作废
    loadedSrc = url
    applyLock = true
    v.src = url
    v.load()
    // 换源瞬间先归零
    videoTime.value = 0
    audioSliderPos.value = 0
    const onMeta = () => {
      v.removeEventListener('loadedmetadata', onMeta)
      applyLock = false
      duration.value = v.duration || 0
      if (recoverState && recoverState.v === s.v) { recoverInMeta(v); return }
      const start = Math.max(0, Math.min(expectedPos(s, performance.now()), (v.duration || 0) - 0.5))
      safeSeek(start)
      if (s.playing) {
        if (needJoin.value) return
        tryPlay(v)
      } else {
        v.pause()
      }
    }
    v.addEventListener('loadedmetadata', onMeta)
    attempts++
    // 看门狗: 25秒没拿到元数据(多半服务器在抽音轨), 自动重试
    setTimeout(() => {
      v.removeEventListener('loadedmetadata', onMeta)
      if (!v.duration && attempts < 4 && curPath.value === s.v) {
        console.warn('[yurilive] 加载超时, 重试', attempts)
        tryLoad()
      } else {
        applyLock = false
      }
    }, 25000)
  }
  tryLoad()
}

function safeSeek(t) {
  const v = videoEl.value
  if (!v) return
  applyLock = true
  v.currentTime = t
  setTimeout(() => { applyLock = false }, 300)
}

function hostSendState() {
  const v = videoEl.value
  if (!hostActive.value || !v || !curPath.value) return
  send({ t: 'state', v: curPath.value, playing: !v.paused, pos: v.currentTime })
}
function throttledSend() {
  const now = performance.now()
  if (now - sendThrottle < 3000) return
  sendThrottle = now
  hostSendState()
}

/** 分片连播: 服务端广播的 next 优先, 本地同规则兜底(排除 _merged) */
function nextOfLocal(p) {
  if (!p) return ''
  const list = videos.value
    .filter(f => !f.name.includes('_merged'))
    .slice()
    .sort((a, b) => (a.path < b.path ? -1 : a.path > b.path ? 1 : 0))
  const i = list.findIndex(f => f.path === p)
  if (i >= 0) return i + 1 < list.length ? list[i + 1].path : ''
  for (const f of list) if (f.path > p) return f.path
  return ''
}

function onEnded() {
  if (!hostActive.value) return
  const next = lastNext.value || nextOfLocal(curPath.value)
  if (next) {
    ElMessage.info('本分片结束, 自动切换下一片')
    onSelectVideo(next, true)
  } else {
    hostSendState()   // 已是 paused → 广播 playing:false, 全部停止
  }
}

function onSelectVideo(p, autoplay = false) {
  if (!hostActive.value) return
  curPath.value = p
  curName.value = nameOf(p)
  const v = videoEl.value
  loadedSrc = mediaURL(p)
  applyLock = true
  v.src = mediaURL(p)
  v.load()
  // 换源瞬间先归零: timeupdate 要等播放后才触发,旧片结尾会残留在进度条上
  videoTime.value = 0
  audioSliderPos.value = 0
  const onMeta = () => {
    v.removeEventListener('loadedmetadata', onMeta)
    applyLock = false
    v.currentTime = 0
    if (autoplay) { v.play().catch(() => { tryPlay(v) }) }
    else { v.pause() }
    setTimeout(hostSendState, 300)
  }
  v.addEventListener('loadedmetadata', onMeta)
}

function syncNow() { hostSendState(); ElMessage.success('已同步给所有人') }

function bindHostEvents() {
  const v = videoEl.value
  v.addEventListener('play', () => { if (!applyLock) hostSendState() })
  v.addEventListener('pause', () => { if (!applyLock) hostSendState() })
  v.addEventListener('seeked', () => { if (!applyLock) hostSendState() })
  v.addEventListener('ended', () => { onEnded() })
  v.addEventListener('timeupdate', () => {
    videoTime.value = v.currentTime
    audioPlaying.value = !v.paused
    if (hostActive.value) throttledSend()
  })
  v.addEventListener('play', () => { audioPlaying.value = true })
  v.addEventListener('pause', () => { audioPlaying.value = false })
  v.addEventListener('seeked', () => {
    if (hostActive.value || applyLock || !lastState) return
    const exp = expectedPos(lastState, performance.now())
    if (Math.abs(v.currentTime - exp) > SYNC_TOLERANCE) safeSeek(exp)
  })
  v.addEventListener('loadedmetadata', () => { duration.value = v.duration || 0 })
  v.addEventListener('error', () => {
    // 媒体加载失败(音轨未就绪/缓存损坏): 解锁并清空标记, 让重试路径能重新加载
    if (!v.src) return
    console.warn('[yurilive] 媒体加载失败:', v.src)
    applyLock = false
    loadedSrc = ''
  })
}

function toggleFollow() {
  const v = videoEl.value
  localPaused.value = !localPaused.value
  if (localPaused.value) {
    if (v) v.pause()
  } else if (lastState) {
    chase(lastState)
    if (lastState.playing && v && v.paused) tryPlay(v)
  }
}

function join() {
  if (hostLeft.value) return
  needJoin.value = false
  joined.value = true
  localPaused.value = false
  const v = videoEl.value
  if (lastState && lastState.v) {
    if (!v.src || curPath.value !== lastState.v) loadVideo(lastState)
    else {
      chase(lastState)
      if (lastState.playing && v.paused) tryPlay(v)
    }
  }
}

async function doUpload(opt) {
  uploading.value = true
  try {
    const fd = new FormData()
    fd.append('file', opt.file)
    const res = await fetch('/api/upload', {
      method: 'POST',
      headers: { 'X-Host-Key': localStorage.getItem(KEY) || '' },
      body: fd,
    })
    const data = await res.json()
    if (!res.ok) { ElMessage.error(`上传失败：${data.error}`); opt.onError(); return }
    ElMessage.success(`已上传：${data.name}`)
    opt.onSuccess(data)
    await refreshVideos()
    if (hostActive.value) onSelectVideo(data.path)
  } catch (e) {
    ElMessage.error(`上传失败：${e}`)
    opt.onError(e)
  } finally { uploading.value = false }
}

async function doFetch() {
  if (!fetchUrl.value.trim()) return
  const res = await fetch('/api/fetch', {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
      'X-Host-Key': localStorage.getItem(KEY) || '',
    },
    body: JSON.stringify({ url: fetchUrl.value.trim() }),
  })
  const data = await res.json()
  if (!res.ok) { ElMessage.error(`下载失败：${data.error}`); return }
  fetchDialog.value = false
  fetchUrl.value = ''
  // 后台任务: 轮询进度直到完成
  fetching.value = true
  fetchPct.value = 0
  clearInterval(fetchTimer)
  const job = data.job
  fetchTimer = setInterval(async () => {
    try {
      const r = await fetch(`/api/fetch/${job}`)
      const d = await r.json()
      fetchPct.value = Math.floor(d.pct || 0)
      if (d.status === 'done') {
        clearInterval(fetchTimer); fetching.value = false
        ElMessage.success(`已下载：${d.name}`)
        await refreshVideos()
        if (hostActive.value) onSelectVideo(d.path)
      } else if (d.status === 'failed') {
        clearInterval(fetchTimer); fetching.value = false
        ElMessage.error(`下载失败：${d.msg}`)
      }
    } catch (e) { /* 轮询暂时失败,下轮再试 */ }
  }, 1500)
}

async function refreshVideos() {
  const res = await fetch('/api/videos')
  const data = await res.json()
  videos.value = data.files
  if (!hostActive.value && !curPath.value && data.state && data.state.v) {
    // 直接走状态机加载, 不手动设 curPath(那条路径不会触发 src 赋值)
    applyState(Object.assign({}, data.state), true)
  }
}

function onKey(e) {
  if (e.key === ' ' && hostActive.value) {
    e.preventDefault()
    const v = videoEl.value
    if (v.paused) v.play(); else v.pause()
  }
}

function fmtClock(s) {
  if (!isFinite(s)) return '--:--'
  const p = n => String(n).padStart(2, '0')
  const h = Math.floor(s / 3600)
  return h > 0
    ? p(h) + ':' + p(Math.floor(s / 60) % 60) + ':' + p(Math.floor(s % 60))
    : p(Math.floor(s / 60)) + ':' + p(Math.floor(s % 60))
}

function applyKey() {
  if (!keyInput.value.trim()) return
  localStorage.setItem(KEY, keyInput.value.trim())
  keyDialog.value = false
  ElMessage.info('正在以主持人身份重连…')
  connect()
}

async function logoutHost() {
  try {
    await ElMessageBox.confirm('退出后将以观众身份继续观看, 需要重新输入密码才能恢复主持。确定退出？', '退出主持', {
      type: 'warning', confirmButtonText: '退出', cancelButtonText: '取消',
    })
  } catch { return }
  localStorage.removeItem(KEY)
  keyInput.value = ''
  ElMessage.info('已退出主持, 正在以观众身份重连…')
  connect()
}

onMounted(() => {
  connect()
  if (videoEl.value) videoEl.value.volume = parseFloat(localStorage.getItem('yl-vol') || '1')
  bindHostEvents()
  refreshVideos()
  hbTimer = setInterval(() => { send({ t: 'ping', cts: performance.now() }) }, 15000)
  driftTimer = setInterval(() => {
    // 假死看门狗: 35s(=hb 25s × 1.5)无任何消息 → 主动重连
    if (performance.now() - lastMsgAt > 35000) {
      console.warn('[yurilive] 连接疑似假死, 主动重连')
      if (ws) { ws.onclose = null; try { ws.close() } catch (e) {} }
      connect()
      lastMsgAt = performance.now()
      return
    }
    if (hostActive.value || !lastState || !joined.value || needJoin.value) return
    const v = videoEl.value
    if (!v || !v.duration) return
    // 进度对齐
    const exp = expectedPos(lastState, performance.now())
    if (Math.abs(v.currentTime - exp) > SYNC_TOLERANCE) safeSeek(exp)
    // 暂停对齐: host 暂停时, 任何途径的本地播放都会被按回去
    if (!lastState.playing && !v.paused) v.pause()
    // 本地暂停: 用户自己按的暂停, 任何途径的播放都按回去
    if (localPaused.value && !v.paused) v.pause()
    // 策略静音持续提醒
    if (v.muted && !mutedByPolicy.value) mutedByPolicy.value = true
  }, 5000)
  window.addEventListener('keydown', onKey)
  // bfcache(前进后退缓存)恢复: JS状态不可信,整页重走来保证状态机一致
  window.addEventListener('pageshow', onPageShow)
})

function onPageShow(e) {
  if (e.persisted) location.reload()
}

onUnmounted(() => {
  clearTimeout(reconnectTimer)
  clearTimeout(graceTimer)
  clearInterval(fetchTimer)
  clearInterval(hbTimer)
  clearInterval(driftTimer)
  window.removeEventListener('keydown', onKey)
  window.removeEventListener('pageshow', onPageShow)
  if (ws) ws.close()
})
</script>

<style>
:root {
  --yl-accent: #ef4c7e;
  --yl-bg: #f5f4f1;
  --yl-card: #ffffff;
  --yl-text: #26221e;
  --yl-dim: #8f887e;
  --yl-line: rgba(38, 34, 30, .1);
  --el-color-primary: #ef4c7e;
  --el-color-primary-light-3: #f47a9e;
  --el-color-primary-light-5: #f8a6bf;
  --el-color-primary-light-7: #fbcadb;
  --el-color-primary-light-8: #fdd9e5;
  --el-color-primary-light-9: #fdeef3;
  --el-color-primary-dark-2: #d63a6a;
}
* { box-sizing: border-box; }
html, body { margin: 0; min-height: 100%; background: var(--yl-bg); }
body {
  font-family: "Noto Sans SC", "PingFang SC", "Microsoft YaHei", sans-serif;
  color: var(--yl-text);
  -webkit-font-smoothing: antialiased;
}
button { font-family: inherit; }
</style>
<style scoped>
.cinema {
  min-height: 100vh;
  display: flex;
  flex-direction: column;
  background: var(--yl-bg);
}

.hd {
  display: flex; align-items: baseline; justify-content: space-between;
  width: min(1060px, 94vw); margin: 0 auto; padding: 26px 4px 18px;
}
.logo {
  font-family: "Noto Serif SC", serif; font-weight: 900; font-size: 26px;
  letter-spacing: .04em; color: var(--yl-text);
}
.logo::after { content: ""; display: inline-block; width: 8px; height: 8px;
  border-radius: 50%; background: var(--yl-accent); margin-left: 6px; }
.tagline { margin-left: 12px; font-size: 12px; letter-spacing: .35em; color: var(--yl-dim); }
.hd-right { display: flex; align-items: center; gap: 12px; }
.badge {
  font-size: 12px; padding: 3px 12px; border-radius: 999px;
  border: 1px solid var(--yl-line); color: var(--yl-text); background: var(--yl-card);
}
.badge.host { background: var(--yl-accent); color: #fff; border-color: transparent; font-weight: 700; }
.badge.off { color: var(--yl-dim); border-style: dashed; }
.viewers { font-size: 12px; color: var(--yl-dim); display: flex; align-items: center; gap: 6px; }
.viewers i { width: 6px; height: 6px; border-radius: 50%; background: #3fbf6b; }

.btn { cursor: pointer; border-radius: 9px; border: 1px solid transparent; padding: 9px 18px; font-size: 13px; transition: all .15s; background: var(--yl-card); }
.btn.primary { background: var(--yl-accent); color: #fff; font-weight: 700; }
.btn.primary:hover { filter: brightness(1.06); }
.btn.ghost { background: var(--yl-card); color: var(--yl-text); border-color: var(--yl-line); }
.btn.ghost:hover { border-color: var(--yl-accent); color: var(--yl-accent); }
.btn.sm { padding: 5px 12px; font-size: 12px; }
.btn.lg { padding: 13px 34px; font-size: 15px; }
.btn:disabled { opacity: .5; cursor: default; }

.main { width: min(1060px, 94vw); margin: 0 auto; padding-bottom: 40px; flex: 1; }
.stage {
  position: relative; width: 100%; aspect-ratio: 16 / 9;
  background: #000; border-radius: 14px; overflow: hidden;
  border: 1px solid var(--yl-line);
  box-shadow: 0 20px 50px -18px rgba(38, 34, 30, .18);
}
.screen { width: 100%; height: 100%; object-fit: contain; display: block; background: #000; }
.screen.guest { pointer-events: none; }

.mask {
  position: absolute; inset: 0; z-index: 10; cursor: pointer;
  display: flex; align-items: center; justify-content: center;
  background: rgba(20, 16, 14, .72); backdrop-filter: blur(3px);
}
.mask-card { text-align: center; padding: 20px; max-width: 100%; }
.mask-title { font-family: "Noto Serif SC", serif; font-weight: 900; font-size: 26px; color: #fff; }
.mask-sub { margin: 10px 0 22px; font-size: 13px; color: rgba(255,255,255,.65); max-width: 74vw;
            overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.mask-hint { margin-top: 14px; font-size: 11px; color: rgba(255,255,255,.5); }
.mute-pill {
  position: absolute; left: 50%; bottom: 22px; transform: translateX(-50%);
  display: flex; align-items: center; gap: 9px; z-index: 9; cursor: pointer;
  background: rgba(20, 16, 12, .9); border: 1px solid rgba(239, 76, 126, .5);
  color: #ffd2e0; font-size: 14px; font-weight: 500;
  padding: 11px 22px; border-radius: 999px;
  box-shadow: 0 4px 18px rgba(0,0,0,.45);
}
.mute-pill .dot { width: 7px; height: 7px; border-radius: 50%; background: var(--yl-accent); animation: pulse 1.4s infinite; }
@keyframes pulse { 50% { opacity: .3; } }

.away-bar {
  margin-top: 10px; display: flex; align-items: center; gap: 8px;
  font-size: 12px; color: #8a6d1d; background: #fdf6e0;
  border: 1px solid #ecdfae; padding: 8px 14px; border-radius: 9px;
}
.away-bar .dot { width: 7px; height: 7px; border-radius: 50%; background: #d9a441; animation: pulse 1.4s infinite; flex: none; }

.fetch-tip { margin-top: 10px; font-size: 12px; color: var(--yl-dim); }

.audio-card {
  position: absolute; inset: 0; z-index: 4;
  display: flex; flex-direction: column; align-items: center; justify-content: center; gap: 14px;
  background: linear-gradient(160deg, #1c1420, #2a1a24 55%, #1c1420);
  pointer-events: none;
}
.eq { display: flex; align-items: flex-end; gap: 6px; height: 46px; }
.eq i {
  width: 7px; border-radius: 4px; background: var(--yl-accent);
  animation: eqbar 1s ease-in-out infinite;
}
.eq i:nth-child(1) { animation-delay: 0s; }
.eq i:nth-child(2) { animation-delay: .18s; }
.eq i:nth-child(3) { animation-delay: .36s; }
.eq i:nth-child(4) { animation-delay: .54s; }
.eq i:nth-child(5) { animation-delay: .72s; }
@keyframes eqbar { 0%, 100% { height: 14px; opacity: .65; } 50% { height: 46px; opacity: 1; } }
.audio-name { font-size: 17px; font-weight: 700; color: #fff; max-width: 80%;
              overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.audio-sub { font-size: 12px; color: rgba(255,255,255,.55); }
.audio-ctrl {
  pointer-events: auto;
  display: flex; align-items: center; gap: 14px;
  width: min(560px, 82%); margin-top: 10px;
}
.audio-seek { flex: 1; }
.audio-time { font-size: 12px; color: rgba(255,255,255,.7); font-variant-numeric: tabular-nums; white-space: nowrap; }
.audio-vol { width: 110px; flex: none; }
@media (prefers-reduced-motion: reduce) { .eq i { animation: none; height: 30px; } }

.dock { margin-top: 14px; }
.ctrl-row { display: flex; align-items: center; gap: 10px; flex-wrap: wrap; }
.pick { width: 300px; }
.spacer { flex: 1; }
.now { display: flex; align-items: baseline; gap: 10px; min-width: 0; }
.now-label { font-size: 11px; letter-spacing: .25em; color: var(--yl-dim); flex: none; }
.now-title { font-size: 14px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.follow { display: flex; align-items: center; gap: 7px; font-size: 12px; color: #3fbf6b; flex: none; }
.follow i { width: 7px; height: 7px; border-radius: 50%; background: #3fbf6b; animation: pulse 1.4s infinite; }
.follow.off { color: #d05555; }
.follow.off i { background: #d05555; animation: none; }
.follow.paused { color: #d9a441; }
.follow.paused i { background: #d9a441; }

@media (max-width: 768px) {
  .hd { width: 100%; padding: 14px 16px 10px; }
  .logo { font-size: 20px; }
  .tagline { display: none; }
  .main { width: 100%; padding-bottom: calc(16px + env(safe-area-inset-bottom, 0px)); }
  .stage { border-radius: 0; border-left: none; border-right: none; }
  .dock { padding: 0 16px; }
  .ctrl-row { gap: 8px; }
  .pick { width: 100%; order: -1; }
  .mask-title { font-size: 21px; }
}
@media (prefers-reduced-motion: reduce) {
  .viewers i, .follow i, .mute-pill .dot, .away-bar .dot { animation: none; }
}
</style>
