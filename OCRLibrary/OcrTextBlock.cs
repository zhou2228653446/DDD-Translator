using System;
using System.Collections.Generic;
using System.Drawing;

namespace OCRLibrary
{
    public enum OcrTextAlignment
    {
        Auto = 0,
        Left = 1,
        Center = 2,
        Right = 3
    }

    public readonly struct OcrCharSpan
    {
        public char Char { get; }
        public float LeftRel { get; }
        public float RightRel { get; }

        public OcrCharSpan(char ch, float leftRel, float rightRel)
        {
            Char = ch;
            LeftRel = Math.Max(0f, Math.Min(1f, leftRel));
            RightRel = Math.Max(LeftRel, Math.Min(1f, rightRel));
        }
    }

    public class OcrTextBlock
    {
        public Rectangle Bounds { get; set; }
        public string Text { get; set; } = string.Empty;
        public string TranslatedText { get; set; } = string.Empty;
        public OcrTextAlignment Alignment { get; set; } = OcrTextAlignment.Auto;
        public int LineCount { get; set; } = 1;
        public float SourceLineHeight { get; set; }
        public bool IsBoldHint { get; set; }
        public bool IsVertical { get; set; }
        public int ForegroundArgb { get; set; }
        public List<OcrCharSpan>? CharSpans { get; set; }

        public OcrTextBlock Clone() => new OcrTextBlock
        {
            Bounds = Bounds,
            Text = Text,
            TranslatedText = TranslatedText,
            Alignment = Alignment,
            LineCount = LineCount,
            SourceLineHeight = SourceLineHeight,
            IsBoldHint = IsBoldHint,
            IsVertical = IsVertical,
            ForegroundArgb = ForegroundArgb,
            CharSpans = CharSpans != null ? new List<OcrCharSpan>(CharSpans) : null
        };

        public IReadOnlyList<OcrCharSpan> GetOrBuildCharSpans()
        {
            string txt = Text ?? string.Empty;
            if (CharSpans != null && CharSpans.Count == txt.Length)
                return CharSpans;

            var spans = BuildWeightedCharSpans(txt, 0f, 1f);
            CharSpans = spans;
            return spans;
        }

        public static List<OcrCharSpan> BuildWeightedCharSpans(string txt, float startRel, float endRel)
        {
            var spans = new List<OcrCharSpan>(txt.Length);
            if (string.IsNullOrEmpty(txt)) return spans;

            float range = Math.Max(0.001f, endRel - startRel);
            float totalW = 0f;
            var weights = new float[txt.Length];
            for (int i = 0; i < txt.Length; i++)
            {
                weights[i] = EstimateCharWeight(txt[i]);
                totalW += weights[i];
            }
            if (totalW <= 0f) totalW = 1f;

            float acc = 0f;
            for (int i = 0; i < txt.Length; i++)
            {
                float l = startRel + range * (acc / totalW);
                acc += weights[i];
                float r = startRel + range * (acc / totalW);
                spans.Add(new OcrCharSpan(txt[i], l, r));
            }
            return spans;
        }

        public static List<OcrCharSpan> BuildCharSpansFromCenters(IReadOnlyList<(char Ch, float CenterRel)> centers)
        {
            int n = centers.Count;
            var spans = new List<OcrCharSpan>(n);
            if (n == 0) return spans;
            if (n == 1)
            {
                float c = Math.Max(0.05f, Math.Min(0.95f, centers[0].CenterRel));
                spans.Add(new OcrCharSpan(centers[0].Ch, Math.Max(0f, c - 0.35f), Math.Min(1f, c + 0.35f)));
                return spans;
            }

            float avgStep = Math.Max(0.01f, (centers[n - 1].CenterRel - centers[0].CenterRel) / (n - 1));
            for (int i = 0; i < n; i++)
            {
                float left = i == 0
                    ? Math.Max(0f, centers[0].CenterRel - avgStep * 0.65f)
                    : (centers[i - 1].CenterRel + centers[i].CenterRel) * 0.5f;
                float right = i == n - 1
                    ? Math.Min(1f, centers[n - 1].CenterRel + avgStep * 0.65f)
                    : (centers[i].CenterRel + centers[i + 1].CenterRel) * 0.5f;
                if (right < left)
                {
                    float mid = (left + right) * 0.5f;
                    left = mid;
                    right = mid;
                }
                spans.Add(new OcrCharSpan(centers[i].Ch, left, right));
            }
            return spans;
        }

