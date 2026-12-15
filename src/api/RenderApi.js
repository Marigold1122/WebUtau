import { IS_INTERNET_MODE, RENDER_API_BASE_URL, buildRenderApiUrl } from '../config/serviceEndpoints.js'
import { assertValidPhonemeTimingEditRequest } from '../shared/phonemeTimingContract.js'

const STATUS_TIMEOUT_MS = 15_000
const PAYLOAD_TIMEOUT_MS = 45_000
const EDIT_TIMEOUT_MS = 75_000
const HEARTBEAT_TIMEOUT_MS = 10_000

let _audioCtx = null

function _getAudioContext() {
  if (!_audioCtx) _audioCtx = new (window.AudioContext || window.webkitAudioContext)()
  return _audioCtx
}

function _buildPhraseDownloadUrl(jobId, phraseIndex, versionKey = null) {
  const url = new URL(buildRenderApiUrl(`/api/jobs/${jobId}/phrases/${phraseIndex}`), window.location.origin)
  if (typeof versionKey === 'string' && versionKey) {
    url.searchParams.set('v', versionKey)
  }
  return url.toString()
}

function _parseRetryAfterSeconds(response, body) {
  const headerVal = response?.headers?.get?.('Retry-After')
  if (headerVal) {
    const asNum = Number.parseFloat(headerVal)
    if (Number.isFinite(asNum) && asNum > 0) return Math.ceil(asNum)
  }
  if (Number.isFinite(body?.retryAfterSeconds) && body.retryAfterSeconds > 0) {
    return Math.ceil(body.retryAfterSeconds)
  }
  return null
}

export class RenderApiError extends Error {
  constructor(message, { status = 0, code = null, retryAfterSeconds = null } = {}) {
    super(message)
    this.name = 'RenderApiError'
    this.status = status
    this.code = code
    this.retryAfterSeconds = retryAfterSeconds
  }
}

async function _fetchWithTimeout(url, options = {}, timeoutMs = 0, consume = (response) => response) {
  const credentials = IS_INTERNET_MODE && RENDER_API_BASE_URL ? 'include' : 'same-origin'
  const fetchOptions = { credentials, ...options }
  if (!timeoutMs || typeof AbortController === 'undefined') {
    return consume(await fetch(url, fetchOptions))
  }
  const controller = new AbortController()
  const timer = setTimeout(() => controller.abort(), timeoutMs)
  try {
    const response = await fetch(url, { ...fetchOptions, signal: controller.signal })
    return await consume(response)
  } finally {
    clearTimeout(timer)
  }
}

function _fetchJsonWithTimeout(url, options, fallbackPrefix, timeoutMs = PAYLOAD_TIMEOUT_MS) {
  return _fetchWithTimeout(url, options, timeoutMs, (response) => _parseJsonResponse(response, fallbackPrefix))
}

async function _parseJsonResponse(response, fallbackPrefix) {
  let data
  try {
    data = await response.json()
  } catch {
    if (response.ok) throw new RenderApiError('响应正文中断或 JSON 格式错误，请重试')
  }
  if (!response.ok) {
    const retryAfterSeconds = _parseRetryAfterSeconds(response, data)
    const msg = data?.error || data?.message || `${fallbackPrefix}: HTTP ${response.status}`
    throw new RenderApiError(msg, {
      status: response.status,
      code: data?.code || null,
      retryAfterSeconds,
    })
  }
  return data
}

