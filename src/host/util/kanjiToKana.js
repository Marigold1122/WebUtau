/**
 * 日语汉字 → 平假名转换模块
 *
 * 使用构建时从 IPAdic 提取的静态读音字典，贪心最长匹配查表。
 * 无运行时 fetch，无外部依赖。字典随本模块一起打包，由 QuickLyricPanel
 * 的 dynamic import 触发延迟加载。
 */

import dict from './kanjiReadings.json'
import { katakanaToHiragana, splitMorae } from './kanaMora.js'

export { katakanaToHiragana, splitMorae }

const HAS_KANJI = /[\u4e00-\u9fff]/
const MAX_WORD_LEN = 22 // 字典最长词条 21 字符，留 1 余量

/** 将文本中的汉字转换为平假名 */
export function convertKanjiToKana(text) {
  if (!text) return text
  if (!HAS_KANJI.test(text)) return katakanaToHiragana(text)

  const chars = [...text]
  let result = ''
  let i = 0

  while (i < chars.length) {
    if (HAS_KANJI.test(chars[i])) {
      // 贪心最长匹配：从最长子串开始尝试查字典
      let matched = false
      const maxLen = Math.min(chars.length - i, MAX_WORD_LEN)
      for (let len = maxLen; len >= 1; len--) {
        const word = chars.slice(i, i + len).join('')
        const reading = dict[word]
        if (reading !== undefined) {
          result += reading
          i += len
          matched = true
          break
        }
      }
      if (!matched) {
        result += chars[i]
        i++
      }
    } else {
      result += chars[i]
      i++
    }
  }

  return katakanaToHiragana(result)
}