        private static float EstimateCharWeight(char ch)
        {
            if (ch == ' ' || ch == '\t') return 0.55f;
            if (ch == 'i' || ch == 'l' || ch == 'I' || ch == '!' || ch == '|' || ch == '.' || ch == ',' || ch == ':' || ch == ';' || ch == '\'' || ch == '1')
                return 0.62f;
            if (ch <= 0x007E) return 1.0f;
            return 1.85f;
        }

        private sealed class MergedGroup
        {
            public Rectangle Bounds;
            public readonly List<Rectangle> Lines = new List<Rectangle>();
            public string Text = string.Empty;
            public bool IsVertical;
            public bool IsBoldHint;
            public int ForegroundArgb;

            public float MedianLineHeight()
            {
                if (Lines.Count == 0) return Bounds.Height;
                var heights = new List<int>(Lines.Count);
                for (int i = 0; i < Lines.Count; i++) heights.Add(Lines[i].Height);
                heights.Sort();
                return heights[heights.Count / 2];
            }
        }

        /// <summary>
        /// 将紧邻且字高/列对齐一致的多行 OCR 框合并为段落/气泡块，同时保留原文行高、行数与对齐推断
        /// </summary>
        public static List<OcrTextBlock> MergeNearbyLines(IReadOnlyList<OcrTextBlock> lines, int maxVerticalGap = 16)
        {
            var result = new List<OcrTextBlock>();
            if (lines == null || lines.Count == 0)
                return result;

            var sorted = new List<OcrTextBlock>(lines);
            sorted.Sort((a, b) =>
            {
                int cmp = a.Bounds.Top.CompareTo(b.Bounds.Top);
                return cmp != 0 ? cmp : a.Bounds.Left.CompareTo(b.Bounds.Left);
            });

            var groups = new List<MergedGroup>();

            foreach (var item in sorted)
            {
                if (string.IsNullOrWhiteSpace(item.Text) || item.Bounds.Width <= 0 || item.Bounds.Height <= 0)
                    continue;

                bool itemVertical = item.IsVertical || (item.Bounds.Height > item.Bounds.Width * 2.2 && item.Text.Trim().Length >= 2);
                float itemLineH = item.SourceLineHeight > 0 ? item.SourceLineHeight : item.Bounds.Height;

                bool merged = false;
                for (int i = groups.Count - 1; i >= 0; i--)
                {
                    var prev = groups[i];
                    if (prev.IsVertical || itemVertical)
                        continue;

                    float medianH = prev.MedianLineHeight();
                    // 字高差异超过 1.42 倍时不强行合并（避免把大标题和正文揉成一个框导致字号错乱）
                    if (Math.Max(itemLineH, medianH) > Math.Min(itemLineH, medianH) * 1.42f)
                        continue;

                    // 标题保护：首行明显更短且粗细/颜色或句式呈现独立标题特征时，不与下一行较长正文合并
                    if (prev.Lines.Count == 1 && prev.Bounds.Width < item.Bounds.Width * 0.78)
                    {
                        bool styleSplit = prev.IsBoldHint != item.IsBoldHint;
                        bool colorSplit = prev.ForegroundArgb != 0 && item.ForegroundArgb != 0 && ColorManhattan(prev.ForegroundArgb, item.ForegroundArgb) > 55;
                        bool gapHeaderSplit = (prev.Text.EndsWith("?") || prev.Text.EndsWith("？") || prev.Text.EndsWith(":") || prev.Text.EndsWith("："))
                                              && item.Bounds.Top - prev.Lines[0].Bottom >= Math.Max(6, (int)Math.Floor(medianH * 0.45));
                        if (styleSplit || colorSplit || gapHeaderSplit)
                            continue;
                    }

                    int lastBottom = prev.Lines[prev.Lines.Count - 1].Bottom;
                    int vGap = item.Bounds.Top - lastBottom;
                    int allowedGap = Math.Max(maxVerticalGap, (int)Math.Ceiling(medianH * 0.95f));
                    if (vGap < -(int)Math.Ceiling(medianH * 0.45f) || vGap > allowedGap)
                        continue;

                    int horizOverlap = Math.Min(prev.Bounds.Right, item.Bounds.Right) - Math.Max(prev.Bounds.Left, item.Bounds.Left);
                    int minWidth = Math.Min(prev.Bounds.Width, item.Bounds.Width);
                    int alignTol = Math.Max(14, (int)Math.Ceiling(medianH * 0.9f));

                    bool alignedEdgeOrCenter =
                        Math.Abs(prev.Bounds.Left - item.Bounds.Left) <= alignTol ||
                        Math.Abs(prev.Bounds.Right - item.Bounds.Right) <= alignTol ||
                        Math.Abs((prev.Bounds.Left + prev.Bounds.Right) * 0.5 - (item.Bounds.Left + item.Bounds.Right) * 0.5) <= alignTol;

                    bool closeHorizontally = horizOverlap >= (minWidth > 0 ? Math.Max(4, (int)(minWidth * 0.25)) : 4)
                                             || (horizOverlap >= -Math.Max(12, (int)medianH) && alignedEdgeOrCenter);

                    if (closeHorizontally)
                    {
                        prev.Bounds = Rectangle.Union(prev.Bounds, item.Bounds);
                        prev.Lines.Add(item.Bounds);
                        prev.Text = prev.Text + "\n" + item.Text.Trim();
                        merged = true;
                        break;
                    }
                }

                if (!merged)
                {
                    var grp = new MergedGroup
                    {
                        Bounds = item.Bounds,
                        Text = item.Text.Trim(),
                        IsVertical = itemVertical,
                        IsBoldHint = item.IsBoldHint,
                        ForegroundArgb = item.ForegroundArgb
                    };
                    grp.Lines.Add(item.Bounds);
                    groups.Add(grp);
                }
            }

            foreach (var g in groups)
            {
                float lineH = g.MedianLineHeight();
                OcrTextAlignment align = InferMultiLineAlignment(g.Lines, lineH);
                result.Add(new OcrTextBlock
                {
                    Bounds = g.Bounds,
                    Text = g.Text,
                    Alignment = align,
                    LineCount = g.Lines.Count,
                    SourceLineHeight = lineH,
                    IsBoldHint = g.IsBoldHint,
                    IsVertical = g.IsVertical,
                    ForegroundArgb = g.ForegroundArgb
                });
            }

            return result;
        }

