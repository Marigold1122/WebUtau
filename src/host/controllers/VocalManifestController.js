import {
  applyManifestSync,
  attachManifestJob,
  createVocalRenderManifest,
  markManifestFailed,
  markManifestPhraseAvailable,
  markManifestPredictionReady,
  syncManifestWithPhrases,
} from '../vocal/VocalRenderManifest.js'

function resolveTrackPhrases(track, snapshot = null) {
  if (Array.isArray(snapshot?.phrases)) return snapshot.phrases
  if (Array.isArray(track?.voiceSnapshot?.phrases)) return track.voiceSnapshot.phrases
  return Array.isArray(track?.sourcePhrases) ? track.sourcePhrases : []
}

function getManifestPhraseState(manifest, phraseIndex) {
  if (!Number.isInteger(phraseIndex)) return null
  return (manifest?.phraseStates || []).find((phraseState) => phraseState?.phraseIndex === phraseIndex) || null
}

function isPhraseStateAvailableForPayload(phraseState, payload = {}) {
  if (phraseState?.status !== 'available') return false
  return (phraseState.inputHash || null) === (payload.inputHash || null)
}

function manifestsEquivalent(left, right) {
  if (left === right) return true
  if (!left || !right) return false
  if ((left.revision || 0) !== (right.revision || 0)) return false
  if ((left.jobId || null) !== (right.jobId || null)) return false
  if ((left.status || 'idle') !== (right.status || 'idle')) return false
  if (Boolean(left.hasPredictedPitch) !== Boolean(right.hasPredictedPitch)) return false
  if ((left.error || null) !== (right.error || null)) return false

  const leftPhraseStates = Array.isArray(left.phraseStates) ? left.phraseStates : []
  const rightPhraseStates = Array.isArray(right.phraseStates) ? right.phraseStates : []
  if (leftPhraseStates.length !== rightPhraseStates.length) return false

  for (let index = 0; index < leftPhraseStates.length; index += 1) {
    const leftState = leftPhraseStates[index]
    const rightState = rightPhraseStates[index]
    if ((leftState?.phraseIndex ?? index) !== (rightState?.phraseIndex ?? index)) return false
    if ((leftState?.inputHash || null) !== (rightState?.inputHash || null)) return false
    if ((leftState?.status || 'pending') !== (rightState?.status || 'pending')) return false
    if ((leftState?.startMs ?? null) !== (rightState?.startMs ?? null)) return false
    if ((leftState?.durationMs ?? null) !== (rightState?.durationMs ?? null)) return false
  }

  return true
}

function isCurrentPhrase(manifest, ref) {
  const current = getManifestPhraseState(manifest, ref.phraseIndex)
  const hash = current?.inputHash || null
  return manifest?.jobId === ref.jobId && manifest.revision === ref.revision
    && (hash === ref.expectedHash || hash === ref.inputHash)
}

function buildPendingPhraseSyncKey({ trackId, jobId, revision, phraseIndex, inputHash = null }) {
  return [
    trackId || 'track',
    jobId || 'job',
    revision,
    Number.isInteger(phraseIndex) ? phraseIndex : -1,
    inputHash || 'no-hash',
  ].join(':')
}

const MAX_CONCURRENT_PHRASE_SYNCS = 4
const MAX_PHRASE_SYNC_RETRIES = 3

export class VocalManifestController {
  constructor({ store, assetRegistry, logger = null, onPhraseAvailable = null, onPhraseFailed = null } = {}) {
    this.store = store
    this.assetRegistry = assetRegistry
    this.logger = logger
    this.onPhraseAvailable = onPhraseAvailable
    this.onPhraseFailed = onPhraseFailed
    this.pendingPhraseSyncs = new Set()
    this.syncQueue = []
    this.activeSyncCount = 0
  }

  resetProjectAssets() {
    this.pendingPhraseSyncs.clear()
    this.syncQueue = []
    this.assetRegistry.reset()
  }

  resetTrackFromSnapshot(trackId, snapshot = null) {
    const track = this.store.getTrack(trackId)
    if (!track) return null
    this._clearPendingPhraseSyncs(trackId)
    this.assetRegistry.releaseTrack(trackId)
    const manifest = createVocalRenderManifest({
      revision: track.revision || 0,
      phrases: resolveTrackPhrases(track, snapshot),
    })
    this.store.replaceTrackVocalManifest(trackId, manifest)
    this._logManifest('HostVocalManifest reset', trackId, manifest)
    return manifest
  }

