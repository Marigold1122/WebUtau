import {
  buildRenderProgressText,
  buildPredictionOverlayText,
  buildPredictionStatusText,
  getPredictionPhase,
  getPredictionProgressPercent,
} from './trackPredictionProgress.js'
import { hasPredictedPitch, isTrackPrepReady } from '../project/trackPrepState.js'
import eventBus from '../../core/EventBus.js'
import { EVENTS } from '../../config/constants.js'
import { t } from '../../i18n/index.js'

function getTrackName(store, trackId) {
  return store.getTrack(trackId)?.name || t('toneLabels.track_default')
}

function matchesTrackJob(store, trackId, jobId) {
  const track = store.getTrack(trackId)
  if (!track) return false
  if (track.jobRef?.taskId) return Boolean(jobId) && track.jobRef.jobId === jobId
  return !jobId || track.vocalManifest?.jobId === jobId
}

function updatePredictionProgress(store, view, trackId, payload) {
  const progress = getPredictionProgressPercent(payload)
  store.updateTrackPrepState(trackId, {
    status: getPredictionPhase(payload),
    progress,
    error: null,
  })
  view.updateTrackSynthesisOverlay(buildPredictionOverlayText(progress, payload), progress / 100)
  view.setStatus(buildPredictionStatusText(getTrackName(store, trackId), progress, payload))
}

function invalidateVoiceConversion(onVoiceConversionInvalidated, trackId, reason) {
  Promise.resolve(onVoiceConversionInvalidated?.(trackId, reason)).catch((error) => {
    console.error('Voice conversion invalidation failed:', error)
  })
}

