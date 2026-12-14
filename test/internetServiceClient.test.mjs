import test from 'node:test'
import assert from 'node:assert/strict'

import { encodeWavFile } from '../src/host/audio/export/encodeWavFile.js'
import {
  buildPredictionOverlayText,
  buildPredictionStatusText,
} from '../src/host/app/trackPredictionProgress.js'
import renderApi, { RenderApiError } from '../src/api/RenderApi.js'

test('trackPredictionProgress shows queue position and ETA when queued in internet mode', () => {
  const payload = { status: 'queued', queuePosition: 3, estimatedWaitSeconds: 42 }
  assert.equal(buildPredictionOverlayText(6, payload), '排队中（第 3 位，约 42 秒）')
  assert.equal(buildPredictionStatusText('主唱轨', 6, payload), '排队中（第 3 位，约 42 秒）: 主唱轨')
  assert.equal(buildPredictionOverlayText(6, { status: 'queued' }), '正在准备音轨 6%')
})

test('encodeWavFile appends standard RIFF LIST/INFO/ICMT chunk when comment is provided', async () => {
  const fakeBuffer = {
    numberOfChannels: 1,
    sampleRate: 44100,
    length: 4,
    getChannelData: () => new Float32Array([0, 0.25, -0.25, 0]),
  }
  const plain = await encodeWavFile(fakeBuffer, 16).arrayBuffer()
  assert.equal(plain.byteLength, 44 + 8)

  const labeled = await encodeWavFile(fakeBuffer, 16, { comment: 'AI Generated (WebUtau)' }).arrayBuffer()
  assert.ok(labeled.byteLength > plain.byteLength)
  const view = new DataView(labeled)
  const riffSize = view.getUint32(4, true)
  assert.equal(riffSize, labeled.byteLength - 8)
  const text = new TextDecoder().decode(new Uint8Array(labeled, 44 + 8))
  assert.ok(text.includes('LIST'))
  assert.ok(text.includes('INFO'))
  assert.ok(text.includes('ICMT'))
  assert.ok(text.includes('AI Generated (WebUtau)'))
})

test('RenderApi.getJobStatus throws structured RenderApiError on 429 with Retry-After', async () => {
  const originalFetch = globalThis.fetch
  globalThis.fetch = async () => ({
    ok: false,
    status: 429,
    headers: new Headers({ 'Retry-After': '7' }),
    json: async () => ({ error: '系统繁忙，请稍后再试', code: 'rate_limited' }),
  })
  try {
    await assert.rejects(
      () => renderApi.getJobStatus('abc123'),
      (err) => {
        assert.ok(err instanceof RenderApiError)
        assert.equal(err.status, 429)
        assert.equal(err.code, 'rate_limited')
        assert.equal(err.retryAfterSeconds, 7)
        assert.match(err.message, /繁忙/)
        return true
      },
    )
  } finally {
    globalThis.fetch = originalFetch
  }
})

test('RenderApi.heartbeat returns false on 404/410 and true on 200', async () => {
  const originalFetch = globalThis.fetch
  try {
    globalThis.fetch = async () => ({ ok: false, status: 410 })
    assert.equal(await renderApi.heartbeat('job-1'), false)
    globalThis.fetch = async () => ({ ok: true, status: 200 })
    assert.equal(await renderApi.heartbeat('job-1'), true)
  } finally {
    globalThis.fetch = originalFetch
  }
})
