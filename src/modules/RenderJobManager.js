import eventBus from '../core/EventBus.js'
import { EVENTS } from '../config/constants.js'
import { IS_INTERNET_MODE } from '../config/serviceEndpoints.js'
import renderApi from '../api/RenderApi.js'
import renderCache from './RenderCache.js'
import phraseStore from '../core/PhraseStore.js'
import phonemeTimingStore from './PhonemeTimingStore.js'

const M = '[渲染管理]'

// 心跳间隔（ms）：Internet 模式下放宽至 15s，Local 模式保持 5s。
const HEARTBEAT_INTERVAL_MS = IS_INTERNET_MODE ? 15_000 : 5_000
const POLL_INTERVAL_QUEUED_MS = 3_000
const POLL_INTERVAL_PREPARING_MS = 1_200
const POLL_INTERVAL_RENDERING_MS = 900
const POLL_INTERVAL_LOCAL_MS = 500
const HIDDEN_BACKOFF_MULTIPLIER = 3
const MAX_POLL_INTERVAL_MS = 15_000
const MAX_CONCURRENT_PHRASE_DOWNLOADS = IS_INTERNET_MODE ? 4 : 8

class RenderJobManager {
  constructor() {
    this._pollingTimer = null
    this._knownCompleted = new Set()
    this._downloadsInFlight = new Map()
    this._downloadQueue = []
    this._interactiveEditBlocks = new Map()
    this._nextInteractiveEditBlockId = 1
    this._jobStatus = null
    this._rebuilt = false
    this._pitchLoaded = false
    this._skipAudioDownload = false
    this._generation = 0
    this._pollInFlight = false
    // 心跳定时器：submitMidi 启动，reset / 404 响应 / 进入终态时停掉。
    // 同一时刻只有一个 heartbeat 在飞；in-flight 标志避免网络卡时堆积。
    this._heartbeatTimer = null
    this._heartbeatInFlight = false
    this._heartbeatJobId = null
    this._eventSource = null
    this._reconnectTimer = null
    this._pollingActive = false
  }

  setSkipAudioDownload(skip) {
    this._skipAudioDownload = Boolean(skip)
  }

  async submitMidi(midiFile, singerId, language, options = {}) {
    phonemeTimingStore.clear()
    const generation = ++this._generation
    const previousJobId = phraseStore.getJobId()
    const previousMidi = phraseStore.getMidiFile()
    const isCurrent = () => generation === this._generation
      && previousJobId === phraseStore.getJobId() && previousMidi === phraseStore.getMidiFile()
    let result
    try {
      result = await renderApi.submitJob(midiFile, singerId, language, options)
    } catch (error) {
      if (!isCurrent()) return
      throw error
    }
    const jobId = result?.jobId
    if (!isCurrent()) {
      if (jobId && jobId !== phraseStore.getJobId()) {
        try { await renderApi.deleteJob(jobId) } catch (error) {
          console.warn(`${M} 清理过期任务失败`, error)
        }
      }
      return
    }
    if (!jobId) throw new Error('合成任务未返回任务编号')
    phraseStore.setJobId(jobId)
    this._jobStatus = null
    this._knownCompleted.clear()
    this._downloadsInFlight.clear()
    this._downloadQueue = []
    this._interactiveEditBlocks.clear()
    this._rebuilt = false
    this._pitchLoaded = false
    this._startPolling()
    this._startHeartbeat(jobId)
    eventBus.emit(EVENTS.JOB_SUBMITTED, { jobId })
    console.log(`${M} 提交任务 | jobId=${jobId}`)
  }

  restoreExistingJob(jobId, phrases) {
    if (!jobId || !phrases?.length) return
    phraseStore.setJobId(jobId)
    this._rebuilt = true
    this._pitchLoaded = true
    this._fetchPhonemeTimings()
  }

  prioritize(phraseIndex) {
    const jobId = phraseStore.getJobId()
    if (!jobId) return
    renderApi.setPriority(jobId, phraseIndex)
  }

