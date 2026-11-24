<template>
  <div ref="pageEl" class="cinema">
    <header class="hd">
      <div class="hd-brand">
        <span class="logo">YuriLive</span>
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
               preload="auto"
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
                       @change="onPickFromLibrary">
              <el-option v-for="f in videos" :key="f.path" :label="f.name" :value="f.path" />
            </el-select>
            <div class="qwrap">
              <button class="btn ghost" @click.stop="toggleQueue">
                播放列表<span v-if="queue.length" class="qnum">{{ queue.length }}</span>
              </button>
              <transition name="qpop">
                <div v-show="queueShow" class="qpanel" @click.stop>
                  <div class="qpanel-head">
                    <span class="qp-title">播放列表</span>
                    <span class="qp-count">{{ queue.length }} 首</span>
                    <button v-if="hostActive && queue.length" class="qdel" @click="clearQueue">清空</button>
                  </div>
                  <ul class="qlist" @dragover="onListDragOver">
                    <li v-for="(item, i) in queue" :key="item" :class="{ cur: item === curPath }"
                        :draggable="hostActive"
                        @dragstart="onDragStart(i)" @dragover.prevent @drop.prevent="onDrop(i)">
                      <button v-if="hostActive && item !== curPath" class="qnext" title="下一首播放"
                              @click.stop="playNext(i)">↑</button>
                      <span class="idx">{{ i + 1 }}</span>
                      <span class="qname" @click="hostActive && playQueueItem(item)">{{ nameOf(item) }}</span>
                      <span v-if="item === curPath" class="now-badge">播放中</span>
                      <button v-if="hostActive" class="qdel" title="移除" @click.stop="removeQueueItem(i)">✕</button>
                    </li>
                    <li v-if="!queue.length" class="qempty">从资源列表点一首歌开始<br>列表将按字典序生成并循环</li>
                  </ul>
                </div>
              </transition>
            </div>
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
import { computed, nextTick, onMounted, onUnmounted, ref, watch } from 'vue'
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
const queue = ref([])            // 播放队列(host 点歌自动生成, 循环, host 消失即清空)
const queueShow = ref(false)     // 播放列表面板(hover 弹出)
let dragIdx = -1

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
      queue.value = m.queue || []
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
    } else if (m.t === 'queue') {
      queue.value = m.items || []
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
  // 本机正在播放且与快照不一致时: 服务端 state 是切换前的旧值(A 已切 B 但还没上报),
  // 不能用它覆盖本机——否则选片被拉回 A、B 播完又从 A 算出 B 死循环。
  // 反过来把本机真实状态推给服务端纠正。
  const v = videoEl.value
  const localBusy = !!curPath.value && !!(v && (v.src || loadedSrc))
  if (localBusy && s.v !== curPath.value) {
    console.warn('[yurilive] 接管时忽略过期 state:', s.v, '本机实际:', curPath.value)
    setTimeout(hostSendState, 500)
    return
  }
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

const preloads = new Map()   // path -> Audio, 预载下一首的缓冲
function preloadNext(p) {
  if (!p || preloads.has(p)) return
  const a = new Audio()
  a.preload = 'auto'
  a.src = mediaURL(p)
  preloads.set(p, a)
  if (preloads.size > 3) {   // 最多预载 3 首
    const first = preloads.keys().next().value
    preloads.get(first).src = ''
    preloads.delete(first)
  }
}

function applyState(s, force) {
  if (hostActive.value) {
    // host 分支收到的 state 全是自己上报的回声。回声与本地不一致只可能是
    // 旧快照(pause 先于 ended 广播的 v=A), 以本地为准并反推纠正, 防止选片被拉回上一首
    if (s.v) {
      const v = videoEl.value
      const localBusy = !!curPath.value && !!(v && (v.src || loadedSrc))
      if (localBusy && s.v !== curPath.value) {
        console.warn('[yurilive] 忽略过期回声:', s.v, '本机实际:', curPath.value)
        setTimeout(hostSendState, 300)
      } else {
        curPath.value = s.v
        curName.value = nameOf(s.v)
      }
      if (s.next) lastNext.value = s.next
    }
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
  if (s.next) {
    lastNext.value = s.next
    if (s.playing) preloadNext(s.next)   // 播放中才预载, 暂停/终止不浪费流量
  }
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

/** 缓冲足够才出声: 元数据就绪即播会在开头缓冲耗尽处微停顿(stall),
 *  等 canplay(浏览器判定可不间断播放)再播; 1.5s 兜底防 canplay 不来卡死 */
function tryPlay(v) {
  const start = () => {
    const p = v.play()
    if (p && p.catch) p.catch(() => {
      v.muted = true
      v.play().then(() => { mutedByPolicy.value = true }).catch(() => { needJoin.value = true })
    })
  }
  if (v.readyState >= 3) { start(); return }
  const onCan = () => { v.removeEventListener('canplay', onCan); start() }
  v.addEventListener('canplay', onCan)
  setTimeout(() => {
    v.removeEventListener('canplay', onCan)
    if (v.paused) start()
  }, 1500)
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

/** 队列语义: null=不在队列(走字典序), 否则=队列下一个(末尾回队头, 循环) */
function nextInQueue(p) {
  const i = queue.value.indexOf(p)
  if (i < 0 || !queue.value.length) return null
  return queue.value[(i + 1) % queue.value.length]
}

function onEnded() {
  if (!hostActive.value) return
  const qn = nextInQueue(curPath.value)
  if (qn !== null) {
    // 队列模式(含单曲循环): 直接切, 循环无终点
    onSelectVideo(qn, true)
    return
  }
  const next = nextOfLocal(curPath.value) || lastNext.value
  if (next && next !== curPath.value) {
    ElMessage.info('自动播放下一首')
    onSelectVideo(next, true)
  } else {
    hostSendState()
  }
}

// ---------- 播放队列: 点歌生成, 循环语义, host 消失服务端即清空 ----------
function sendQueue(items) { send({ t: 'queue', items }) }

/** 点资源 → 整个列表按字典序、以所点项开头旋转, 之后循环播放 */
function buildQueueFrom(p) {
  const list = videos.value
    .filter(f => !f.name.includes('_merged'))
    .slice()
    .sort((a, b) => (a.path < b.path ? -1 : a.path > b.path ? 1 : 0))
  const i = list.findIndex(f => f.path === p)
  const rotated = i >= 0 ? [...list.slice(i), ...list.slice(0, i)] : list
  return rotated.map(f => f.path)
}

/** 资源列表点歌: 播放 + 生成循环队列 */
function onPickFromLibrary(p) {
  if (hostActive.value) sendQueue(buildQueueFrom(p))
  onSelectVideo(p)
}

function toggleQueue() { queueShow.value = !queueShow.value }
function closeQueuePanel() { queueShow.value = false }
watch(queueShow, s => {
  // 点击面板外任意处关闭
  if (s) document.addEventListener('click', closeQueuePanel)
  else document.removeEventListener('click', closeQueuePanel)
})
watch(queueShow, async s => {
  if (!s) return
  await nextTick()
  const el = document.querySelector('.qlist .cur')
  if (el) el.scrollIntoView({ block: 'center' })
})

function removeQueueItem(i) { sendQueue(queue.value.filter((_, x) => x !== i)) }
function clearQueue() { sendQueue([]) }
function playQueueItem(p) { if (hostActive.value) onSelectVideo(p, true) }
function onDragStart(i) { dragIdx = i }
function onDrop(i) {
  if (!hostActive.value || dragIdx < 0 || dragIdx === i) { dragIdx = -1; return }
  const items = queue.value.slice()
  const [moved] = items.splice(dragIdx, 1)
  items.splice(i, 0, moved)
  dragIdx = -1
  sendQueue(items)
}

/** 下一首播放: 把第 i 项移到"正在播放"的下一位置, 免去长距离拖拽 */
function playNext(i) {
  if (!hostActive.value) return
  const items = queue.value.slice()
  const curIdx = items.indexOf(curPath.value)
  const [moved] = items.splice(i, 1)
  const insertAt = curIdx < 0 ? 0 : (i < curIdx ? curIdx : curIdx + 1)
  items.splice(insertAt, 0, moved)
  sendQueue(items)
}

/** 拖拽中滚轮代理: 拖到列表上下边缘 36px 区域时自动滚动(原生 DnD 期间滚轮被浏览器禁用) */
function onListDragOver(e) {
  const ul = e.currentTarget
  const rect = ul.getBoundingClientRect()
  const y = e.clientY - rect.top
  const zone = 36
  if (y < zone) ul.scrollTop -= 10
  else if (y > rect.height - zone) ul.scrollTop += 10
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
    if (v.currentTime !== 0) v.currentTime = 0   // 已是 0 就别动, 多余 seek 会造成微停顿
    if (autoplay) { tryPlay(v) }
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

/* ---------- 播放列表(hover 弹出, 网易云式) ---------- */
.qwrap { position: relative; display: inline-block; }
.qnum {
  display: inline-block; margin-left: 6px; min-width: 18px; padding: 0 5px;
  font-size: 11px; line-height: 16px; text-align: center;
  background: var(--yl-accent); color: #fff; border-radius: 999px;
}
.qpanel {
  position: absolute; left: 0; bottom: calc(100% + 10px); z-index: 30;
  width: min(360px, 88vw); max-height: min(430px, 62vh);
  display: flex; flex-direction: column;
  background: var(--yl-card); border: 1px solid var(--yl-line); border-radius: 14px;
  box-shadow: 0 18px 50px -12px rgba(38, 34, 30, .28);
  padding: 12px 10px 10px;
}
.qpop-enter-active, .qpop-leave-active { transition: opacity .16s ease, transform .16s ease; }
.qpop-enter-from, .qpop-leave-to { opacity: 0; transform: translateY(8px); }
.qpanel-head {
  display: flex; align-items: center; gap: 8px;
  padding: 0 8px 10px; border-bottom: 1px solid var(--yl-line);
}
.qp-title { font-size: 13px; font-weight: 700; letter-spacing: .04em; }
.qp-count { font-size: 11px; color: var(--yl-dim); flex: 1; }
.qlist { list-style: none; margin: 6px 0 0; padding: 0; overflow-y: auto; flex: 1; }
.qlist li {
  display: flex; align-items: center; gap: 10px;
  padding: 8px 10px; border-radius: 9px; font-size: 13px; color: var(--yl-text);
  border-left: 3px solid transparent; transition: background .12s;
}
.qlist li:hover { background: var(--yl-bg); }
.qlist li[draggable="true"] { cursor: grab; }
.qlist li[draggable="true"]:active { cursor: grabbing; }
.qlist li.cur { background: #fdeef3; border-left-color: var(--yl-accent); }
.qlist li.cur .qname { color: var(--yl-accent); font-weight: 700; }
.qlist li.qempty {
  display: block; text-align: center; color: var(--yl-dim);
  font-size: 12px; line-height: 1.8; padding: 26px 10px; cursor: default;
}
.qnext {
  flex: none; width: 22px; height: 22px; padding: 0; line-height: 1;
  border: none; border-radius: 6px; background: none;
  color: var(--yl-dim); font-size: 13px; cursor: pointer;
}
.qnext:hover { color: var(--yl-accent); background: #fdeef3; }
.idx { font-size: 11px; color: var(--yl-dim); width: 18px; text-align: right; flex: none; }
.qname {
  flex: 1; min-width: 0; cursor: pointer;
  overflow: hidden; text-overflow: ellipsis; white-space: nowrap;
}
.now-badge {
  flex: none; font-size: 10px; color: var(--yl-accent);
  border: 1px solid currentColor; border-radius: 999px; padding: 1px 8px;
}
.qdel {
  flex: none; border: none; background: none; cursor: pointer;
  color: var(--yl-dim); font-size: 12px; padding: 2px 6px; border-radius: 6px;
}
.qdel:hover { color: #d05555; background: #fdeeee; }

@media (max-width: 768px) {
  .hd { width: 100%; padding: 14px 16px 10px; }
  .logo { font-size: 20px; }
  .main { width: 100%; padding-bottom: calc(16px + env(safe-area-inset-bottom, 0px)); }
  .stage { border-radius: 0; border-left: none; border-right: none; }
  .dock { padding: 0 16px; }
  .ctrl-row { gap: 8px; }
  .pick { width: 100%; order: -1; }
  .qpanel { position: fixed; right: 12px; left: 12px; bottom: 76px; width: auto; max-height: 56vh; }
  .mask-title { font-size: 21px; }
}
@media (prefers-reduced-motion: reduce) {
  .viewers i, .follow i, .mute-pill .dot, .away-bar .dot { animation: none; }
}
</style>