  markJobSubmitted(trackId, jobId) {
    const track = this.store.getTrack(trackId)
    if (!track) return null
    this._clearPendingPhraseSyncs(trackId)
    const manifest = attachManifestJob(
      syncManifestWithPhrases(track.vocalManifest, resolveTrackPhrases(track), track.revision || 0),
      jobId,
    )
    this.store.replaceTrackVocalManifest(trackId, manifest)
    this._logManifest('HostVocalManifest updated', trackId, manifest)
    return manifest
  }

  markPredictionReady(trackId, snapshot = null) {
    const track = this.store.getTrack(trackId)
    if (!track) return null
    let manifest = syncManifestWithPhrases(track.vocalManifest, resolveTrackPhrases(track, snapshot), track.revision || 0)
    manifest = attachManifestJob(manifest, snapshot?.jobId || track.jobRef?.jobId || null)
    manifest = markManifestPredictionReady(manifest)
    this.store.replaceTrackVocalManifest(trackId, manifest)
    this._logManifest('HostVocalManifest updated', trackId, manifest)
    return manifest
  }

  applyNoteEditSnapshot(trackId, snapshot = null, affectedIndices = []) {
    const track = this.store.getTrack(trackId)
    if (!track || !snapshot) return null
    const phrases = resolveTrackPhrases(track, snapshot)
    const affectedSet = new Set(
      (Array.isArray(affectedIndices) ? affectedIndices : []).filter((index) => Number.isInteger(index)),
    )
    let manifest = syncManifestWithPhrases(track.vocalManifest, phrases, track.revision || 0)
    manifest = attachManifestJob(manifest, snapshot?.jobId || track.jobRef?.jobId || null)
    manifest = {
      ...manifest,
      status: affectedSet.size > 0 ? 'rendering' : manifest.status,
      hasPredictedPitch: Boolean(snapshot?.pitchData) || Boolean(manifest.hasPredictedPitch),
      error: null,
      phraseStates: manifest.phraseStates.map((phraseState, index) => {
        if (!affectedSet.has(phraseState.phraseIndex) && phraseState.status !== 'pending') return phraseState
        const phrase = phrases[index]
        const startMs = Number.isFinite(phrase?.startTime) ? phrase.startTime * 1000 : phraseState.startMs
        const durationMs = Number.isFinite(phrase?.startTime) && Number.isFinite(phrase?.endTime)
          ? Math.max(50, (phrase.endTime - phrase.startTime) * 1000)
          : phraseState.durationMs
        return {
          ...phraseState,
          startMs,
          durationMs,
          status: 'pending',
        }
      }),
    }
    manifest = createVocalRenderManifest(manifest)
    this.store.replaceTrackVocalManifest(trackId, manifest)
    this._logManifest('HostVocalManifest note edit applied', trackId, manifest)
    return manifest
  }

  syncRenderManifest(payload = {}) {
    const track = this.store.getTrack(payload.trackId)
    if (!track) return null
    const currentManifest = track.vocalManifest
    const baseManifest = syncManifestWithPhrases(track.vocalManifest, resolveTrackPhrases(track), track.revision || 0)
    const manifest = applyManifestSync(baseManifest, {
      ...payload,
      revision: track.revision || 0,
    })
    if (!manifestsEquivalent(currentManifest, manifest)) {
      this.store.replaceTrackVocalManifest(track.id, manifest)
      this._logManifest('HostVocalManifest updated', track.id, manifest)
    }
    ;(payload.phraseStates || [])
      .filter((phraseState) => phraseState?.status === 'completed')
      .forEach((phraseState) => {
        this._schedulePhraseReadySync(track.id, manifest.jobId, phraseState)
      })
    return manifest
  }