        private static int ColorManhattan(int argb1, int argb2)
        {
            var c1 = Color.FromArgb(argb1);
            var c2 = Color.FromArgb(argb2);
            return Math.Abs(c1.R - c2.R) + Math.Abs(c1.G - c2.G) + Math.Abs(c1.B - c2.B);
        }

        private static OcrTextAlignment InferMultiLineAlignment(IReadOnlyList<Rectangle> lines, float medianH)
        {
            if (lines == null || lines.Count < 2)
                return OcrTextAlignment.Auto;

            int minW = int.MaxValue, maxW = int.MinValue;
            double sumLeft = 0, sumCenter = 0, sumRight = 0;

            for (int i = 0; i < lines.Count; i++)
            {
                var r = lines[i];
                if (r.Width < minW) minW = r.Width;
                if (r.Width > maxW) maxW = r.Width;
                sumLeft += r.Left;
                sumCenter += (r.Left + r.Right) * 0.5;
                sumRight += r.Right;
            }

            // 所有行宽度几乎相同时，靠外接框自身无法区分左/中/右对齐，交由整图上下文与像素分析判断
            if (maxW - minW < Math.Max(8.0, medianH * 0.55))
                return OcrTextAlignment.Auto;

            double n = lines.Count;
            double avgLeft = sumLeft / n;
            double avgCenter = sumCenter / n;
            double avgRight = sumRight / n;

            double varLeft = 0, varCenter = 0, varRight = 0;
            for (int i = 0; i < lines.Count; i++)
            {
                var r = lines[i];
                double dL = r.Left - avgLeft;
                double dC = (r.Left + r.Right) * 0.5 - avgCenter;
                double dR = r.Right - avgRight;
                varLeft += dL * dL;
                varCenter += dC * dC;
                varRight += dR * dR;
            }

            double stdLeft = Math.Sqrt(varLeft / n);
            double stdCenter = Math.Sqrt(varCenter / n);
            double stdRight = Math.Sqrt(varRight / n);

            double strictTol = Math.Max(5.0, medianH * 0.45);
            if (stdLeft <= strictTol && stdLeft <= stdCenter * 0.72 && stdLeft <= stdRight * 0.72)
                return OcrTextAlignment.Left;
            if (stdCenter <= strictTol && stdCenter <= stdLeft * 0.72 && stdCenter <= stdRight * 0.72)
                return OcrTextAlignment.Center;
            if (stdRight <= strictTol && stdRight <= stdLeft * 0.72 && stdRight <= stdCenter * 0.72)
                return OcrTextAlignment.Right;

            // 二选一兜底：明显一侧齐平（例如标准段末行较短的左对齐）
            double best = Math.Min(stdLeft, Math.Min(stdCenter, stdRight));
            if (best > Math.Max(14.0, medianH * 0.9))
                return OcrTextAlignment.Auto;

            if (best == stdLeft) return OcrTextAlignment.Left;
            if (best == stdCenter) return OcrTextAlignment.Center;
            return OcrTextAlignment.Right;
        }
    }
}