export function createHostBridgeHandlers({
  store,
  view,
  taskCoordinator,
  transportCoordinator,
  playbackMode,
  runtimeTransportSync,
  prepWaiters,
  vocalManifestController,
  getActiveGateTrackId,
  onResumeBufferedPlayback,
  onRuntimeSeek,
  onPlaybackShortcut,
  onHostShortcut,
  onVoiceConversionInvalidated,
  syncLiveProjectMeta,
  render,
}) {
  void runtimeTransportSync

  return {
    onRuntimeReady() {
      view.setStatus(t('hostStatus.runtime_connected'))
    },
    onSeekRequested(payload) {
      const trackId = payload?.trackId
      const currentTime = payload?.currentTime
      if (!trackId || !Number.isFinite(currentTime)) return
      const editorTrack = store.getEditorTrack()
      if (!editorTrack || editorTrack.id !== trackId) return
      Promise.resolve(onRuntimeSeek ? onRuntimeSeek(currentTime) : transportCoordinator?.seekToTime?.(currentTime)).catch((error) => {
        console.error('Host runtime seek sync failed:', error)
      })
    },
    onPlaybackShortcut() {
      onPlaybackShortcut?.()
    },
    onHostShortcut(payload) {
      onHostShortcut?.(payload)
    },
    onEditorDirty(snapshot) {
      if (!snapshot?.trackId) return
      if (!taskCoordinator.markTrackEdited(snapshot.trackId, snapshot.jobId, {
        affectedIndices: snapshot.affectedIndices,
      })) return
      store.replaceVoiceSnapshot(snapshot.trackId, snapshot)
      if (snapshot.jobId) {
        vocalManifestController?.applyNoteEditSnapshot(snapshot.trackId, snapshot, snapshot.affectedIndices)
      } else {
        vocalManifestController?.resetTrackFromSnapshot(snapshot.trackId, snapshot)
      }
      invalidateVoiceConversion(onVoiceConversionInvalidated, snapshot.trackId, '轨道内容已变更，需要重新转换')
      render('bridge-editor-dirty')
    },
    onJobSubmitted(payload) {
      if (!payload?.trackId || !payload?.jobId) return
      if (!taskCoordinator.attachJobId(payload.trackId, payload.jobId)) return
      vocalManifestController?.markJobSubmitted(payload.trackId, payload.jobId)
      invalidateVoiceConversion(onVoiceConversionInvalidated, payload.trackId, '当前轨道已重新提交渲染，需要重新转换')
      render('bridge-job-submitted')
    },
    onPredictionReady(snapshot) {
      if (!snapshot?.trackId || !snapshot.jobId || !hasPredictedPitch(snapshot)) return
      if (!taskCoordinator.markPredictionReady(snapshot.trackId, snapshot)) return
      store.replaceVoiceSnapshot(snapshot.trackId, snapshot)
      vocalManifestController?.markPredictionReady(snapshot.trackId, snapshot)
      if (store.getTrack(snapshot.trackId)?.renderState?.status === 'completed') {
        taskCoordinator.markRenderCompleted(snapshot.trackId, snapshot)
        vocalManifestController?.markRenderComplete(snapshot.trackId, snapshot)
      }
      store.updateTrackPrepState(snapshot.trackId, { status: 'ready', progress: 100, error: null })
      render('bridge-prediction-ready')
      eventBus.emit(EVENTS.PREDICTION_READY, { trackId: snapshot.trackId })
      if (getActiveGateTrackId() !== snapshot.trackId) return
      view.updateTrackSynthesisOverlay(buildPredictionOverlayText(100), 1)
      prepWaiters.resolve(snapshot.trackId, { ok: true, snapshot })
    },
    onRenderManifestSync(payload) {
      if (!payload?.trackId || !matchesTrackJob(store, payload.trackId, payload.jobId)) return
      const manifest = vocalManifestController?.syncRenderManifest(payload)
      if (payload?.source === 'runtime-cache' && transportCoordinator?.isProjectPlaybackActive?.()) {
        Promise.resolve(transportCoordinator.refreshProjectPlayback('runtime-cache-sync')).catch((error) => {
          console.error('Host playback refresh after runtime cache invalidation failed:', error)
        })
      }
      return manifest
    },
    onPhraseReady(payload) {
      if (!payload?.trackId || !matchesTrackJob(store, payload.trackId, payload.jobId)) return
      if (typeof vocalManifestController?.enqueuePhraseReady === 'function') {
        vocalManifestController.enqueuePhraseReady(payload)
        return
      }
      Promise.resolve(vocalManifestController?.handlePhraseReady(payload))
        .then(() => {
          const resumeDecision = playbackMode.handlePhraseReady(payload.phraseIndex, payload.jobId)
          if (resumeDecision.action === 'resume') {
            return Promise.resolve(onResumeBufferedPlayback?.())
          }
        })
        .catch((error) => {
          console.error('Host vocal asset sync failed:', error)
        })
    },
    onRenderProgress(payload) {
      if (!payload?.trackId || !taskCoordinator.matchesActiveTask(payload.trackId, payload.jobId)) return
      const track = store.getTrack(payload.trackId)
      store.updateTrackRenderState(payload.trackId, payload)
      if (getActiveGateTrackId() === payload.trackId && !isTrackPrepReady(track)) {
        updatePredictionProgress(store, view, payload.trackId, payload)
        syncLiveProjectMeta?.()
        return
      }
      syncLiveProjectMeta?.()
      view.setStatus(buildRenderProgressText(track?.name, payload))
    },
    onRenderComplete(snapshot) {
      if (!snapshot?.trackId || !snapshot.jobId || !taskCoordinator.matchesActiveTask(snapshot.trackId, snapshot.jobId)) return
      const trackBefore = store.getTrack(snapshot.trackId)
      const waitingForPitch = !isTrackPrepReady(trackBefore)
      const wasGateWaiting = getActiveGateTrackId() === snapshot.trackId && waitingForPitch
      // WAV 可能先于音高返回，保留任务绑定直到音高成功或重试耗尽。
      if (!waitingForPitch || hasPredictedPitch(snapshot)) {
        taskCoordinator.markRenderCompleted(snapshot.trackId, snapshot)
      }
      store.replaceVoiceSnapshot(snapshot.trackId, snapshot)
      vocalManifestController?.markRenderComplete(snapshot.trackId, snapshot)
      store.updateTrackRenderState(snapshot.trackId, {
        status: 'completed',
        completed: snapshot.phraseCount ?? store.getTrack(snapshot.trackId)?.renderState?.total ?? 0,
        total: snapshot.phraseCount ?? store.getTrack(snapshot.trackId)?.renderState?.total ?? 0,
        error: null,
      })
      if (hasPredictedPitch(snapshot)) {
        store.updateTrackPrepState(snapshot.trackId, { status: 'ready', progress: 100, error: null })
      }
      render('bridge-render-complete')
      view.setStatus(t('hostStatus.render_done_for', { name: getTrackName(store, snapshot.trackId) }))
      if (wasGateWaiting && hasPredictedPitch(snapshot)) {
        view.updateTrackSynthesisOverlay(buildPredictionOverlayText(100), 1)
        prepWaiters.resolve(snapshot.trackId, { ok: true, snapshot })
      }
    },
    onRenderFailed(payload) {
      if (!payload?.trackId || !taskCoordinator.markFailed(payload.trackId, payload.error || '未知错误', payload.jobId)) return
      const track = store.getTrack(payload.trackId)
      vocalManifestController?.markRenderFailed(payload.trackId, payload.error || '未知错误')
      store.updateTrackRenderState(payload.trackId, {
        status: 'failed',
        error: payload.error || '未知错误',
      })
      if (!isTrackPrepReady(track)) {
        store.updateTrackPrepState(payload.trackId, {
          status: 'failed',
          error: payload.error || '未知错误',
        })
        prepWaiters.resolve(payload.trackId, { ok: false, error: payload.error || '未知错误' })
      }
      render('bridge-render-failed')
      view.setStatus(t('hostStatus.render_failed_for', { name: getTrackName(store, payload.trackId), error: payload.error || t('hostStatus.unknown_error') }))
    },
    // 声部 runtime 的选区摘要 → 喂底栏 status bar 的"选区"字段
    // 只在用户**确实在声部模式**（lyric / pitch）时接受——避免 iframe 异步 emit 在
    // 用户已切到乐器编辑器后还把 status bar 写回去（race condition）
    onVoiceSelectionSummary(summary) {
      const editorMode = view.getEditorMode?.()
      if (editorMode !== 'lyric' && editorMode !== 'pitch') return
      view.setRealtimeSelectionSummary?.(summary)
    },
  }
}
