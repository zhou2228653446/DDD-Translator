using SQLHelperLibrary;
using System;
using System.Collections.Generic;
using System.ComponentModel;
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
using TextHookLibrary;

namespace MisakaTranslator_WPF.GuidePages.Hook
{
    /// <summary>
    /// ChooseHookFuncPage.xaml 的交互逻辑
    /// </summary>
    public partial class ChooseHookFuncPage : Page
    {
        BindingList<TextHookData> lstData = new BindingList<TextHookData>();

        string LastCustomHookCode;

        int sum = 0;

        //P2 智能推荐：已自动预选过最高分候选则不再打扰用户
        bool autoRecommended = false;

        //P2 智能推荐：当前候选文本快照（用于重算推荐）
        readonly List<string> candidateTexts = new List<string>();

        public ChooseHookFuncPage()
        {
            InitializeComponent();

            LastCustomHookCode = "NULL";

            HookFunListView.ItemsSource = lstData;
            sum = 0;
            Common.textHooker.HFSevent += DataRecvEventHandler;
            Common.textHooker.StartHook(Convert.ToBoolean(Common.appSettings.AutoHook));
        }

        public void DataRecvEventHandler(object sender, HookSelectRecvEventArgs e) {

            //加一步判断防止卡顿，部分不可能使用的方法刷新速度过快，在几秒之内就能刷新超过100个，这时候就停止对他们的刷新,直接卸载这个方法

            Application.Current.Dispatcher.BeginInvoke((Action)(() =>
            {
                if (e.Index < sum)
                {
                    lstData[e.Index] = e.Data;
                    candidateTexts[e.Index] = e.Data?.Data;
                }
                else {
                    lstData.Add(e.Data);
                    candidateTexts.Add(e.Data?.Data);
                    sum++;
                    //P2 智能推荐：候选数量足够时自动预选最高分项（仅首次，之后由用户主导）
                    TryAutoRecommend();
                }
            }), System.Windows.Threading.DispatcherPriority.DataBind);

        }

        /// <summary>
        /// P2 智能推荐：当累计到 3 个以上候选时，用启发式评分器选出最像游戏文本的
        /// 一项并自动预选，同时给出提示。仅执行一次，之后完全由用户主导选择。
        /// </summary>
        private void TryAutoRecommend() {
            if (autoRecommended || sum < 3)
                return;
            autoRecommended = true;

            //尚未注入任何特殊码时才推荐（hookCodeList 非空说明处于重选/剪贴板等流程）
            if (Common.textHooker.HookCodeList.Count != 0)
                return;

            List<int> order = HookCandidateScorer.Rank(candidateTexts);
            int bestIdx = order.Count > 0 ? order[0] : -1;
            if (bestIdx < 0 || HookCandidateScorer.Score(candidateTexts[bestIdx]) < 3.0) {
                //最高分仍不像游戏文本（假名/汉字占比过低），不打扰用户
                return;
            }

            if (bestIdx >= 0 && bestIdx < lstData.Count && HookFunListView.SelectedIndex == -1) {
                HookFunListView.SelectedIndex = bestIdx;
                HookFunListView.ScrollIntoView(lstData[bestIdx]);
                HandyControl.Controls.Growl.Info(Application.Current.Resources["ChooseHookFuncPage_AutoRecommendHint"].ToString());
            }
        }

        private void AddHookBtn_Click(object sender, RoutedEventArgs e)
        {
            InputDrawer.IsOpen = true;
        }