  async handlePhraseReady(payload = {}) {
    const track = this.store.getTrack(payload.trackId)
    if (!track) return false
    const manifest = track.vocalManifest
    if (!manifest?.jobId || manifest.jobId !== payload.jobId || !Number.isInteger(payload.phraseIndex)) return false
    const existingPhrase = getManifestPhraseState(manifest, payload.phraseIndex)
    const phraseRef = {
      trackId: track.id,
      revision: manifest.revision || 0,
      jobId: manifest.jobId,
      phraseIndex: payload.phraseIndex,
      expectedHash: existingPhrase?.inputHash || null,
      inputHash: payload.inputHash || existingPhrase?.inputHash || null,
      startMs: payload.startMs ?? existingPhrase?.startMs,
      durationMs: payload.durationMs ?? existingPhrase?.durationMs,
    }
    if (isPhraseStateAvailableForPayload(existingPhrase, phraseRef) && this.assetRegistry.hasAsset?.(phraseRef) !== false) {
      this.onPhraseAvailable?.({ trackId: track.id, jobId: phraseRef.jobId, phraseIndex: phraseRef.phraseIndex })
      return false
    }

    const asset = await this.assetRegistry.ensurePhraseAsset(phraseRef)
    const freshTrack = this.store.getTrack(track.id)
    if (!isCurrentPhrase(freshTrack?.vocalManifest, phraseRef)) return false
    if (isPhraseStateAvailableForPayload(getManifestPhraseState(freshTrack.vocalManifest, phraseRef.phraseIndex), phraseRef)) {
      this.onPhraseAvailable?.({ trackId: track.id, jobId: phraseRef.jobId, phraseIndex: phraseRef.phraseIndex })
      return false
    }

    const nextManifest = markManifestPhraseAvailable(freshTrack.vocalManifest, {
      phraseIndex: phraseRef.phraseIndex,
      inputHash: phraseRef.inputHash,
      startMs: asset.startMs,
      durationMs: asset.durationMs,
    })
    const changed = !manifestsEquivalent(freshTrack.vocalManifest, nextManifest)
    if (changed) {
      this.store.replaceTrackVocalManifest(track.id, nextManifest)
      this._logManifest('HostVocalManifest updated', track.id, nextManifest)
    }
    this.onPhraseAvailable?.({ trackId: track.id, jobId: phraseRef.jobId, phraseIndex: phraseRef.phraseIndex })
    return changed
  }

  markRenderComplete(trackId, snapshot = null) {
    const track = this.store.getTrack(trackId)
    if (!track) return null
    let manifest = syncManifestWithPhrases(track.vocalManifest, resolveTrackPhrases(track, snapshot), track.revision || 0)
    manifest = attachManifestJob(manifest, snapshot?.jobId || track.jobRef?.jobId || null)
    manifest = {
      ...manifest,
      status: 'completed',
    }
    this.store.replaceTrackVocalManifest(track.id, manifest)
    this._logManifest('HostVocalManifest updated', track.id, manifest)
    // 补齐任何在渲染完成时尚未下载完毕或之前失败的短语
    if (manifest.jobId) {
      ;(manifest.phraseStates || [])
        .filter((phraseState) => phraseState?.status !== 'available')
        .forEach((phraseState) => {
          this._schedulePhraseReadySync(track.id, manifest.jobId, phraseState)
        })
    }
    return manifest
  }

  enqueuePhraseReady(payload = {}) {
    if (!payload?.trackId || !payload?.jobId || !Number.isInteger(payload?.phraseIndex)) return false
    this._schedulePhraseReadySync(payload.trackId, payload.jobId, payload)
    return true
  }

  prioritizePhraseDownload(trackId, phraseIndex, fallbackEntry = null) {
    if (!trackId || !Number.isInteger(phraseIndex)) return false
    const track = this.store.getTrack(trackId)
    const manifest = track?.vocalManifest
    const jobId = manifest?.jobId || fallbackEntry?.jobId || null
    if (!jobId) return false
    const phraseState = getManifestPhraseState(manifest, phraseIndex) || {
      phraseIndex,
      inputHash: fallbackEntry?.inputHash || null,
      startMs: fallbackEntry?.startMs ?? null,
      durationMs: fallbackEntry?.durationMs ?? null,
    }
    const phraseRef = {
      trackId,
      revision: manifest?.revision || 0,
      jobId,
      phraseIndex,
      inputHash: phraseState.inputHash || fallbackEntry?.inputHash || null,
      startMs: phraseState.startMs ?? fallbackEntry?.startMs,
      durationMs: phraseState.durationMs ?? fallbackEntry?.durationMs,
    }
    if (this.assetRegistry.hasAsset?.(phraseRef)) {
      this.onPhraseAvailable?.({ trackId, jobId, phraseIndex })
      return true
    }
    this._schedulePhraseReadySync(trackId, jobId, phraseRef, { highPriority: true })
    return true
  }

  markRenderFailed(trackId, error) {
    const track = this.store.getTrack(trackId)
    if (!track) return null
    this._clearPendingPhraseSyncs(trackId)
    const manifest = markManifestFailed(track.vocalManifest, error)
    this.store.replaceTrackVocalManifest(track.id, manifest)
    this._logManifest('HostVocalManifest updated', track.id, manifest)
    return manifest
  }