const renderApi = {
  async submitJob(midiFile, singerId, language, options = {}) {
    const formData = new FormData()
    formData.append('midi', midiFile)
    formData.append('singerId', singerId)
    formData.append('defaultLanguageCode', language)
    if (Array.isArray(options?.noteParams) && options.noteParams.length > 0) {
      formData.append('noteParamsJson', JSON.stringify(options.noteParams))
    }

    return _fetchJsonWithTimeout(buildRenderApiUrl('/api/synthesize'), {
      method: 'POST',
      body: formData,
    }, '请求合成服务失败')
  },
  async getJobStatus(jobId) {
    return _fetchJsonWithTimeout(
      buildRenderApiUrl(`/api/jobs/${jobId}`),
      { cache: 'no-store' },
      '查询合成状态失败',
      STATUS_TIMEOUT_MS,
    )
  },
  openJobEvents(jobId) {
    if (typeof EventSource === 'undefined' || !jobId) return null
    return new EventSource(buildRenderApiUrl(`/api/jobs/${jobId}/events`), { withCredentials: true })
  },
  async downloadPhrase(jobId, phraseIndex, versionKey = null) {
    const response = await _fetchWithTimeout(_buildPhraseDownloadUrl(jobId, phraseIndex, versionKey), {
      cache: 'no-store',
    })
    if (!response.ok) {
      throw new RenderApiError(`downloadPhrase failed: ${response.status}`, { status: response.status })
    }
    const arrayBuffer = await response.arrayBuffer()
    const audioContext = _getAudioContext()
    return audioContext.decodeAudioData(arrayBuffer)
  },
  async downloadJob(jobId) {
    const response = await _fetchWithTimeout(buildRenderApiUrl(`/api/jobs/${jobId}/download`), {
      cache: 'no-store',
    })
    if (!response.ok) {
      throw new RenderApiError(`downloadJob failed: ${response.status}`, { status: response.status })
    }
    return response.blob()
  },
  async setPriority(jobId, phraseIndex) {
    await _fetchWithTimeout(buildRenderApiUrl(`/api/jobs/${jobId}/priority`), {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ phraseIndex }),
    }, HEARTBEAT_TIMEOUT_MS)
  },
  async getPitch(jobId) {
    return _fetchJsonWithTimeout(buildRenderApiUrl(`/api/jobs/${jobId}/pitch`), {}, '请求合成服务失败')
  },
  async getPhonemeTimings(jobId) {
    return _fetchJsonWithTimeout(buildRenderApiUrl(`/api/jobs/${jobId}/phoneme-timings`), {}, '请求合成服务失败')
  },
  async applyPhonemeTimingEdit(jobId, edit) {
    const request = assertValidPhonemeTimingEditRequest(edit)
    return _fetchJsonWithTimeout(buildRenderApiUrl(`/api/jobs/${jobId}/phoneme-timings`), {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(request),
    }, '请求合成服务失败', EDIT_TIMEOUT_MS)
  },
  async applyPitchDeviation(jobId, deviation) {
    return _fetchJsonWithTimeout(buildRenderApiUrl(`/api/jobs/${jobId}/pitch`), {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ deviation }),
    }, '请求合成服务失败', EDIT_TIMEOUT_MS)
  },
  async applyNoteParams(jobId, notes) {
    return _fetchJsonWithTimeout(buildRenderApiUrl(`/api/jobs/${jobId}/note-params`), {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ notes }),
    }, '请求合成服务失败', EDIT_TIMEOUT_MS)
  },
  async deleteJob(jobId) {
    const response = await _fetchWithTimeout(buildRenderApiUrl(`/api/jobs/${jobId}`), {
      method: 'DELETE',
    }, HEARTBEAT_TIMEOUT_MS)
    if (!response.ok && response.status !== 404) {
      throw new RenderApiError(`deleteJob failed: ${response.status}`, { status: response.status })
    }
  },
  /**
   * 心跳：告诉后端这个 job 的客户端还在。
   * 返回 true = 心跳被后端接受；false = 404/410（job 已结束或被清理），前端应停止后续心跳。
   */
  async heartbeat(jobId) {
    const response = await _fetchWithTimeout(buildRenderApiUrl(`/api/jobs/${jobId}/heartbeat`), {
      method: 'POST',
    }, HEARTBEAT_TIMEOUT_MS)
    if (response.status === 404 || response.status === 410) return false
    if (!response.ok) {
      throw new RenderApiError(`heartbeat failed: ${response.status}`, { status: response.status })
    }
    return true
  },
  async editNotes(jobId, edits) {
    return _fetchJsonWithTimeout(buildRenderApiUrl(`/api/jobs/${jobId}/edit-notes`), {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ edits }),
    }, '请求合成服务失败', EDIT_TIMEOUT_MS)
  },
}

export default renderApi
