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
using OCRLibrary;

namespace MisakaTranslator_WPF.SettingsPages
{
    /// <summary>
    /// OCRGeneralSettingsPage.xaml 的交互逻辑
    /// </summary>
    public partial class OCRGeneralSettingsPage : Page
    {

        public List<string> Langlist;

        public OCRGeneralSettingsPage()
        {
            InitializeComponent();
            OCRSourceCombox.ItemsSource = OCRCommon.GetOCRList();

            OCRSourceCombox.SelectedValue = Common.appSettings.OCRsource;
            UseVisionLlmCheckBox.IsChecked = Common.appSettings.UseVisionLlm;
            OCRHotKeyBox.Text = Common.appSettings.GlobalOCRHotkey;
            SnipHotKeyBox.Text = Common.appSettings.SnipHotkey;
            PinHotKeyBox.Text = Common.appSettings.PinHotkey;
            SelectionHotKeyBox.Text = Common.appSettings.SelectionTransHotkey;
            SnipIgnoreBox.Text = Common.appSettings.SnipIgnoreProcesses ?? "";

            foreach (ComboBoxItem item in BackfillModeCombo.Items)
            {
                if (string.Equals(item.Tag?.ToString(), Common.appSettings.DesktopBackfillMode, StringComparison.OrdinalIgnoreCase))
                {
                    BackfillModeCombo.SelectedItem = item;
                    break;
                }
            }
            if (BackfillModeCombo.SelectedItem == null && BackfillModeCombo.Items.Count > 1)
                BackfillModeCombo.SelectedIndex = 1;

            Langlist = ImageProcFunc.lstOCRLang.Keys.ToList();
            OCRLangCombox.ItemsSource = Langlist;
            for (int i = 0; i < Langlist.Count; i++)
            {
                if (ImageProcFunc.lstOCRLang[Langlist[i]] == Common.appSettings.GlobalOCRLang)
                {
                    OCRLangCombox.SelectedIndex = i;
                }
            }

            RefreshRapidModelStatus();
        }

        private void RefreshRapidModelStatus()
        {
            if (RapidModelManager.IsReady)
            {
                double mb = RapidModelManager.GetInstalledSizeBytes() / 1048576.0;
                RapidModelStatusText.Text = $"PP-OCRv4 离线高精度模型：已内置/就绪 ({mb:F1} MB)";
                RapidDownloadBtn.Content = "模型已就绪";
            }
            else
            {
                RapidModelStatusText.Text = "PP-OCRv4 离线高精度模型：未下载（当前本地提字将自动使用 WindowsOCR）";
                RapidDownloadBtn.Content = "一键下载 PP-OCRv4 模型 (~15.4 MB)";
            }
        }

        private async void RapidDownloadBtn_Click(object sender, RoutedEventArgs e)
        {
            RapidDownloadBtn.IsEnabled = false;
            var progress = new Progress<(string Stage, double Percent)>(p =>
            {
                RapidModelStatusText.Text = $"{p.Stage} ({p.Percent:F0}%)";
            });
            var (ok, msg) = await RapidModelManager.DownloadModelsAsync(progress);
            RapidDownloadBtn.IsEnabled = true;
            RefreshRapidModelStatus();
            if (ok)
                HandyControl.Controls.Growl.SuccessGlobal(msg);
            else
                HandyControl.Controls.Growl.WarningGlobal(msg);
        }

        private void OCRsourceCombox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            Common.appSettings.OCRsource = (string)OCRSourceCombox.SelectedValue;
            MainWindow.Instance?.RefreshWorkbenchStatus();
        }

        private void UseVisionLlmCheckBox_Click(object sender, RoutedEventArgs e)
        {
            Common.appSettings.UseVisionLlm = UseVisionLlmCheckBox.IsChecked == true;
            MainWindow.Instance?.RefreshWorkbenchStatus();
        }

        private void OCRHotKeyBox_KeyDown(object sender, KeyEventArgs e1)
        {
            string val = FormatHotkey(e1);
            ((TextBox)sender).Text = val;
            Common.appSettings.GlobalOCRHotkey = val;
            MainWindow.Instance?.ReloadGlobalHotKeys();
            MainWindow.Instance?.RefreshWorkbenchStatus();
            e1.Handled = true;
        }