  stopPolling() {
    this._pollingActive = false
    if (this._pollingTimer) clearTimeout(this._pollingTimer)
    this._pollingTimer = null
    this._closeEventSource()
    // 所有"停止轮询"的触发点都对应 job 已进入终态或被废弃，心跳也就失去意义。
    // restartForEdit 场景走 _startPolling（内部先 clear 旧 timer）不经过这里，
    // 所以心跳不会被误停。
    this._stopHeartbeat()
  }

  getStatus() {
    if (!this._jobStatus) return null

    const phrases = Array.isArray(this._jobStatus.phrases) ? this._jobStatus.phrases : []
    const completed = phrases.filter((phrase) => phrase.status === 'completed').length
    const total = this._getReportedTotal(this._jobStatus)

    return {
      status: this._jobStatus.status,
      completed,
      total,
      progress: this._jobStatus.progress,
    }
  }

  isRebuilt() {
    return this._rebuilt
  }

  restartForEdit(newPhraseCount) {
    const oldGen = this._generation
    this._generation++
    phonemeTimingStore.clear()
    const oldSize = this._knownCompleted.size
    const validCompleted = new Set()
    for (const idx of this._knownCompleted) {
      if (idx < newPhraseCount && renderCache.hasAudio(idx)) {
        validCompleted.add(idx)
      }
    }
    this._knownCompleted = validCompleted
    this._downloadsInFlight.clear()
    this._downloadQueue = []
    this._pitchLoaded = true
    console.log(`${M} 编辑后重启 | 世代=${oldGen}→${this._generation}, 已完成集合=${oldSize}→${validCompleted.size}, 新句数=${newPhraseCount}`)
    this._fetchPhonemeTimings()
    this._startHeartbeat(phraseStore.getJobId())
    this._startPolling()
  }

  restartForPhonemeTimingEdit({ affectedIndices = [], phraseCount = phraseStore.getPhrases().length, phrasesChanged = false } = {}) {
    if (phrasesChanged) {
      this.restartForEdit(phraseCount)
      return
    }

    const affected = new Set([...new Set(affectedIndices)]
      .filter((index) => Number.isInteger(index) && index >= 0))
    if (affected.size === 0) return

    const oldGen = this._generation
    this._generation++
    const oldSize = this._knownCompleted.size
    const validCompleted = new Set()
    for (const idx of this._knownCompleted) {
      if (affected.has(idx)) continue
      if (idx < phraseCount && renderCache.hasAudio(idx)) {
        validCompleted.add(idx)
      }
    }
    this._knownCompleted = validCompleted
    for (const idx of affected) {
      this._downloadsInFlight.delete(idx)
    }
    this._downloadQueue = this._downloadQueue.filter((item) => !affected.has(item.phraseInfo.index))
    this._pitchLoaded = true
    this._fetchPhonemeTimings()
    this._startHeartbeat(phraseStore.getJobId())
    this._startPolling()
  }

  incrementGeneration() {
    const oldGen = this._generation
    this._generation++
    this._downloadsInFlight.clear()
    this._downloadQueue = []
    console.log(`${M} 世代递增 | ${oldGen}→${this._generation}`)
  }

  reset() {
    const oldGen = this._generation
    this._generation++
    this._knownCompleted.clear()
    this._downloadsInFlight.clear()
    this._downloadQueue = []
    this._interactiveEditBlocks.clear()
    this._rebuilt = false
    this._pitchLoaded = false
    this._jobStatus = null
    phonemeTimingStore.clear()
    this.stopPolling()
    console.log(`${M} 重置 | 世代=${oldGen}→${this._generation}, 已完成集合已清空`)
  }

  beginInteractiveEdit(indices = []) {
    const normalized = [...new Set(indices)]
      .filter((index) => Number.isInteger(index) && index >= 0)
    if (normalized.length === 0) return null
    const token = `edit-${this._nextInteractiveEditBlockId}`
    this._nextInteractiveEditBlockId += 1
    this._interactiveEditBlocks.set(token, new Set(normalized))
    return token
  }

  endInteractiveEdit(token) {
    if (!token) return
    this._interactiveEditBlocks.delete(token)
  }

  _startPolling() {
    if (this._pollingTimer) clearTimeout(this._pollingTimer)
    this._pollingTimer = null
    this._pollingActive = true
    if (IS_INTERNET_MODE) this._openEventSourceIfSupported()
    this._scheduleNextPoll(IS_INTERNET_MODE ? 250 : POLL_INTERVAL_LOCAL_MS)
  }

