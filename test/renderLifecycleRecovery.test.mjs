import assert from 'node:assert/strict'
import { test, beforeEach, afterEach } from 'node:test'
import renderApi from '../src/api/RenderApi.js'
import eventBus from '../src/core/EventBus.js'
import { EVENTS } from '../src/config/constants.js'
import phraseStore from '../src/core/PhraseStore.js'
import lyricEditor from '../src/modules/LyricEditor.js'
import manager from '../src/modules/RenderJobManager.js'

beforeEach((t) => {
  t.mock.method(console, 'log', () => {})
  t.mock.method(console, 'warn', () => {})
})

afterEach(() => {
  manager.reset()
  phraseStore.setJobId(null)
})

test('只改变中间音符的 MIDI 音高也要更新短语哈希', () => {
  const notes = [60, 62, 64].map((midi, time) => ({ midi, time, duration: 1 }))
  const initial = phraseStore._computeHashFromNotes(notes, '歌词')
  notes[1].midi++
  assert.notEqual(phraseStore._computeHashFromNotes(notes, '歌词'), initial)
})

test('重置前提交的任务迟到时清理孤儿任务，不绑定新轨', async (t) => {
  const pending = Promise.withResolvers()
  t.mock.method(renderApi, 'submitJob', () => pending.promise)
  const remove = t.mock.method(renderApi, 'deleteJob', async () => {})
  const submission = manager.submitMidi({}, 'a', 'ja')
  manager.reset()
  phraseStore.setJobId('new')
  pending.resolve({ jobId: 'old' })
  await submission
  assert.equal(phraseStore.getJobId(), 'new')
  assert.deepEqual(remove.mock.calls[0].arguments, ['old'])
  assert.equal(manager._pollingActive, false)
})

test('重开任务支持改词，歌词和音素编辑后均刷新音素', async (t) => {
  const timings = t.mock.method(renderApi, 'getPhonemeTimings', async () => ({ items: [] }))
  manager.restoreExistingJob('j', [{}])
  assert.equal(lyricEditor.canEdit(), true)
  manager.restartForEdit(1)
  manager.restartForPhonemeTimingEdit({ affectedIndices: [0], phraseCount: 1 })
  assert.equal(timings.mock.callCount(), 3)
})

test('改词碰到任务忙按短间隔退避，第四次成功', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] })
  phraseStore.setJobId('j')
  const busy = Object.assign(new Error('任务忙'), { status: 409, code: 'job_busy' })
  let calls = 0
  t.mock.method(renderApi, 'editNotes', async () => {
    if (++calls <= 3) throw busy
    return { phrases: [{ index: 0, notes: [{ position: 0, duration: 480, tone: 60, lyric: '新' }] }] }
  })
  t.mock.method(manager, 'restartForEdit', () => {})
  const edit = lyricEditor._enqueueEdit([{ action: 'lyric', position: 0, duration: 480, tone: 60 }], [{}])
  for (const delay of [150, 300, 600]) {
    await new Promise(setImmediate)
    t.mock.timers.tick(delay)
  }
  await edit
  assert.equal(calls, 4)
  assert.equal(phraseStore.getPhrase(0).notes[0].lyric, '新')
})

test('音高正文超时触发中止，损坏的 JSON 可以重试', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] })
  const fetchMock = t.mock.method(globalThis, 'fetch', async (_, { signal }) => ({
    ok: true,
    json: () => new Promise((_, reject) => signal.addEventListener('abort', () => reject(signal.reason))),
  }))
  const pending = renderApi.getPitch('j')
  await new Promise(setImmediate)
  t.mock.timers.tick(45000)
  await assert.rejects(pending, { status: 0 })
  fetchMock.mock.mockImplementation(async () => new Response('{'))
  await assert.rejects(renderApi.getPitch('j'), { status: 0 })
})

test('音高耗尽重试才发送终态失败事件', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] })
  phraseStore.setJobId('j')
  const failures = []
  const listener = (evt) => failures.push(evt)
  eventBus.on(EVENTS.JOB_FAILED, listener)
  t.after(() => eventBus.off(EVENTS.JOB_FAILED, listener))
  const pitch = t.mock.method(renderApi, 'getPitch', async () => { throw new Error('中断') })
  await manager._fetchPitch()
  for (const delay of [800, 1600, 3200]) {
    assert.equal(failures.length, 0)
    t.mock.timers.tick(delay)
    await new Promise(setImmediate)
  }
  assert.equal(pitch.mock.callCount(), 4)
  assert.equal(failures.length, 1)
})

test('密集进度不会推迟轮询，事件流断线最多重连三次', (t) => {
  t.mock.timers.enable({ apis: ['setTimeout', 'Date'] })
  phraseStore.setJobId('j')
  const events = t.mock.method(renderApi, 'openJobEvents', () => new EventTarget())
  const poll = t.mock.method(manager, '_poll', () => {})
  manager._pollingActive = true
  manager._openEventSourceIfSupported()
  for (let i = 0; i < 3; i++) {
    manager._eventSource.dispatchEvent(new Event('progress'))
    t.mock.timers.tick(100)
  }
  assert.equal(poll.mock.callCount(), 1)
  for (const delay of [1000, 2000, 4000, 8000]) {
    manager._eventSource.onerror()
    t.mock.timers.tick(delay)
  }
  assert.equal(events.mock.callCount(), 4)
})