        private void SnipHotKeyBox_KeyDown(object sender, KeyEventArgs e1)
        {
            string val = FormatHotkey(e1);
            ((TextBox)sender).Text = val;
            Common.appSettings.SnipHotkey = val;
            MainWindow.Instance?.ReloadGlobalHotKeys();
            MainWindow.Instance?.RefreshWorkbenchStatus();
            e1.Handled = true;
        }

        private void PinHotKeyBox_KeyDown(object sender, KeyEventArgs e1)
        {
            string val = FormatHotkey(e1);
            ((TextBox)sender).Text = val;
            Common.appSettings.PinHotkey = val;
            MainWindow.Instance?.ReloadGlobalHotKeys();
            MainWindow.Instance?.RefreshWorkbenchStatus();
            e1.Handled = true;
        }

        private void SelectionHotKeyBox_KeyDown(object sender, KeyEventArgs e1)
        {
            string val = FormatHotkey(e1);
            ((TextBox)sender).Text = val;
            Common.appSettings.SelectionTransHotkey = val;
            MainWindow.Instance?.ReloadGlobalHotKeys();
            MainWindow.Instance?.RefreshWorkbenchStatus();
            e1.Handled = true;
        }

        internal static string FormatHotkey(KeyEventArgs e1)
        {
            var e = ToWinforms(e1);
            if (e.KeyCode == System.Windows.Forms.Keys.Back || e.KeyCode == System.Windows.Forms.Keys.Delete)
                return string.Empty;

            var keyValue = new StringBuilder();
            if (e.Modifiers != 0)
            {
                if (e.Control)
                    keyValue.Append("Ctrl + ");
                if (e.Alt)
                    keyValue.Append("Alt + ");
                if (e.Shift)
                    keyValue.Append("Shift + ");
            }
            if ((e.KeyValue >= 33 && e.KeyValue <= 40)
                || (e.KeyValue >= 65 && e.KeyValue <= 90)
                || (e.KeyValue >= 112 && e.KeyValue <= 123))
            {
                keyValue.Append(e.KeyCode);
            }
            else if (e.KeyValue >= 48 && e.KeyValue <= 57)
            {
                keyValue.Append(e.KeyCode.ToString().Substring(1));
            }
            return keyValue.ToString();
        }

        /// <summary>
        /// 键盘事件转换
        /// </summary>
        /// <param name="keyEventArgs"></param>
        /// <returns></returns>
        public static System.Windows.Forms.KeyEventArgs ToWinforms(KeyEventArgs keyEventArgs)
        {
            var wpfKey = keyEventArgs.Key == Key.System ? keyEventArgs.SystemKey : keyEventArgs.Key;
            var winformModifiers = ToWinforms(keyEventArgs.KeyboardDevice.Modifiers);
            var winformKeys = (System.Windows.Forms.Keys)KeyInterop.VirtualKeyFromKey(wpfKey);
            return new System.Windows.Forms.KeyEventArgs(winformKeys | winformModifiers);
        }

        public static System.Windows.Forms.Keys ToWinforms(System.Windows.Input.ModifierKeys modifier)
        {
            var retVal = System.Windows.Forms.Keys.None;
            if (modifier.HasFlag(ModifierKeys.Alt))
            {
                retVal |= System.Windows.Forms.Keys.Alt;
            }
            if (modifier.HasFlag(ModifierKeys.Control))
            {
                retVal |= System.Windows.Forms.Keys.Control;
            }
            if (modifier.HasFlag(ModifierKeys.None))
            {
                // Pointless I know
                retVal |= System.Windows.Forms.Keys.None;
            }
            if (modifier.HasFlag(ModifierKeys.Shift))
            {
                retVal |= System.Windows.Forms.Keys.Shift;
            }
            if (modifier.HasFlag(ModifierKeys.Windows))
            {
                // Not supported lel
            }
            return retVal;
        }

        private void OCRLangCombox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            Common.appSettings.GlobalOCRLang = ImageProcFunc.lstOCRLang[Langlist[OCRLangCombox.SelectedIndex]];
        }

        private void BackfillModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (BackfillModeCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
                Common.appSettings.DesktopBackfillMode = tag;
        }

        private void SnipIgnoreBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            Common.appSettings.SnipIgnoreProcesses = SnipIgnoreBox.Text ?? "";
        }
    }
}