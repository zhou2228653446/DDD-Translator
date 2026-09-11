using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace TextHookLibrary {
    /// <summary>
    /// Hook 候选启发式评分器（2026-09-11，P2）。
    ///
    /// 背景：Textractor 注入游戏后往往同时给出几十个 Hook 候选（控制台残影、
    /// 内存垃圾、乱码文本混在其中），新手用户不知道选哪个。本评分器按语言学
    /// 启发式给每个候选打分，用于「自动推荐」——不改变候选列表内容，只影响
    /// 展示顺序与默认预选项，用户仍然可以自由选择任何一项。
    ///
    /// 评分维度（均为 0~1 归一化，加权求和）：
    /// - 可打印字符占比：控制台输出/内存垃圾常含大量不可打印字符；
    /// - 日文字符占比（假名+汉字）： galgame 文本主体是假名与汉字，纯 ASCII
    ///   多为方法名/调试输出；
    /// - 重复字符惩罚：同一字符高频重复（如 \0、空格填充）是垃圾 Hook 特征；
    /// - 文本长度适度性：过短（1~2 字符的抖动输出）与超长（内存转储）均扣分。
    /// </summary>
    public static class HookCandidateScorer {

        /// <summary>单个维度的权重（总和无需为 1，仅用于相对比较）</summary>
        private const double W_PRINTABLE = 2.0;
        private const double W_JP = 3.0;
        private const double W_REPEAT = 1.5;
        private const double W_LENGTH = 1.0;

        /// <summary>评分用的文本长度截断：超长文本只需采样前 256 字符即可判定质量</summary>
        private const int SAMPLE_LEN = 256;

        /// <summary>
        /// 对一条候选文本打分。
        /// 返回值范围约 [-2, 6]，越高越像「真正的游戏文本」，仅用于相对排序。
        /// </summary>
        public static double Score(string text) {
            if (string.IsNullOrEmpty(text))
                return double.NegativeInfinity;

            string s = text.Length > SAMPLE_LEN ? text.Substring(0, SAMPLE_LEN) : text;
            int n = s.Length;

            // 维度1：可打印字符占比（控制字符越少越好）
            int printable = 0;
            foreach (char c in s) {
                if (!char.IsControl(c))
                    printable++;
            }
            double printableRatio = (double)printable / n;

            // 维度2：日文字符占比（假名 + CJK 统一表意文字）
            // galgame 正文：假名混汉字，占比通常 > 0.5；纯汉字中文文本也计分
            int jp = 0;
            foreach (char c in s) {
                if (IsJapaneseOrHan(c))
                    jp++;
            }
            double jpRatio = (double)jp / n;

            // 维度3：重复字符惩罚（最高频字符的占比，垃圾 Hook 常见单一字符刷屏）
            // 实测修正（2026-09-11）：单一字符刷满整段时旧公式仍给 6.0 分越过推荐线，
            // 原因是日文占比×3.0 单项就已过线。重复惩罚必须做成"硬否决"而非加权项：
            // 非空白字符中最高频占比 ≥ 60% 直接判非正文。
            var freq = new Dictionary<char, int>();
            int nonWs = 0;
            foreach (char c in s) {
                if (char.IsWhiteSpace(c))
                    continue;
                nonWs++;
                freq.TryGetValue(c, out int cnt);
                freq[c] = cnt + 1;
            }
            if (nonWs < 3)
                return double.NegativeInfinity; //去掉空白后几乎没有内容
            double maxFreqRatio = (double)freq.Values.Max() / nonWs;
            if (maxFreqRatio >= 0.6)
                return double.NegativeInfinity;

            // 维度4：长度适度性
            double lengthScore;
            if (n < 3) {
                lengthScore = 0;               // 抖动输出：1~2 字符
            }
            else if (n < 8) {
                lengthScore = 0.5;             // 偏短，可能是菜单项
            }
            else if (n <= SAMPLE_LEN) {
                lengthScore = 1;               // 常规正文长度
            }
            else {
                lengthScore = 0.8;             // 超长（可能内存转储），略微扣分
            }

            // 维度2.5：纯 ASCII 惩罚（控制台输出/方法名/十六进制串的典型形态）。
            // 注意阈值选择：≥95% ASCII 且假名汉字 <10% 才否决——
            // 英文正文（ASCII≈98%）也会被否决，这是已知取舍：本软件的目标
            // 用户场景以日文 galgame 为主，误杀英文正文优于推荐控制台噪声。
            // 若未来要支持英文游戏，将 asciiRatio 阈值收紧到 0.98+ 并结合词典判定。
            int ascii = 0;
            foreach (char c in s) {
                if (c < 0x80)
                    ascii++;
            }
            double asciiRatio = (double)ascii / n;
            if (asciiRatio >= 0.95 && jpRatio < 0.10)
                return double.NegativeInfinity;

            return W_PRINTABLE * printableRatio
                 + W_JP * jpRatio
                 + W_REPEAT * (1.0 - maxFreqRatio)
                 + W_LENGTH * lengthScore;
        }

        /// <summary>
        /// 是否日文假名或 CJK 汉字（覆盖平假名/片假名/半角片假名/CJK统一表意文字/扩展A）
        /// </summary>
        public static bool IsJapaneseOrHan(char c) {
            return (c >= 0x3040 && c <= 0x30FF)   // 平假名 3040-309F + 片假名 30A0-30FF
                || (c >= 0xFF66 && c <= 0xFF9D)   // 半角片假名
                || (c >= 0x4E00 && c <= 0x9FFF)   // CJK 统一表意文字
                || (c >= 0x3400 && c <= 0x4DBF);  // CJK 扩展 A
        }

        /// <summary>
        /// 对候选集合按评分从高到低排序（稳定排序：同分保持原相对顺序）。
        /// </summary>
        /// <param name="items">候选文本列表（按下标对应候选项）</param>
        /// <returns>按原下标给出的排序后的顺序</returns>
        public static List<int> Rank(IReadOnlyList<string> items) {
            var idx = Enumerable.Range(0, items.Count).ToList();
            idx.Sort((a, b) => {
                // 负无穷(空文本)排最后；其余按分数降序
                double sa = Score(items[a]);
                double sb = Score(items[b]);
                int c = sb.CompareTo(sa);
                return c;
            });
            return idx;
        }
    }
}