  _scheduleNextPoll(delayMs) {
    if (!this._pollingActive) return
    const isHidden = typeof document !== 'undefined' && document.hidden === true
    const effective = isHidden
      ? Math.min(MAX_POLL_INTERVAL_MS, Math.round(delayMs * HIDDEN_BACKOFF_MULTIPLIER))
      : Math.min(MAX_POLL_INTERVAL_MS, Math.max(250, Math.round(delayMs)))
    const due = Date.now() + effective
    if (this._pollingTimer && this._pollDue <= due) return
    if (this._pollingTimer) clearTimeout(this._pollingTimer)
    this._pollDue = due
    this._pollingTimer = setTimeout(() => {
      this._pollingTimer = null
      this._poll()
    }, effective)
  }

  _computeNextPollDelay(status, retryAfterSeconds = null) {
    if (Number.isFinite(retryAfterSeconds) && retryAfterSeconds > 0) {
      return Math.min(MAX_POLL_INTERVAL_MS, Math.max(1500, retryAfterSeconds * 1000))
    }
    if (!IS_INTERNET_MODE) return POLL_INTERVAL_LOCAL_MS
    if (status === 'queued') return POLL_INTERVAL_QUEUED_MS
    if (status === 'preparing') return POLL_INTERVAL_PREPARING_MS
    return POLL_INTERVAL_RENDERING_MS
  }

  _openEventSourceIfSupported(attempt = 0) {
    this._closeEventSource()
    const jobId = phraseStore.getJobId()
    if (!jobId) return
    const es = renderApi.openJobEvents(jobId)
    if (!es) return
    this._eventSource = es
    const triggerPoll = () => {
      if (this._eventSource === es && this._pollingActive && !this._pollInFlight) {
        this._scheduleNextPoll(120)
      }
    }
    es.addEventListener('progress', triggerPoll)
    es.addEventListener('completed', triggerPoll)
    es.addEventListener('failed', triggerPoll)
    es.onerror = () => {
      if (this._eventSource !== es) return
      this._closeEventSource()
      if (attempt >= 3 || !this._pollingActive) return
      this._reconnectTimer = setTimeout(() => {
        if (this._pollingActive && jobId === phraseStore.getJobId()) {
          this._openEventSourceIfSupported(attempt + 1)
        }
      }, 1000 * (2 ** attempt))
    }
  }

  _closeEventSource() {
    clearTimeout(this._reconnectTimer)
    this._reconnectTimer = null
    if (this._eventSource) {
      try { this._eventSource.close() } catch { /* ignore */ }
      this._eventSource = null
    }
  }

  // ---- 心跳 ----
  // 每 HEARTBEAT_INTERVAL_MS 调一次 POST /api/jobs/:id/heartbeat。
  // 后端若超过 JobIdleTimeoutSeconds 没收到心跳就 cancel 该 job。
  // 心跳自动生命周期：
  //   - submitMidi 成功后启动
  //   - reset() 主动停止（页面离开流程会触发到 reset）
  //   - 后端返回 404（job 已完成 / 清理）时停止，避免空调用
  //   - 轮询观察到 status=completed/failed 时停止

  _startHeartbeat(jobId) {
    this._stopHeartbeat()
    if (!jobId) return
    this._heartbeatJobId = jobId
    this._heartbeatTimer = setInterval(() => this._sendHeartbeat(), HEARTBEAT_INTERVAL_MS)
  }

  _stopHeartbeat() {
    if (this._heartbeatTimer) {
      clearInterval(this._heartbeatTimer)
      this._heartbeatTimer = null
    }
    this._heartbeatJobId = null
    this._heartbeatInFlight = false
  }

