using System;
using System.Collections.Generic;

namespace SQLHelperLibrary
{
    /// <summary>
    /// 单个游戏的 OCR 档案。与 game_library 分表存储，避免影响既有 13 列固定下标读取。
    /// </summary>
    public class OCRProfile
    {
        /// <summary>关联的游戏ID（game_library.gameid）</summary>
        public int GameID;

        /// <summary>框选时的基准宽（客户区或全屏）</summary>
        public int BaseW;

        /// <summary>框选时的基准高</summary>
        public int BaseH;

        /// <summary>框选矩形X（基准坐标系下的像素值）</summary>
        public int X;

        /// <summary>框选矩形Y</summary>
        public int Y;

        /// <summary>框选矩形宽</summary>
        public int W;

        /// <summary>框选矩形高</summary>
        public int H;

        /// <summary>是否全屏截图模式（当前恒为 false，全屏模式不持久化，保留字段便于扩展）</summary>
        public bool IsAllWin;

        /// <summary>ImageProcFunc 处理方法键，如 ImgFunc_OTSU</summary>
        public string ImgProc;

        /// <summary>OCR 源语言，如 jpn / eng</summary>
        public string Lang;

        /// <summary>触发键序列化："K:键码"=键盘 / "M:L"=鼠标左键 / "M:R"=鼠标右键</summary>
        public string HotKey;

        /// <summary>OCR 延时（毫秒）</summary>
        public int Delay;
    }

    public static class OCRProfileHelper
    {
        // 复用 GameLibraryHelper 的数据库连接（同一个 MisakaGameLibrary.sqlite），
        // 通过属性引用保证首次访问时 GameLibraryHelper 的静态构造器已建好库。
        private static SQLHelper Sql => GameLibraryHelper.sqlHelper;

        static OCRProfileHelper()
        {
            var id = Sql.ExecuteSql(
                "CREATE TABLE IF NOT EXISTS ocr_profile(" +
                "gameid INTEGER PRIMARY KEY," +
                "base_w INTEGER, base_h INTEGER," +
                "area_x INTEGER, area_y INTEGER, area_w INTEGER, area_h INTEGER," +
                "isallwin INTEGER," +
                "imgproc TEXT, lang TEXT," +
                "hotkey TEXT, delay INTEGER);");
            if (id == -1)
            {
                throw new Exception("初始化OCR档案表发生错误，数据库错误代码:\n" + Sql.GetLastError());
            }
        }

        /// <summary>
        /// 整行覆盖保存（INSERT OR REPLACE）。2026-09-11 参数化：热键串等文本不再拼接进 SQL。
        /// </summary>
        public static void Save(OCRProfile p)
        {
            if (p == null || p.GameID <= 0)
                return;

            Sql.ExecuteSql(
                "INSERT OR REPLACE INTO ocr_profile VALUES(" +
                "@gid,@base_w,@base_h,@x,@y,@w,@h,@isallwin,@imgproc,@lang,@hotkey,@delay);",
                new Dictionary<string, object> {
                    { "@gid", p.GameID }, { "@base_w", p.BaseW }, { "@base_h", p.BaseH },
                    { "@x", p.X }, { "@y", p.Y }, { "@w", p.W }, { "@h", p.H },
                    { "@isallwin", p.IsAllWin },
                    { "@imgproc", p.ImgProc }, { "@lang", p.Lang }, { "@hotkey", p.HotKey },
                    { "@delay", p.Delay }
                });
        }

        /// <summary>
        /// 读取档案；无记录或表错误返回 null。
        /// </summary>
        public static OCRProfile Get(int gameID)
        {
            var ls = Sql.ExecuteReader_OneLine(
                "SELECT base_w,base_h,area_x,area_y,area_w,area_h,isallwin,imgproc,lang,hotkey,delay " +
                "FROM ocr_profile WHERE gameid = @gid;", 11,
                new Dictionary<string, object> { { "@gid", gameID } });

            if (ls == null || ls.Count == 0)
                return null;

            try
            {
                return new OCRProfile
                {
                    GameID   = gameID,
                    BaseW    = int.Parse(ls[0]),
                    BaseH    = int.Parse(ls[1]),
                    X        = int.Parse(ls[2]),
                    Y        = int.Parse(ls[3]),
                    W        = int.Parse(ls[4]),
                    H        = int.Parse(ls[5]),
                    IsAllWin = ls[6] == "1",
                    ImgProc  = ls[7],
                    Lang     = ls[8],
                    HotKey   = ls[9],
                    Delay    = int.Parse(ls[10])
                };
            }
            catch (FormatException)
            {
                // 档案数据损坏时按无档案处理，调用方会回落到向导
                return null;
            }
        }

        /// <summary>
        /// 删除档案（删除游戏时级联调用，防孤儿行）。
        /// </summary>
        public static bool Delete(int gameID) =>
            Sql.ExecuteSql("DELETE FROM ocr_profile WHERE gameid = @gid;",
                new Dictionary<string, object> { { "@gid", gameID } }) != -1;
    }
}
