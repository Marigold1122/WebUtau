/**
 * 轻量级日语假名工具（<1KB，零字典依赖）
 *
 * 与 kanjiToKana.js 分离，避免纯假名/片假名歌词在「解析」时误下载 7.5MB 汉字读音字典。
 */

// 拗音小假名——跟随前一假名合为一拍
const COMBO_KANA = new Set('ゃゅょぁぃぅぇぉゎャュョァィゥェォヮ')

/** 片假名 → 平假名（标准 Unicode 偏移） */
export function katakanaToHiragana(str) {
  if (!str) return str
  return str.replace(/[\u30a1-\u30f6]/g, (ch) =>
    String.fromCharCode(ch.charCodeAt(0) - 0x60),
  )
}

/**
 * 按日语拍（モーラ）拆分假名文本。
 * 拗音小假名（ゃゅょ等）与前一假名合为一个单位，
 * 使拍数而非字符数与音符数对齐。
 *
 * 例: "きょう" → ["きょ","う"]（2 拍，非 3 字符）
 */
export function splitMorae(text) {
  const chars = [...text]
  const morae = []
  let i = 0
  while (i < chars.length) {
    let mora = chars[i]
    if (i + 1 < chars.length && COMBO_KANA.has(chars[i + 1])) {
      mora += chars[i + 1]
      i += 2
    } else {
      i++
    }
    morae.push(mora)
  }
  return morae
}