  async _sendHeartbeat() {
    if (this._heartbeatInFlight) return
    const jobId = this._heartbeatJobId
    if (!jobId || jobId !== phraseStore.getJobId()) {
      this._stopHeartbeat()
      return
    }
    this._heartbeatInFlight = true
    try {
      const accepted = await renderApi.heartbeat(jobId)
      if (jobId !== this._heartbeatJobId) return
      if (!accepted) {
        // 后端 404 —— job 已结束或被清理，无需继续心跳
        console.log(`${M} 心跳终止（后端 404）| jobId=${jobId}`)
        this._stopHeartbeat()
      }
    } catch (err) {
      // 网络抖动等临时错误不要停心跳，下一轮再试
      console.warn(`${M} 心跳失败（将重试）| ${err?.message || err}`)
    } finally {
      this._heartbeatInFlight = false
    }
  }

  async _poll() {
    if (this._pollInFlight) return
    this._pollInFlight = true
    const gen = this._generation
    try {
      const jobId = phraseStore.getJobId()
      if (!jobId) return

      const data = await renderApi.getJobStatus(jobId)
      if (gen !== this._generation) {
        console.log(`${M} 轮询结果过期 | 发送时世代=${gen}, 当前世代=${this._generation} → 丢弃`)
        return
      }
      const rawPhrases = Array.isArray(data.phrases) ? data.phrases : []
      const blockedPhraseIndices = this._collectBlockedPhraseIndices()
      const phrases = this._applyLocalEditBlocks(rawPhrases, blockedPhraseIndices)
      const status = blockedPhraseIndices.size > 0 && data.status === 'completed'
        ? 'rendering'
        : data.status
      const effectiveData = {
        ...data,
        status,
        phrases,
      }
      this._jobStatus = effectiveData
      const total = this._getReportedTotal(effectiveData)

      if (phrases.length === 0) {
        eventBus.emit(EVENTS.JOB_PROGRESS, {
          status,
          completed: 0,
          total,
          progress: data.progress,
          queuePosition: data.queuePosition ?? null,
          estimatedWaitSeconds: data.estimatedWaitSeconds ?? null,
          revision: data.revision ?? null,
          canCancel: data.canCancel ?? true,
          phrases,
        })

        if (status === 'completed') {
          if (!this._rebuilt) this._fetchPitch(gen)
          this.stopPolling()
          console.log(`${M} 渲染全部完成 | 总句数=${total}`)
          return
        }

        if (status === 'failed' || status === 'partial_failed') {
          this.stopPolling()
          console.error(`${M} 渲染失败 | 状态=${status} | 错误=${data.error || '未知'}`)
          eventBus.emit(EVENTS.JOB_FAILED, { error: data.error || '渲染未能完整完成' })
          return
        }

        if (status === 'cancelled') {
          this.stopPolling()
          eventBus.emit(EVENTS.JOB_FAILED, { error: data.error || '合成任务已取消', cancelled: true })
          return
        }

        console.log(`${M} 轮询 | 状态=${status}, 进度=0/${total}`)
        this._scheduleNextPoll(this._computeNextPollDelay(status, data.retryAfterSeconds))
        return
      }

      if (!this._rebuilt && phrases.length > 0) {
        const hasTimeInfo = phrases.every((p) => p.startMs != null && p.durationMs != null)
        if (!hasTimeInfo && status === 'completed') {
          this.stopPolling()
          eventBus.emit(EVENTS.JOB_FAILED, { error: '合成完成但短语时间信息缺失，请重试' })
          return
        }
        if (hasTimeInfo) {
          renderCache.clear()
          phraseStore.rebuildFromBackend(phrases)
          this._rebuilt = true
          console.log(`${M} 首次后端分句完成 | 句数=${phrases.length}`)
          // 优先获取音高与音素时机数据（避免被批量短语 WAV 下载抢占带宽）
          this._fetchPitch(gen)
          this._fetchPhonemeTimings(gen)
        }
      }

      const completed = phrases.filter((phrase) => phrase.status === 'completed').length

      for (const phraseInfo of phrases) {
        if (phraseInfo.status !== 'completed') continue
        const expectedHash = this._getExpectedPhraseHash(phraseInfo.index)
        if (renderCache.isValid(phraseInfo.index, expectedHash)) {
          this._knownCompleted.add(phraseInfo.index)
          continue
        }
        this._knownCompleted.delete(phraseInfo.index)
        const inFlightHash = this._downloadsInFlight.get(phraseInfo.index)
        if (inFlightHash === expectedHash) continue
        if (inFlightHash && inFlightHash !== expectedHash) {
          this._downloadsInFlight.delete(phraseInfo.index)
        }
        this._enqueuePhraseDownload(phraseInfo, expectedHash)
      }
      this._drainPhraseDownloadQueue()

      // 兜底：如果后端把 job 标成 completed 但 phrase 层面全部失败（历史 backend
      // 可能出现这种状态），按失败处理，避免前端 overlay 挂住。
      const failedPhrases = phrases.filter((phrase) => phrase.status === 'failed')
      if (status === 'completed' && completed === 0 && failedPhrases.length > 0) {
        this.stopPolling()
        const firstErr = failedPhrases.find((p) => p.error)?.error || '所有短语渲染均失败'
        console.error(`${M} 渲染失败 | 所有 ${failedPhrases.length} 句均失败 | 首条错误=${firstErr}`)
        for (const p of failedPhrases.slice(0, 5)) {
          if (p.error) console.error(`${M}   第${p.index}句: ${p.error}`)
        }
        eventBus.emit(EVENTS.JOB_FAILED, { error: firstErr })
        return
      }

      eventBus.emit(EVENTS.JOB_PROGRESS, {
        status,
        completed,
        total,
        progress: data.progress,
        queuePosition: data.queuePosition ?? null,
        estimatedWaitSeconds: data.estimatedWaitSeconds ?? null,
        revision: data.revision ?? null,
        canCancel: data.canCancel ?? true,
        phrases,
      })

      console.log(`${M} 轮询 | 状态=${status}, 进度=${completed}/${total}`)

      if (status === 'completed') {
        this.stopPolling()
        console.log(`${M} 渲染全部完成 | 总句数=${total}`)
        return
      }

      if (status === 'cancelled') {
        this.stopPolling()
        eventBus.emit(EVENTS.JOB_FAILED, { error: data.error || '合成任务已取消', cancelled: true })
        return
      }

      if (status === 'failed' || status === 'partial_failed') {
        this.stopPolling()
        const errMsg = data.error
          || (status === 'partial_failed' ? '部分短语合成或完整音频合并失败' : '渲染失败')
        console.error(`${M} 渲染失败 | 状态=${status} | 错误=${errMsg}`)
        for (const p of failedPhrases.slice(0, 5)) {
          if (p.error) console.error(`${M}   第${p.index}句: ${p.error}`)
        }
        eventBus.emit(EVENTS.JOB_FAILED, { error: errMsg })
        return
      }

      this._scheduleNextPoll(this._computeNextPollDelay(status, data.retryAfterSeconds))
    } catch (error) {
      if (gen !== this._generation) return
      const status = error?.status || 0
      if (status === 404 || status === 410) {
        this.stopPolling()
        console.warn(`${M} 任务已失效或过期 (${status})`)
        eventBus.emit(EVENTS.JOB_FAILED, { error: error.message || '任务已过期或不存在，请重新提交合成' })
        return
      }
      if (status === 429 || status === 503) {
        const baseSec = error?.retryAfterSeconds || 3
        const jitterMs = Math.round(Math.random() * 600)
        console.warn(`${M} 服务限流/繁忙 (${status})，${baseSec}s 后重试`)
        this._scheduleNextPoll(baseSec * 1000 + jitterMs)
        return
      }
      console.error(`${M} 轮询异常 |`, error)
      this._scheduleNextPoll(IS_INTERNET_MODE ? 2500 : 1000)
    } finally {
      this._pollInFlight = false
      // 若在途请求返回前已切换世代（例如编辑重启轮询）且尚未挂上新定时器，立即补排一次轮询
      if (this._pollingActive && !this._pollingTimer && gen !== this._generation) {
        this._scheduleNextPoll(150)
      }
    }
  }

