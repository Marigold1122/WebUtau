import { isAudioTrack } from '../project/trackContentType.js'
import { isVoiceRuntimeSource } from '../project/trackSourceAssignment.js'
import { t } from '../../i18n/index.js'

export function createVoicebankChangeHandler({
  store, view, bridge, taskCoordinator, prepWaiters, vocalManifestController, importService,
  ensureRuntimeAvailableForTrack, invalidateVoiceConversion, render, stopPlayback,
}) {
  return async function handleVoicebankChanged(singerId) {
    const track = store.getSelectedTrack()
    if (!track || isAudioTrack(track) || !singerId || track.singerId === singerId) return
    const { id, languageCode } = track
    if (!isVoiceRuntimeSource(track.playbackState?.assignedSourceId)) {
      store.updateTrack(id, { singerId })
      render('voicebank-changed')
      return
    }

    stopPlayback()
    if (taskCoordinator.isRuntimeAttachedTo(id)) bridge.resetRuntime()
    const cancellation = taskCoordinator.cancelTrackTask(id, '声库已切换')
    prepWaiters.resolve(id, { ok: false, error: '声库已切换' })
    const revision = store.incrementTrackRevision(id)
    taskCoordinator.resetTrackTask(id)
    store.updateTrack(id, {
      singerId,
      voiceSnapshot: track.voiceSnapshot ? { ...track.voiceSnapshot, jobId: null, renderManifest: null } : null,
    })
    vocalManifestController.resetTrackFromSnapshot(id)
    invalidateVoiceConversion(id, '声库已切换，需要重新转换')
    render('voicebank-changed')

    const isCurrent = () => store.getEditorTrack()?.id === id && store.getTrack(id)?.revision === revision
      && store.getTrack(id)?.singerId === singerId
    await cancellation
    if (!languageCode || !isCurrent()) return
    await ensureRuntimeAvailableForTrack(id)
    if (!isCurrent() || store.getTrack(id).jobRef?.taskId) return

    const taskId = taskCoordinator.beginPrediction(id, 'open')
    store.updateTrackPrepState(id, { status: 'queued', progress: 8, error: null })
    store.updateTrackRenderState(id, { status: 'queued', completed: 0, total: 0, error: null })
    view.setStatus(t('hostStatus.rerendering_voicebank', { name: track.name }))
    render('voicebank-queued')
    try {
      await bridge.loadTrack(importService.buildVoiceSnapshot(store.getTrack(id), store.getProject()?.tempoData))
      if (store.getTrack(id)?.jobRef?.taskId !== taskId) return
      if (!isCurrent()) {
        await taskCoordinator.cancelTrackTask(id)
        return
      }
      taskCoordinator.setRuntimeTrack(id)
      await bridge.startSynthesis({ languageCode, singerId })
    } catch (error) {
      const message = error?.message || t('hostStatus.unknown_error')
      if (store.getTrack(id)?.jobRef?.taskId !== taskId || !taskCoordinator.markFailed(id, message)) return
      store.updateTrackPrepState(id, { status: 'failed', error: message })
      store.updateTrackRenderState(id, { status: 'failed', error: message })
      view.setStatus(t('hostStatus.rerender_failed', { message }))
      render('voicebank-failed')
    }
  }
}
