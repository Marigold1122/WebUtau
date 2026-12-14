/**
 * 将 AudioBuffer 编码为 WAV 文件 Blob。
 * 支持 16 位和 24 位 PCM 编码，可选写入标准 RIFF LIST/INFO/ICMT 元数据标识（用于 AI 合成音频合规标注）。
 */
export function encodeWavFile(audioBuffer, bitDepth = 16, options = null) {
  if (!audioBuffer || typeof audioBuffer.getChannelData !== 'function') {
    throw new Error('无效的 AudioBuffer')
  }
  const safeBitDepth = bitDepth === 24 ? 24 : 16
  const numberOfChannels = audioBuffer.numberOfChannels
  const sampleRate = audioBuffer.sampleRate
  const length = audioBuffer.length
  const bytesPerSample = safeBitDepth / 8
  const blockAlign = numberOfChannels * bytesPerSample
  const dataByteLength = length * blockAlign
  const dataPad = dataByteLength % 2
  const headerSize = 44

  const commentText = typeof options?.comment === 'string' ? options.comment.trim() : ''
  let infoChunk = null
  if (commentText) {
    const encoded = new TextEncoder().encode(`${commentText}\0`)
    const icmtPad = encoded.length % 2
    const listPayloadLen = 4 + 8 + encoded.length + icmtPad
    infoChunk = new Uint8Array(8 + listPayloadLen)
    const infoView = new DataView(infoChunk.buffer)
    writeString(infoView, 0, 'LIST')
    infoView.setUint32(4, listPayloadLen, true)
    writeString(infoView, 8, 'INFO')
    writeString(infoView, 12, 'ICMT')
    infoView.setUint32(16, encoded.length, true)
    infoChunk.set(encoded, 20)
  }

  const totalByteLength = headerSize + dataByteLength + dataPad + (infoChunk ? infoChunk.byteLength : 0)
  const buffer = new ArrayBuffer(totalByteLength)
  const view = new DataView(buffer)

  writeString(view, 0, 'RIFF')
  view.setUint32(4, totalByteLength - 8, true)
  writeString(view, 8, 'WAVE')
  writeString(view, 12, 'fmt ')
  view.setUint32(16, 16, true)
  view.setUint16(20, 1, true)
  view.setUint16(22, numberOfChannels, true)
  view.setUint32(24, sampleRate, true)
  view.setUint32(28, sampleRate * blockAlign, true)
  view.setUint16(32, blockAlign, true)
  view.setUint16(34, safeBitDepth, true)
  writeString(view, 36, 'data')
  view.setUint32(40, dataByteLength, true)

  const channels = []
  for (let ch = 0; ch < numberOfChannels; ch++) {
    channels.push(audioBuffer.getChannelData(ch))
  }

  let offset = headerSize
  if (safeBitDepth === 16) {
    for (let i = 0; i < length; i++) {
      for (let ch = 0; ch < numberOfChannels; ch++) {
        const sample = Math.max(-1, Math.min(1, channels[ch][i] || 0))
        view.setInt16(offset, sample < 0 ? sample * 0x8000 : sample * 0x7FFF, true)
        offset += 2
      }
    }
  } else {
    for (let i = 0; i < length; i++) {
      for (let ch = 0; ch < numberOfChannels; ch++) {
        const sample = Math.max(-1, Math.min(1, channels[ch][i] || 0))
        const intSample = sample < 0 ? sample * 0x800000 : sample * 0x7FFFFF
        const clamped = Math.round(intSample)
        view.setUint8(offset, clamped & 0xFF)
        view.setUint8(offset + 1, (clamped >> 8) & 0xFF)
        view.setUint8(offset + 2, (clamped >> 16) & 0xFF)
        offset += 3
      }
    }
  }

  if (infoChunk) {
    new Uint8Array(buffer).set(infoChunk, headerSize + dataByteLength + dataPad)
  }

  return new Blob([buffer], { type: 'audio/wav' })
}

function writeString(view, offset, string) {
  for (let i = 0; i < string.length; i++) {
    view.setUint8(offset + i, string.charCodeAt(i))
  }
}