  _getReportedTotal(jobStatus) {
    if (Array.isArray(jobStatus?.phrases) && jobStatus.phrases.length > 0) {
      return jobStatus.phrases.length
    }

    return phraseStore.getPhrases().length
  }

  _getExpectedPhraseHash(phraseIndex) {
    const phrase = phraseStore.getPhrase(phraseIndex)
    return phrase?.inputHash ?? `backend-${phraseIndex}`
  }

  _collectBlockedPhraseIndices() {
    const blocked = new Set()
    for (const indices of this._interactiveEditBlocks.values()) {
      for (const index of indices) blocked.add(index)
    }
    return blocked
  }

  _applyLocalEditBlocks(phrases, blockedPhraseIndices) {
    if (!Array.isArray(phrases) || phrases.length === 0 || !blockedPhraseIndices || blockedPhraseIndices.size === 0) {
      return phrases
    }
    return phrases.map((phraseInfo) => {
      if (!blockedPhraseIndices.has(phraseInfo?.index) || phraseInfo?.status !== 'completed') return phraseInfo
      return {
        ...phraseInfo,
        status: 'pending',
      }
    })
  }

  async _downloadAndCache(phraseInfo, expectedHash = this._getExpectedPhraseHash(phraseInfo.index), attempt = 0) {
    const gen = this._generation
    if (this._skipAudioDownload) {
      const timeInfo = {
        startMs: phraseInfo.startMs,
        durationMs: phraseInfo.durationMs,
      }
      renderCache.set(phraseInfo.index, { hostManaged: true }, expectedHash, timeInfo)
      this._knownCompleted.add(phraseInfo.index)
      eventBus.emit(EVENTS.RENDER_COMPLETE, {
        phraseIndex: phraseInfo.index,
        inputHash: expectedHash,
        startMs: phraseInfo.startMs,
        durationMs: phraseInfo.durationMs,
        audioBuffer: null,
      })
      return
    }
    this._downloadsInFlight.set(phraseInfo.index, expectedHash)

    try {
      const jobId = phraseStore.getJobId()
      if (!jobId) return
      const audioBuffer = await renderApi.downloadPhrase(jobId, phraseInfo.index, expectedHash)
      if (gen !== this._generation) {
        console.log(`${M} 下载结果过期 | 句子=第${phraseInfo.index}句, 发送时世代=${gen}, 当前=${this._generation} → 丢弃`)
        return
      }
      const currentHash = this._getExpectedPhraseHash(phraseInfo.index)
      if (currentHash !== expectedHash) {
        console.log(`${M} 下载结果过期 | 句子=第${phraseInfo.index}句, 期望hash=${expectedHash}, 当前hash=${currentHash} → 丢弃`)
        return
      }
      const timeInfo = {
        startMs: phraseInfo.startMs,
        durationMs: phraseInfo.durationMs,
      }

      renderCache.set(phraseInfo.index, audioBuffer, expectedHash, timeInfo)
      this._knownCompleted.add(phraseInfo.index)
      console.log(`${M} 下载缓存成功 | 句子=第${phraseInfo.index}句, hash=${expectedHash}, 开始=${phraseInfo.startMs.toFixed(1)}ms, 时长=${phraseInfo.durationMs.toFixed(1)}ms`)
      eventBus.emit(EVENTS.RENDER_COMPLETE, {
        phraseIndex: phraseInfo.index,
        inputHash: expectedHash,
        startMs: phraseInfo.startMs,
        durationMs: phraseInfo.durationMs,
        audioBuffer,
      })
    } catch (error) {
      if (gen === this._generation) {
        this._knownCompleted.delete(phraseInfo.index)
        const retryable = !error?.status || error.status === 429 || error.status === 502 || error.status === 503
        if (retryable && attempt < 2) {
          const delayMs = (error?.retryAfterSeconds ? error.retryAfterSeconds * 1000 : 800 * (attempt + 1))
          console.warn(`${M} 短语下载受限/临时失败，将重试(${attempt + 1}/2) | 句子=第${phraseInfo.index}句, 错误=${error.message}`)
          setTimeout(() => {
            if (gen === this._generation && !renderCache.isValid(phraseInfo.index, expectedHash)) {
              this._downloadAndCache(phraseInfo, expectedHash, attempt + 1)
            }
          }, delayMs)
          return
        }
        console.error(`${M} 下载失败 | 句子=第${phraseInfo.index}句, 错误=${error.message}`)
      }
    } finally {
      if (this._downloadsInFlight.get(phraseInfo.index) === expectedHash) {
        this._downloadsInFlight.delete(phraseInfo.index)
      }
      this._drainPhraseDownloadQueue()
    }
  }