  _schedulePhraseReadySync(trackId, jobId, phraseState = {}, { highPriority = false, attempt = 0 } = {}) {
    if (!trackId || !jobId || !Number.isInteger(phraseState?.phraseIndex)) return
    const track = this.store.getTrack(trackId)
    if (!track) return
    const existing = getManifestPhraseState(track.vocalManifest, phraseState.phraseIndex)
    const phraseRef = {
      trackId,
      revision: track.vocalManifest?.revision || 0,
      jobId,
      phraseIndex: phraseState.phraseIndex,
      expectedHash: existing?.inputHash || null,
      inputHash: phraseState.inputHash || existing?.inputHash || null,
      startMs: phraseState.startMs ?? existing?.startMs,
      durationMs: phraseState.durationMs ?? existing?.durationMs,
    }
    if (isPhraseStateAvailableForPayload(existing, phraseRef) && this.assetRegistry.hasAsset?.(phraseRef) !== false) return

    const syncKey = buildPendingPhraseSyncKey(phraseRef)

    const queuedIdx = this.syncQueue.findIndex((item) => item.syncKey === syncKey)
    if (queuedIdx >= 0) {
      if (highPriority && queuedIdx > 0) {
        const [item] = this.syncQueue.splice(queuedIdx, 1)
        this.syncQueue.unshift(item)
      }
      this._drainSyncQueue()
      return
    }
    if (this.pendingPhraseSyncs.has(syncKey)) return

    const task = { syncKey, trackId, jobId, phraseState: phraseRef, attempt }
    if (highPriority) this.syncQueue.unshift(task)
    else this.syncQueue.push(task)
    this._drainSyncQueue()
  }

  _drainSyncQueue() {
    while (this.activeSyncCount < MAX_CONCURRENT_PHRASE_SYNCS && this.syncQueue.length > 0) {
      const task = this.syncQueue.shift()
      if (!task) break
      if (this.pendingPhraseSyncs.has(task.syncKey)) continue
      if (!isCurrentPhrase(this.store.getTrack(task.trackId)?.vocalManifest, task.phraseState)) continue
      this.pendingPhraseSyncs.add(task.syncKey)
      this.activeSyncCount += 1

      this.handlePhraseReady(task.phraseState)
        .catch((error) => {
          this.logger?.info?.('HostVocalAssetRegistry phrase sync failed', {
            trackId: task.trackId,
            phraseIndex: task.phraseState.phraseIndex,
            attempt: task.attempt,
            error: error?.message || String(error),
          })
          const latestManifest = this.store.getTrack(task.trackId)?.vocalManifest
          if (!isCurrentPhrase(latestManifest, task.phraseState)) return
          const latestPhrase = getManifestPhraseState(latestManifest, task.phraseState.phraseIndex)
          const stillRenderingOnServer = latestManifest?.status !== 'completed'
            && latestManifest?.status !== 'failed'
            && latestPhrase?.status !== 'completed'
            && latestPhrase?.status !== 'available'
          if (stillRenderingOnServer && (error?.status === 404 || error?.status === 400)) {
            // 后端仍在合成该短语，保留缓冲等待状态，交由后续 phrase_ready / render_complete 触发下载
            return
          }
          if (task.attempt < MAX_PHRASE_SYNC_RETRIES) {
            const delayMs = 600 * (2 ** task.attempt)
            setTimeout(() => {
              const latest = this.store.getTrack(task.trackId)
              if (!isCurrentPhrase(latest?.vocalManifest, task.phraseState)) return
              this._schedulePhraseReadySync(task.trackId, task.jobId, task.phraseState, {
                highPriority: true,
                attempt: task.attempt + 1,
              })
            }, delayMs)
          } else {
            this.onPhraseFailed?.({
              trackId: task.trackId,
              jobId: task.jobId,
              phraseIndex: task.phraseState.phraseIndex,
              error,
            })
          }
        })
        .finally(() => {
          this.pendingPhraseSyncs.delete(task.syncKey)
          this.activeSyncCount = Math.max(0, this.activeSyncCount - 1)
          this._drainSyncQueue()
        })
    }
  }

  _clearPendingPhraseSyncs(trackId) {
    if (!trackId) return
    const prefix = `${trackId}:`
    for (const syncKey of this.pendingPhraseSyncs) {
      if (syncKey.startsWith(prefix)) this.pendingPhraseSyncs.delete(syncKey)
    }
    this.syncQueue = this.syncQueue.filter((item) => item.trackId !== trackId)
  }

  _logManifest(message, trackId, manifest) {
    this.logger?.info?.(message, {
      trackId,
      revision: manifest?.revision || 0,
      completed: manifest?.completedPhraseCount || 0,
      total: manifest?.totalPhraseCount || 0,
      status: manifest?.status || 'idle',
    })
  }
}
