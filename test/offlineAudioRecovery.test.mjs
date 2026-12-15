import assert from 'node:assert/strict'
import { test } from 'node:test'
import { OfflineAudioExporter, buildSampleTasks } from '../src/host/audio/export/OfflineAudioExporter.js'
import { getInstrumentSourceConfig } from '../src/host/audio/instruments/sourceCatalog.js'

test('离线采样支持单映射、轮奏变体和小提琴后缀，力度层键唯一', () => {
  for (const id of ['piano', 'drums', 'bass', 'guitar', 'violin']) {
    const config = getInstrumentSourceConfig(id)
    const tasks = buildSampleTasks(config)
    assert.ok(tasks.length > config.velocityLayers.length)
    assert.equal(new Set(tasks.map((item) => item.key)).size, tasks.length)
    assert.ok(tasks.every(({ url }) => url.startsWith(config.baseUrl) && url.endsWith('.mp3')))
    assert.match(tasks[0].url, /(_v1|-v1-r1|_pp_rr1|_p_rr1|_p)\.mp3$/)
  }
})

test('离线人声下载限制四并发，第六句失败则中止导出', async () => {
  let active = 0
  let peak = 0
  const track = {
    id: 't', duration: 2, playbackState: { assignedSourceId: 'vocal' },
    vocalManifest: {
      jobId: 'j',
      phraseStates: Array.from({ length: 12 }, (_, phraseIndex) => ({ phraseIndex, startMs: 0, durationMs: 100 })),
    },
  }
  const exporter = new OfflineAudioExporter({
    projectStore: { getProject: () => ({ tracks: [track] }) },
    vocalAssetRegistry: {
      getAsset: () => null,
      async ensurePhraseAsset(entry) {
        peak = Math.max(peak, ++active)
        await new Promise(setImmediate)
        active--
        if (entry.phraseIndex === 5) throw new Error('网络中断')
        return { buffer: {} }
      },
    },
  })
  await assert.rejects(exporter.exportWav({ trackIds: ['t'] }), /第 6 句下载失败/)
  assert.equal(peak, 4)
  track.vocalManifest.jobId = null
  await assert.rejects(exporter.exportWav({ trackIds: ['t'] }), /缺少合成任务/)
})