  _enqueuePhraseDownload(phraseInfo, expectedHash) {
    const existing = this._downloadQueue.find((item) => item.phraseInfo.index === phraseInfo.index)
    if (existing) {
      existing.phraseInfo = phraseInfo
      existing.expectedHash = expectedHash
      return
    }
    this._downloadQueue.push({ phraseInfo, expectedHash })
  }

  _drainPhraseDownloadQueue() {
    if (!this._pitchLoaded && this._rebuilt) return
    while (this._downloadsInFlight.size < MAX_CONCURRENT_PHRASE_DOWNLOADS && this._downloadQueue.length > 0) {
      const next = this._downloadQueue.shift()
      if (!next) break
      const { phraseInfo, expectedHash } = next
      if (renderCache.isValid(phraseInfo.index, expectedHash)) {
        this._knownCompleted.add(phraseInfo.index)
        continue
      }
      if (this._downloadsInFlight.get(phraseInfo.index) === expectedHash) continue
      this._downloadAndCache(phraseInfo, expectedHash)
    }
  }

  async _fetchPitch(gen = this._generation, attempt = 0) {
    const jobId = phraseStore.getJobId()
    if (!jobId) return
    try {
      const pitchData = await renderApi.getPitch(jobId)
      if (gen !== this._generation || jobId !== phraseStore.getJobId()) return
      if (!Array.isArray(pitchData?.pitchCurve) || !pitchData.pitchCurve.length) {
        throw new Error('音高曲线为空')
      }
      this._pitchLoaded = true
      phraseStore.setPitchData(pitchData)
      this._drainPhraseDownloadQueue()
    } catch (error) {
      if (gen !== this._generation || jobId !== phraseStore.getJobId()) return
      const status = error?.status || 0
      const retryable = !status || status === 409 || status === 429 || status >= 500
      if (retryable && attempt < 3) {
        const delayMs = 800 * (2 ** attempt)
        console.warn(`${M} 音高数据获取失败，将在 ${delayMs}ms 后重试(${attempt + 1}/3) | ${error?.message || error}`)
        setTimeout(() => {
          if (gen === this._generation && jobId === phraseStore.getJobId()) {
            this._fetchPitch(gen, attempt + 1)
          }
        }, delayMs)
        return
      }
      this._pitchLoaded = true
      this._drainPhraseDownloadQueue()
      if (!phraseStore.getPitchData()?.pitchCurve?.length) {
        this.stopPolling()
        eventBus.emit(EVENTS.JOB_FAILED, { error: '音高数据获取失败，请重试' })
      }
      console.warn(`${M} 音高数据获取失败（已达重试上限） | ${error?.message || error}`)
    }
  }

