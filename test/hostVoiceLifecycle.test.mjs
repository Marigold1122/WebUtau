import assert from 'node:assert/strict'
import { test } from 'node:test'
import { ProjectDocumentStore } from '../src/host/project/ProjectDocumentStore.js'
import { TrackTaskCoordinator } from '../src/host/services/TrackTaskCoordinator.js'
import { VocalManifestController } from '../src/host/controllers/VocalManifestController.js'
import { createHostBridgeHandlers } from '../src/host/app/createHostBridgeHandlers.js'
import { createVoicebankChangeHandler } from '../src/host/app/createVoicebankChangeHandler.js'
import { createTransportSeekHandler } from '../src/host/app/createTransportSeekHandler.js'
import { PlaybackMode } from '../src/host/transport/PlaybackMode.js'

function setup(open = true) {
  const store = new ProjectDocumentStore()
  const phrases = [0, 1].map((index) => ({ index, inputHash: 'h' + index, startTime: index, endTime: index + 1 }))
  const snapshot = { trackId: 't', jobId: 'old', phrases, pitchData: { pitchCurve: [60] } }
  store.setProject({
    editorTrackId: open ? 't' : null,
    tracks: [{
      id: 't', revision: 3, singerId: 'a', languageCode: 'ja', voiceSnapshot: snapshot,
      playbackState: { assignedSourceId: 'vocal' },
      jobRef: { revision: 3, taskId: 'task', jobId: 'old', status: 'completed' },
      prepState: { status: 'ready' }, renderState: { status: 'completed' },
      vocalManifest: {
        revision: 3, jobId: 'old', status: 'completed',
        phraseStates: phrases.map(({ index, inputHash }) => ({
          phraseIndex: index, inputHash, status: 'available', startMs: index * 1000, durationMs: 1000,
        })),
      },
    }],
  })
  const track = store.getTrack('t')
  const calls = []
  const taskCoordinator = new TrackTaskCoordinator(store, { cancelJob: (id) => calls.push(id) })
  const vocalManifestController = new VocalManifestController({
    store, assetRegistry: { releaseTrack: () => calls.push('释放'), ensurePhraseAsset: async () => ({ buffer: {} }) },
  })
  const options = {
    store, taskCoordinator, vocalManifestController, render() {}, getActiveGateTrackId: () => 't',
    view: { setStatus() {}, updateTrackSynthesisOverlay() {} },
    prepWaiters: { resolve: (_, result) => calls.push(result.ok) },
  }
  return { ...options, track, snapshot, calls, handlers: createHostBridgeHandlers(options) }
}

test('改词与撤回只失效哈希变动的短语，拒绝已解绑任务', () => {
  const { handlers, track, snapshot, calls } = setup()
  for (const inputHash of ['改词', 'h0']) {
    handlers.onEditorDirty({ ...snapshot, phrases: [{ ...snapshot.phrases[0], inputHash }, snapshot.phrases[1]] })
    assert.equal(track.jobRef.jobId, 'old')
    assert.equal(track.jobRef.phase, 'rendering')
    assert.equal(track.prepState.status, 'ready')
    assert.equal(track.vocalManifest.revision, 3)
    assert.deepEqual(track.vocalManifest.phraseStates.map((p) => p.status), ['pending', 'available'])
  }
  handlers.onEditorDirty({ ...snapshot, jobId: '已解绑' })
  assert.equal(track.voiceSnapshot.jobId, 'old')
  assert.deepEqual(calls, [])
  handlers.onEditorDirty({ ...snapshot, jobId: null })
  assert.equal(track.jobRef.jobId, null)
  assert.deepEqual(calls, ['释放'])
})

for (const open of [true, false]) {
  test(`切声库取消旧任务并重置缓存，编辑器${open ? '打开时立即重新绑定' : '关闭时保持空闲'}`, async () => {
    const ctx = setup(open)
    const { track, taskCoordinator, handlers, calls } = ctx
    const change = createVoicebankChangeHandler({
      ...ctx, stopPlayback() {}, invalidateVoiceConversion() {}, ensureRuntimeAvailableForTrack() {},
      importService: { buildVoiceSnapshot: (track) => track.voiceSnapshot },
      bridge: {
        loadTrack: (snapshot) => assert.equal(snapshot.jobId, null),
        startSynthesis: ({ singerId }) => {
          assert.equal(singerId, 'b')
          assert.equal(taskCoordinator.matchesActiveTask('t', null), true)
          handlers.onJobSubmitted({ trackId: 't', jobId: 'new' })
        },
      },
    })
    await change('b')
    assert.ok(calls.includes('old') && calls.includes('释放'))
    assert.equal(track.revision, 4)
    assert.equal(track.vocalManifest.jobId, open ? 'new' : null)
    assert.equal(track.jobRef.jobId, open ? 'new' : null)
    assert.equal(track.prepState.status, open ? 'queued' : 'idle')
  })
}

for (const success of [true, false]) {
  test(`失败重试清空旧任务，音频先完成后等待音高${success ? '成功' : '最终失败'}`, () => {
    const { handlers, taskCoordinator, track, calls, snapshot } = setup()
    track.jobRef.status = 'failed'
    track.prepState.status = 'queued'
    taskCoordinator.beginPrediction('t', 'open')
    assert.equal(track.jobRef.jobId, null)
    handlers.onJobSubmitted({ trackId: 't', jobId: 'new' })
    handlers.onRenderComplete({ ...snapshot, jobId: 'new', pitchData: null })
    handlers.onPredictionReady(snapshot)
    assert.deepEqual(calls, [])
    assert.equal(track.prepState.status, 'queued')
    if (success) handlers.onPredictionReady({ ...snapshot, jobId: 'new' })
    else handlers.onRenderFailed({ trackId: 't', jobId: 'new', error: '音高请求失败' })
    assert.deepEqual(calls, [success])
    assert.equal(track.jobRef.status, success ? 'completed' : 'failed')
    assert.equal(track.prepState.status, success ? 'ready' : 'failed')
  })
}

test('缓冲中定位改为等待目标短语，旧下载不能续播', async () => {
  const { store, taskCoordinator } = setup()
  const playbackMode = new PlaybackMode()
  playbackMode.setEditorOpen('t')
  playbackMode.handlePhraseMiss('t', 0, 'old')
  const priority = []
  const seek = createTransportSeekHandler({
    store, taskCoordinator, playbackMode,
    transportCoordinator: { seekToTime: async () => true },
    vocalManifestController: { prioritizePhraseDownload: (id, index) => priority.push([id, index]) },
  })
  const moved = seek(120)
  assert.equal(playbackMode.handlePhraseReady(0, 'old').action, 'none')
  await moved
  assert.deepEqual(priority, [['t', 1]])
  assert.equal(playbackMode.handlePhraseReady(1, 'old').action, 'resume')
})
