import { isVoiceRuntimeSource } from '../project/trackSourceAssignment.js'
import { getTrackTimelineMetrics } from '../ui/trackTimelineMetrics.js'

function getSeekTime(project, timelineX) {
  const axis = getTrackTimelineMetrics(project).axis
  return axis ? axis.xToTime(timelineX) : 0
}

export function createTransportSeekHandler({
  store,
  getBridge,
  logger = null,
  taskCoordinator,
  transportCoordinator,
  playbackMode,
  vocalManifestController,
  onResumeBufferedPlayback,
}) {
  let seekVersion = 0
  let waitingTrackId = null
  return async function handleTransportSeek(timelineX, runtimeTime = null) {
    const project = store.getProject()
    if (!project) return false

    const targetTime = runtimeTime ?? getSeekTime(project, timelineX)
    const version = ++seekVersion
    if (playbackMode?.isBuffering()) {
      // 连续拖动只保留最后一次定位，旧短语在定位过程中就绪也不能续播。
      waitingTrackId = playbackMode.getEditorTrackId()
      playbackMode.onPlayStop()
    }
    logger?.info?.('时间轴定位请求', {
      timelineX,
      targetTime,
      snapshot: transportCoordinator?.getSnapshot?.() || null,
    })
    const resumeTrackId = waitingTrackId
    let moved
    try {
      moved = await transportCoordinator.seekToTime(targetTime)
    } finally {
      if (version === seekVersion) waitingTrackId = null
    }

    if (version !== seekVersion) return moved
    const editorTrack = store.getEditorTrack()
    if (resumeTrackId && editorTrack?.id === resumeTrackId && !playbackMode.isPlaying()) {
      const manifest = editorTrack?.vocalManifest
      const targetMs = targetTime * 1000
      const phrase = manifest?.phraseStates?.find((item) => Number.isFinite(item.startMs)
        && item.startMs <= targetMs && targetMs < item.startMs + item.durationMs)
      if (phrase && manifest.jobId) {
        playbackMode.handlePhraseMiss(editorTrack.id, phrase.phraseIndex, manifest.jobId)
        vocalManifestController.prioritizePhraseDownload(editorTrack.id, phrase.phraseIndex, phrase)
      } else {
        await onResumeBufferedPlayback?.()
      }
    }
    if (runtimeTime != null) return moved
    const canSyncRuntime = editorTrack
      && isVoiceRuntimeSource(editorTrack.playbackState?.assignedSourceId)
      && taskCoordinator.isRuntimeAttachedTo(editorTrack.id)

    if (!canSyncRuntime) return moved

    const bridge = getBridge?.()
    if (!bridge) return moved

    await bridge.seekTo(targetTime)
    logger?.info?.('运行时定位同步完成', {
      trackId: editorTrack.id,
      targetTime,
    })
    return moved
  }
}