  async _fetchPhonemeTimings(gen = this._generation, attempt = 0) {
    const jobId = phraseStore.getJobId()
    if (!jobId) return
    try {
      const snapshot = await renderApi.getPhonemeTimings(jobId)
      if (gen !== this._generation || jobId !== phraseStore.getJobId()) return
      phonemeTimingStore.setSnapshot(snapshot)
    } catch (error) {
      if (gen !== this._generation || jobId !== phraseStore.getJobId()) return
      const status = error?.status || 0
      const retryable = !status || status === 409 || status === 429 || status >= 500
      if (retryable && attempt < 2) {
        const delayMs = 1000 * (attempt + 1)
        console.warn(`${M} 音素时机数据获取失败，将在 ${delayMs}ms 后重试(${attempt + 1}/2) | ${error?.message || error}`)
        setTimeout(() => {
          if (gen === this._generation && jobId === phraseStore.getJobId()) {
            this._fetchPhonemeTimings(gen, attempt + 1)
          }
        }, delayMs)
        return
      }
      const existing = phonemeTimingStore.getSnapshot?.()
      if (!existing || existing.jobId !== jobId) {
        phonemeTimingStore.clear()
      }
      console.warn(`${M} 音素时机数据获取失败 | ${error?.message || error}`)
    }
  }
}

export { RenderJobManager }
export default new RenderJobManager()
