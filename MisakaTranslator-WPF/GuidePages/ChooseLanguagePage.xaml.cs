using SQLHelperLibrary;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Shapes;
using SQLHelperLibrary;
using TranslatorLibrary;

namespace MisakaTranslator_WPF.GuidePages
{
    /// <summary>
    /// ChooseLanguagePage.xaml 的交互逻辑
    /// </summary>
    public partial class ChooseLanguagePage : Page
    {
        private readonly List<string> _langList;

        public ChooseLanguagePage()
        {
            InitializeComponent();

            _langList = CommonFunction.lstLanguage.Keys.ToList();
            SrcLangCombox.ItemsSource = _langList;
            DstLangCombox.ItemsSource = _langList;

            SrcLangCombox.SelectedIndex = 2;
            DstLangCombox.SelectedIndex = 0;
        }

        private void ConfirmBtn_Click(object sender, RoutedEventArgs e)
        {
            if (SrcLangCombox.SelectedIndex == DstLangCombox.SelectedIndex)
            {
                HandyControl.Controls.Growl.Error(Application.Current.Resources["ChooseLanguagePage_NextErrorHint"].ToString());
            }
            else {
                Common.UsingSrcLang = CommonFunction.lstLanguage[_langList[SrcLangCombox.SelectedIndex]];
                Common.UsingDstLang = CommonFunction.lstLanguage[_langList[DstLangCombox.SelectedIndex]];

                //写数据库信息（2026-09-11 参数化）
                if(Common.GameID != -1)
                {
                    var langArgs = new Dictionary<string, object> {
                        { "@gid", Common.GameID },
                        { "@src", Common.UsingSrcLang },
                        { "@dst", Common.UsingDstLang }
                    };
                    GameLibraryHelper.sqlHelper.ExecuteSql(
                        "UPDATE game_library SET src_lang = @src WHERE gameid = @gid;", langArgs);
                    GameLibraryHelper.sqlHelper.ExecuteSql(
                        "UPDATE game_library SET dst_lang = @dst WHERE gameid = @gid;", langArgs);

                    //OCR档案整体落库（区域+基准+识别配置+热键一次写入）；Hook流程此字段为null，Save自带保护
                    OCRProfileHelper.Save(Common.PendingOCRProfile);
                    Common.PendingOCRProfile = null;
                }

                //使用路由事件机制通知窗口来完成下一步操作
                PageChangeRoutedEventArgs args = new PageChangeRoutedEventArgs(PageChange.PageChangeRoutedEvent, this)
                {
                    XamlPath = "GuidePages/CompletationPage.xaml"
                };
                this.RaiseEvent(args);
            }
        }
    }
}
