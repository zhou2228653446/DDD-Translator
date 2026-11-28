extern alias Tesseract;
using tesseract = Tesseract.TesseractOCR;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace OCRLibrary
{
    public class TesseractOCR : OCREngine
    {
        private string srcLangCode;  //OCR识别语言 jpn=日语 eng=英语
        private tesseract.Engine engine;

        public override Task<string> OCRProcessAsync(Bitmap img)
        {
            try
            {
                var stream = new MemoryStream();
                img.Save(stream, ImageFormat.Bmp);
                var pix = tesseract.Pix.Image.LoadFromMemory(stream);

                var recog = engine.Process(pix);
                string text = recog.Text;
                stream.Dispose();
                recog.Dispose();
                
                return Task.FromResult(text);
            }
            catch (Exception ex)
            {
                errorInfo = ex.Message;
                return Task.FromResult<string>(null);
            }
        }

        public Task<List<OcrTextBlock>> RecognizeWithBoundsAsync(Bitmap img)
        {
            var blocks = new List<OcrTextBlock>();
            if (img == null)
            {
                errorInfo = "输入图片为空";
                return Task.FromResult(blocks);
            }
            if (engine == null && !OCR_Init("", ""))
                return Task.FromResult(blocks);

            try
            {
                using var stream = new MemoryStream();
                img.Save(stream, ImageFormat.Bmp);
                using var pix = tesseract.Pix.Image.LoadFromMemory(stream);
                using var recog = engine.Process(pix);
                using var layout = recog.Layout;

                foreach (var block in layout)
                {
                    string txt = block.Text?.Trim() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(txt) || !block.BoundingBox.HasValue)
                        continue;

                    var bb = block.BoundingBox.Value;
                    if (bb.Width <= 0 || bb.Height <= 0)
                        continue;

                    int nonEmptyLines = 0;
                    foreach (var ln in txt.Split('\n'))
                    {
                        if (!string.IsNullOrWhiteSpace(ln))
                            nonEmptyLines++;
                    }
                    int lineCnt = Math.Max(1, nonEmptyLines);

                    blocks.Add(new OcrTextBlock
                    {
                        Bounds = new Rectangle(bb.X1, bb.Y1, bb.Width, bb.Height),
                        Text = txt,
                        LineCount = lineCnt,
                        SourceLineHeight = (float)bb.Height / lineCnt,
                        IsVertical = lineCnt == 1 && bb.Height > bb.Width * 2.2 && txt.Length >= 2
                    });
                }

                errorInfo = null;
            }
            catch (Exception ex)
            {
                errorInfo = ex.Message;
            }

            return Task.FromResult(blocks);
        }

        public override bool OCR_Init(string param1 = "", string param2 = "")
        {
            try
            {
                engine = new tesseract.Engine(Environment.CurrentDirectory + "\\tessdata", srcLangCode);
                return true;
            }
            catch(Exception ex)
            {
                errorInfo = ex.Message;
                return false;
            }
        }

        public override void SetOCRSourceLang(string lang)
        {
            srcLangCode = lang;
        }
    }
}
