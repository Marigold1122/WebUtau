import { IS_INTERNET_MODE, RENDER_API_BASE_URL, buildRenderApiUrl } from '../../config/serviceEndpoints.js'
import { getToneRawContext } from '../audio/instruments/toneRuntime.js'

const PHRASE_FETCH_TIMEOUT_MS = 90_000

function buildAssetKey(ref = {}) {
  return [
    ref.trackId || 'track',
    Number.isInteger(ref.revision) ? ref.revision : 0,
    Number.isInteger(ref.phraseIndex) ? ref.phraseIndex : -1,
    ref.inputHash || 'no-hash',
  ].join(':')
}

function buildPhraseDownloadUrl(jobId, phraseIndex, versionKey = null) {
  const url = new URL(buildRenderApiUrl(`/api/jobs/${jobId}/phrases/${phraseIndex}`), window.location.origin)
  if (typeof versionKey === 'string' && versionKey) {
    url.searchParams.set('v', versionKey)
  }
  return url.toString()
}

async function fetchPhraseBuffer(jobId, phraseIndex, versionKey = null) {
  const credentials = IS_INTERNET_MODE && RENDER_API_BASE_URL ? 'include' : 'same-origin'
  const controller = typeof AbortController !== 'undefined' ? new AbortController() : null
  const timer = controller ? setTimeout(() => controller.abort(), PHRASE_FETCH_TIMEOUT_MS) : null
  try {
    const response = await fetch(buildPhraseDownloadUrl(jobId, phraseIndex, versionKey), {
      cache: 'no-store',
      credentials,
      ...(controller ? { signal: controller.signal } : {}),
    })
    if (!response.ok) {
      throw new Error(`phrase download failed: ${response.status}`)
    }
    const arrayBuffer = await response.arrayBuffer()
    const rawContext = await getToneRawContext()
    return rawContext.decodeAudioData(arrayBuffer)
  } finally {
    if (timer) clearTimeout(timer)
  }
}

export class HostVocalAssetRegistry {
  constructor({ logger = null } = {}) {
    this.logger = logger
    this.entries = new Map()
  }

  getAssetKey(ref) {
    return buildAssetKey(ref)
  }

  getAsset(ref) {
    const key = buildAssetKey(ref)
    const entry = this.entries.get(key)
    return entry?.buffer ? entry : null
  }

  hasAsset(ref) {
    return Boolean(this.getAsset(ref))
  }

  async ensurePhraseAsset(ref = {}) {
    const key = buildAssetKey(ref)
    const current = this.entries.get(key)
    if (current?.buffer) return current
    if (current?.promise) return current.promise

    const entry = {
      key,
      trackId: ref.trackId || null,
      revision: Number.isInteger(ref.revision) ? ref.revision : 0,
      phraseIndex: Number.isInteger(ref.phraseIndex) ? ref.phraseIndex : -1,
      inputHash: ref.inputHash || null,
      startMs: Number.isFinite(ref.startMs) ? ref.startMs : null,
      durationMs: Number.isFinite(ref.durationMs) ? ref.durationMs : null,
      buffer: null,
      promise: null,
    }

    entry.promise = fetchPhraseBuffer(ref.jobId, entry.phraseIndex, entry.inputHash || entry.key)
      .then((buffer) => {
        entry.buffer = buffer
        entry.promise = null
        this.logger?.info?.('HostVocalAssetRegistry phrase downloaded', {
          trackId: entry.trackId,
          revision: entry.revision,
          phraseIndex: entry.phraseIndex,
          inputHash: entry.inputHash,
        })
        return entry
      })
      .catch((error) => {
        if (this.entries.get(key) === entry) this.entries.delete(key)
        throw error
      })

    this.entries.set(key, entry)
    return entry.promise
  }

  releaseTrack(trackId) {
    if (!trackId) return
    for (const [key, entry] of this.entries) {
      if (entry.trackId !== trackId) continue
      this.entries.delete(key)
    }
  }

  reset() {
    this.entries.clear()
  }
}
