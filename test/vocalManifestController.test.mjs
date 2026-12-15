import assert from 'node:assert/strict'
import { test } from 'node:test'
import { VocalManifestController } from '../src/host/controllers/VocalManifestController.js'
import { createVocalRenderManifest } from '../src/host/vocal/VocalRenderManifest.js'

function createStore(track) {
  return {
    track,
    getTrack(trackId) {
      return this.track?.id === trackId ? this.track : null
    },
    replaceTrackVocalManifest(trackId, manifest) {
      if (this.track?.id === trackId) this.track = { ...this.track, vocalManifest: manifest }
    },
  }
}

test('handlePhraseReady downloads a new asset when an available phrase gets a new inputHash', async () => {
  const track = {
    id: 'track-1',
    revision: 0,
    vocalManifest: {
      ...createVocalRenderManifest(),
      jobId: 'job-1',
      status: 'rendering',
      phraseStates: [
        {
          phraseIndex: 0,
          inputHash: 'h0',
          status: 'available',
          startMs: 0,
          durationMs: 500,
        },
      ],
    },
  }
  const store = createStore(track)
  const calls = []
  const controller = new VocalManifestController({
    store,
    assetRegistry: {
      ensurePhraseAsset: async (ref) => {
        calls.push(ref)
        return {
          ...ref,
          startMs: ref.startMs,
          durationMs: ref.durationMs,
          buffer: {},
        }
      },
    },
  })

  const changed = await controller.handlePhraseReady({
    trackId: 'track-1',
    jobId: 'job-1',
    phraseIndex: 0,
    inputHash: 'h0|phoneme:v2',
    startMs: 0,
    durationMs: 500,
  })

  assert.equal(changed, true)
  assert.equal(calls.length, 1)
  assert.equal(calls[0].inputHash, 'h0|phoneme:v2')
  assert.equal(store.track.vocalManifest.phraseStates[0].inputHash, 'h0|phoneme:v2')
  assert.equal(store.track.vocalManifest.phraseStates[0].status, 'available')
})

test('prioritizePhraseDownload jumps missing phrase to front and notifies onPhraseAvailable', async () => {
  const track = {
    id: 'track-1',
    revision: 0,
    vocalManifest: {
      ...createVocalRenderManifest(),
      jobId: 'job-1',
      status: 'completed',
      phraseStates: [
        { phraseIndex: 4, inputHash: 'h4', status: 'rendering', startMs: 40000, durationMs: 1600 },
      ],
    },
  }
  const store = createStore(track)
  const availableEvents = []
  let attempts = 0
  const controller = new VocalManifestController({
    store,
    assetRegistry: {
      hasAsset: () => false,
      ensurePhraseAsset: async (ref) => {
        attempts += 1
        return { ...ref, buffer: {} }
      },
    },
    onPhraseAvailable: (evt) => availableEvents.push(evt),
  })

  const scheduled = controller.prioritizePhraseDownload('track-1', 4)
  assert.equal(scheduled, true)
  await new Promise((r) => setTimeout(r, 20))
  assert.equal(attempts, 1)
  assert.equal(availableEvents.length, 1)
  assert.equal(availableEvents[0].phraseIndex, 4)
  assert.equal(store.track.vocalManifest.phraseStates[0].status, 'available')
})

for (const change of ['revision', 'inputHash']) {
  test(`在途下载遇到 ${change} 变化时禁止写回和续播`, async () => {
    const manifest = createVocalRenderManifest({ jobId: 'j', phrases: [{ inputHash: 'a' }] })
    const store = createStore({ id: 't', vocalManifest: manifest })
    const controller = new VocalManifestController({
      store, assetRegistry: { ensurePhraseAsset: async () => ({ buffer: {} }) },
      onPhraseAvailable: () => assert.fail('过期音频触发续播'),
    })
    const result = controller.handlePhraseReady({ trackId: 't', jobId: 'j', phraseIndex: 0, inputHash: 'a' })
    if (change === 'revision') manifest.revision++
    else manifest.phraseStates[0].inputHash = 'b'
    assert.equal(await result, false)
    assert.equal(store.track.vocalManifest.phraseStates[0].status, 'pending')
  })
}

test('短语下载重试三次后仅通知一次失败', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] })
  const store = createStore({ id: 't', vocalManifest: createVocalRenderManifest({ jobId: 'j', phrases: [{}] }) })
  const failures = []
  const error = new Error('下载失败')
  const registry = { ensurePhraseAsset: t.mock.fn(async () => { throw error }) }
  const controller = new VocalManifestController({ store, assetRegistry: registry, onPhraseFailed: (evt) => failures.push(evt) })
  controller.prioritizePhraseDownload('t', 0)
  for (const delay of [600, 1200, 2400, 4800]) {
    await new Promise(setImmediate)
    t.mock.timers.tick(delay)
  }
  assert.equal(registry.ensurePhraseAsset.mock.callCount(), 4)
  assert.deepEqual(failures, [{ trackId: 't', jobId: 'j', phraseIndex: 0, error }])
})