        private async void ConfirmBtn_Click(object sender, RoutedEventArgs e)
        {
            if (HookFunListView.SelectedIndex != -1)
            {
                string hookAdd = lstData[HookFunListView.SelectedIndex].HookAddress;
                int pid = lstData[HookFunListView.SelectedIndex].GamePID;

                //先关闭对本窗口的输出（若正处于 Esc 暂停态，退订是幂等的；复位标志防止状态残留）
                Common.textHooker.HFSevent -= DataRecvEventHandler;
                pausedByEsc = false;

                //先要将需要用到的方法注明，再进行后续卸载操作
                Common.textHooker.AddHookCode(lstData[HookFunListView.SelectedIndex].HookCode);
                Common.textHooker.AddMisakaCode(lstData[HookFunListView.SelectedIndex].MisakaHookCode);

                List<string> usedHook = new List<string>();
                usedHook.Add(hookAdd);

                //用户开启了自动卸载
                if (Convert.ToBoolean(Common.appSettings.AutoDetach) == true) {
                    //async Task 不可 fire-and-forget：这里等它完成（内部已串行化，不会死锁）
                    await Common.textHooker.DetachUnrelatedHooks(pid, usedHook);
                }

                int sum = 0;
                for (int i = 0; i < lstData.Count; i++)
                {
                    if (lstData[i].HookCode == lstData[HookFunListView.SelectedIndex].HookCode)
                    {
                        sum++;
                    }

                    if (sum >= 2)
                    {
                        //往数据库写信息，下一次游戏启动需要重新选方法
                        if (Common.GameID != -1)
                        {
                            GameLibraryHelper.sqlHelper.ExecuteSql(
                                "UPDATE game_library SET isMultiHook = @v WHERE gameid = @gid;",
                                new Dictionary<string, object> { { "@v", "True" }, { "@gid", Common.GameID } });
                        }

                        break;
                    }
                }

                //不满足的游戏也应该记录一下
                if (sum <= 1)
                {
                    if (Common.GameID != -1)
                    {
                        GameLibraryHelper.sqlHelper.ExecuteSql(
                            "UPDATE game_library SET isMultiHook = @v WHERE gameid = @gid;",
                            new Dictionary<string, object> { { "@v", "False" }, { "@gid", Common.GameID } });
                    }
                }

                if (Common.GameID != -1)
                {
                    GameLibraryHelper.sqlHelper.ExecuteSql(
                        "UPDATE game_library SET transmode = @v WHERE gameid = @gid;",
                        new Dictionary<string, object> { { "@v", "1" }, { "@gid", Common.GameID } });
                    GameLibraryHelper.sqlHelper.ExecuteSql(
                        "UPDATE game_library SET hookcode = @v WHERE gameid = @gid;",
                        new Dictionary<string, object> { { "@v", lstData[HookFunListView.SelectedIndex].HookCode }, { "@gid", Common.GameID } });

                    if (LastCustomHookCode != "NULL")
                    {
                        MessageBoxResult result = HandyControl.Controls.MessageBox.Show(
                            Application.Current.Resources["ChooseHookFuncPage_MBOX_hookcodeConfirm_left"] + "\n" + LastCustomHookCode + "\n" + Application.Current.Resources["ChooseHookFuncPage_MBOX_hookcodeConfirm_right"],
                            Application.Current.Resources["MessageBox_Ask"].ToString(),
                            MessageBoxButton.YesNoCancel,
                            MessageBoxImage.Question);

                        if (result == MessageBoxResult.Yes)
                        {
                            //记录这个特殊码到数据库
                            GameLibraryHelper.sqlHelper.ExecuteSql(
                                "UPDATE game_library SET hookcode_custom = @v WHERE gameid = @gid;",
                                new Dictionary<string, object> { { "@v", LastCustomHookCode }, { "@gid", Common.GameID } });
                        }
                        else if (result == MessageBoxResult.No)
                        {
                            //返回界面，否则会自动进入下一个界面
                            return;
                        } else{
                            //不记录特殊码，但也要写NULL
                            GameLibraryHelper.sqlHelper.ExecuteSql(
                                "UPDATE game_library SET hookcode_custom = @v WHERE gameid = @gid;",
                                new Dictionary<string, object> { { "@v", "NULL" }, { "@gid", Common.GameID } });

                        }
                    }
                    else {
                        GameLibraryHelper.sqlHelper.ExecuteSql(
                            "UPDATE game_library SET hookcode_custom = @v WHERE gameid = @gid;",
                            new Dictionary<string, object> { { "@v", "NULL" }, { "@gid", Common.GameID } });
                    }

                }

                //使用路由事件机制通知窗口来完成下一步操作
                PageChangeRoutedEventArgs args = new PageChangeRoutedEventArgs(PageChange.PageChangeRoutedEvent, this)
                {
                    XamlPath = "GuidePages/Hook/ChooseTextRepairFuncPage.xaml"
                };
                this.RaiseEvent(args);
            }
            else {
                HandyControl.Controls.Growl.Error(Application.Current.Resources["ChooseHookFuncPage_NextErrorHint"].ToString());
            }


        }

        private void HookCodeConfirmBtn_Click(object sender, RoutedEventArgs e)
        {
            if (PIDTextBox.Text != "" && HookCodeTextBox.Text != "" && int.TryParse(PIDTextBox.Text, out int pid))
            {
                Common.textHooker.AttachProcessByHookCode(pid, HookCodeTextBox.Text).ContinueWith(
                    t => System.Diagnostics.Debug.WriteLine("[ChooseHookFuncPage] 特殊码注入失败：" + t.Exception),
                    System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
                LastCustomHookCode = HookCodeTextBox.Text;
                InputDrawer.IsOpen = false;
                HandyControl.Controls.Growl.Info(Application.Current.Resources["ChooseHookFuncPage_HookApplyHint"].ToString());
            }
            else {
                HandyControl.Controls.MessageBox.Show(Application.Current.Resources["ChooseHookFuncPage_HookApplyErrorHint"].ToString(), Application.Current.Resources["MessageBox_Error"].ToString());
            }
        }

        private void ExitBtn_Click(object sender, RoutedEventArgs e)
        {
            InputDrawer.IsOpen = false;
        }

        //Esc 暂停状态标志：true=已暂停（退订），false=刷新中（已订阅）
        bool pausedByEsc = false;

        private void Page_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape) {
                //2026-09-11 修正：原实现永久退订事件且无恢复路径，用户按一次 Esc 后
                //候选列表就再也不刷新，只能重走向导。改为 Esc 在 暂停/恢复 间切换。
                if (pausedByEsc) {
                    Common.textHooker.HFSevent += DataRecvEventHandler;
                    pausedByEsc = false;
                    HandyControl.Controls.Growl.Info(Application.Current.Resources["ChooseHookFuncPage_ResumeHint"].ToString());
                }
                else {
                    Common.textHooker.HFSevent -= DataRecvEventHandler;
                    pausedByEsc = true;
                    HandyControl.Controls.Growl.Warning(Application.Current.Resources["ChooseHookFuncPage_PauseHint"].ToString());
                }
                e.Handled = true;
            }

        }

        private void CannotfindHookBtn_Click(object sender, RoutedEventArgs e)
        {
            System.Diagnostics.Process.Start("https://github.com/hanmin0822/MisakaHookFinder");
        }
    }
}
