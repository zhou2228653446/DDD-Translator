#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using OCRLibrary;
using TranslatorLibrary;
using TranslatorLibrary.LLM;

namespace MisakaTranslator_WPF
{
    /// <summary>
    /// 一条龙配置引导助手：串联大模型 API 填入与测试、OCR 路线选择及环境检测、
    /// 图片回填策略与全局热键/托盘设置，一键保存生效。
    /// </summary>
    public partial class SetupWizardWindow : System.Windows.Window
    {
        private readonly LlmProfileManager _manager = LlmProfileManager.Shared;
        private int _stepIndex;
        private bool _isLoading;

        public SetupWizardWindow()
        {
            InitializeComponent();
            LoadInitialValues();
            SwitchStep(0);
        }

        private void LoadInitialValues()
        {
            _isLoading = true;
            try
            {
                // Step 1: LLM
                var providers = new List<ProviderPreset>();
                foreach (var group in ApiProviders.GroupOrder)
                    providers.AddRange(ApiProviders.All.Where(p => p.Group == group));
                ProviderCombo.ItemsSource = providers;

                var names = _manager.GetProfileNames();
                WizardProfileCombo.ItemsSource = names;

                string activeName = !string.IsNullOrWhiteSpace(Common.appSettings.OfficeLlmProfile) &&
                                    _manager.Profiles.ContainsKey(Common.appSettings.OfficeLlmProfile)
                    ? Common.appSettings.OfficeLlmProfile
                    : _manager.ActiveProfileName;
                WizardProfileCombo.Text = activeName;

                LoadProfileToUi(_manager.Profiles.TryGetValue(activeName, out var prof) ? prof : _manager.ActiveProfile);
                HttpProxyBox.Text = Common.appSettings.HttpProxy ?? "";

                string firstTrans = Common.appSettings.FirstTranslator ?? "";
                SetDefaultLlmCheck.IsChecked = string.IsNullOrWhiteSpace(firstTrans) ||
                                               firstTrans == "NoTranslate" ||
                                               firstTrans == nameof(LlmTranslator);

                // Step 2: OCR
                RefreshWinOcrDetectedLanguages();
                SelectComboByTag(OcrLangCombo, Common.appSettings.GlobalOCRLang, 0);

                if (Common.appSettings.UseVisionLlm)
                {
                    ModeVisionRadio.IsChecked = true;
                }
                else if (string.Equals(Common.appSettings.OCRsource, "WindowsOCR", StringComparison.OrdinalIgnoreCase))
                {
                    ModeWindowsOcrRadio.IsChecked = true;
                }
                else
                {
                    ModeOtherOcrRadio.IsChecked = true;
                    SelectComboByTag(OtherOcrCombo, Common.appSettings.OCRsource, 0);
                }
                UpdateOtherOcrPanelState();

                // Step 3: 回填 & 热键
                SelectComboByTag(BackfillModeCombo, Common.appSettings.DesktopBackfillMode, 0);
                SnipHotKeyBox.Text = Common.appSettings.SnipHotkey ?? "F1";
                PinHotKeyBox.Text = Common.appSettings.PinHotkey ?? "F3";
                OCRHotKeyBox.Text = Common.appSettings.GlobalOCRHotkey ?? "Ctrl + Alt + Q";
                SelectionHotKeyBox.Text = Common.appSettings.SelectionTransHotkey ?? "Alt + D";

                CloseMinimizeCheck.IsChecked = string.Equals(Common.appSettings.OnClickCloseButton, "Minimization", StringComparison.OrdinalIgnoreCase)
                                               || string.IsNullOrWhiteSpace(Common.appSettings.OnClickCloseButton);
                SilentStartCheck.IsChecked = Common.appSettings.SilentTrayStart;
            }
            finally
            {
                _isLoading = false;
            }
        }

        private void LoadProfileToUi(LlmConfig cfg)
        {
            var preset = ApiProviders.Find(cfg.Provider) ?? ApiProviders.Custom;
            ProviderCombo.SelectedItem = preset;
            ApiUrlBox.Text = cfg.ApiUrl;
            ApiKeyBox.Text = cfg.ApiKey;
            ModelCombo.ItemsSource = preset.Models;
            ModelCombo.Text = string.IsNullOrWhiteSpace(cfg.Model) ? preset.DefaultModel : cfg.Model;
            UpdateProviderHint(preset);
            UpdateWireWarning();
        }

        private LlmConfig ReadLlmConfigFromUi()
        {
            var preset = ProviderCombo.SelectedItem as ProviderPreset ?? ApiProviders.Custom;
            var baseCfg = _manager.Profiles.TryGetValue(WizardProfileCombo.Text.Trim(), out var existing)
                ? existing
                : _manager.ActiveProfile;

            return new LlmConfig
            {
                Provider = preset.Id,
                ApiUrl = ApiUrlBox.Text.Trim(),
                ApiKey = ApiKeyBox.Text.Trim(),
                Model = ModelCombo.Text.Trim(),
                AuthOverride = baseCfg.AuthOverride,
                SystemPrompt = string.IsNullOrWhiteSpace(baseCfg.SystemPrompt)
                    ? LlmConfig.DefaultTranslationSystemPrompt
                    : baseCfg.SystemPrompt,
                Temperature = baseCfg.Temperature,
                MaxTokens = baseCfg.MaxTokens > 0 ? baseCfg.MaxTokens : 2048,
                ContextHistoryCount = baseCfg.ContextHistoryCount
            };
        }

        private void WizardProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isLoading) return;
            if (WizardProfileCombo.SelectedItem is string name && _manager.Profiles.TryGetValue(name, out var cfg))
            {
                _isLoading = true;
                try { LoadProfileToUi(cfg); }
                finally { _isLoading = false; }
            }
        }

        private void ProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isLoading) return;
            if (ProviderCombo.SelectedItem is not ProviderPreset preset) return;

            if (!preset.IsCustom)
            {
                ApiUrlBox.Text = preset.Endpoint;
                ModelCombo.ItemsSource = preset.Models;
                ModelCombo.Text = preset.DefaultModel;
            }
            UpdateProviderHint(preset);
            UpdateWireWarning();
        }

        private void ApiUrlBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_isLoading) return;
            UpdateWireWarning();
        }

        private void UpdateProviderHint(ProviderPreset preset)
        {
            ConsoleBtn.IsEnabled = !string.IsNullOrWhiteSpace(preset.ConsoleUrl);
            var info = $"[{preset.Group}] {preset.WireLabel} | 认证：{preset.AuthLabel}";
            if (!string.IsNullOrWhiteSpace(preset.Note))
                info += $"  ·  {preset.Note}";
            ProviderHintText.Text = info;
        }

        private void UpdateWireWarning()
        {
            var warn = ApiProviders.WireWarning(ReadLlmConfigFromUi());
            if (string.IsNullOrWhiteSpace(warn))
            {
                WireWarningText.Visibility = Visibility.Collapsed;
            }
            else
            {
                WireWarningText.Text = warn;
                WireWarningText.Visibility = Visibility.Visible;
            }
        }

        private void ConsoleBtn_Click(object sender, RoutedEventArgs e)
        {
            if (ProviderCombo.SelectedItem is ProviderPreset preset && !string.IsNullOrWhiteSpace(preset.ConsoleUrl))
                Process.Start(new ProcessStartInfo(preset.ConsoleUrl) { UseShellExecute = true });
        }

        private async void FetchModelsBtn_Click(object sender, RoutedEventArgs e)
        {
            ApplyProxyNow();
            var cfg = ReadLlmConfigFromUi();
            FetchModelsBtn.IsEnabled = false;
            ApiTestStatusText.Foreground = (Brush)FindResource("AppTextSecondaryBrush");
            ApiTestStatusText.Text = "正在拉取可用模型列表…";

            try
            {
                var res = await ModelCatalog.FetchAsync(cfg);
                if (res.Ok)
                {
                    var current = ModelCombo.Text;
                    ModelCombo.ItemsSource = res.Models.Select(m => m.Id).ToList();
                    if (!string.IsNullOrWhiteSpace(current))
                        ModelCombo.Text = current;
                    else if (res.Models.Count > 0)
                        ModelCombo.Text = res.Models[0].Id;

                    ApiTestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(5, 150, 105));
                    ApiTestStatusText.Text = $"已拉取 {res.Models.Count} 个可用模型。";
                }
                else
                {
                    ApiTestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38));
                    ApiTestStatusText.Text = $"拉取模型失败：{res.Error}";
                }
            }
            finally
            {
                FetchModelsBtn.IsEnabled = true;
            }
        }

        private async void TestApiBtn_Click(object sender, RoutedEventArgs e)
        {
            ApplyProxyNow();
            var cfg = ReadLlmConfigFromUi();
            if (string.IsNullOrWhiteSpace(cfg.ApiUrl))
            {
                ApiTestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38));
                ApiTestStatusText.Text = "请先填写 API 地址。";
                return;
            }

            TestApiBtn.IsEnabled = false;
            ApiTestStatusText.Foreground = (Brush)FindResource("AppTextSecondaryBrush");
            ApiTestStatusText.Text = "正在发送测试请求，请稍候…";

            try
            {
                var service = LlmServiceFactory.Create(cfg);
                var res = await service.CompleteTextAsync("Reply with only: OK", null, new LlmCompletionOptions
                {
                    MaxTokens = 32,
                    Temperature = 0,
                    Model = cfg.Model
                });

                if (res.IsUsable)
                {
                    ApiTestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(5, 150, 105));
                    ApiTestStatusText.Text = $"✓ 连接成功（{res.ElapsedMs}ms），模型响应：{res.Text}";
                }
                else
                {
                    ApiTestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38));
                    ApiTestStatusText.Text = $"✗ 连接失败：{res.Text}";
                }
            }
            catch (Exception ex)
            {
                ApiTestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38));
                ApiTestStatusText.Text = $"✗ 请求异常：{ex.Message}";
            }
            finally
            {
                TestApiBtn.IsEnabled = true;
            }
        }

        private void ApplyProxyNow()
        {
            string proxy = HttpProxyBox.Text.Trim();
            Common.appSettings.HttpProxy = proxy;
            if (!string.IsNullOrEmpty(proxy))
                CommonFunction.SetHttpProxiedClient(proxy);
        }

        // ===== Step 2: OCR 选择与环境检测 =====

        private void CardOptVision_Click(object sender, MouseButtonEventArgs e) => ModeVisionRadio.IsChecked = true;
        private void CardOptWindowsOcr_Click(object sender, MouseButtonEventArgs e) => ModeWindowsOcrRadio.IsChecked = true;
        private void CardOptOtherOcr_Click(object sender, MouseButtonEventArgs e) => ModeOtherOcrRadio.IsChecked = true;

        private void OcrModeRadio_Checked(object sender, RoutedEventArgs e)
        {
            if (_isLoading) return;
            UpdateOtherOcrPanelState();
        }

        private void OtherOcrCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isLoading) return;
            ModeOtherOcrRadio.IsChecked = true;
            UpdateOtherOcrPanelState();
        }

        private void UpdateOtherOcrPanelState()
        {
            if (CardOptVision == null || OtherOcrDetailPanel == null) return;

            var accent = new SolidColorBrush(Color.FromRgb(91, 110, 245));
            var normal = new SolidColorBrush(Color.FromRgb(221, 226, 246));
            CardOptVision.BorderBrush = ModeVisionRadio.IsChecked == true ? accent : normal;
            CardOptWindowsOcr.BorderBrush = ModeWindowsOcrRadio.IsChecked == true ? accent : normal;
            CardOptOtherOcr.BorderBrush = ModeOtherOcrRadio.IsChecked == true ? accent : normal;

            OtherOcrDetailPanel.Visibility = ModeOtherOcrRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            if (ModeOtherOcrRadio.IsChecked != true) return;

            string tag = (OtherOcrCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "TesseractOCR";
            if (tag == "TesseractOCR")
            {
                OtherOcrKeysPanel.Visibility = Visibility.Collapsed;
                string tessDir = Path.Combine(Environment.CurrentDirectory, "tessdata");
                if (Directory.Exists(tessDir))
                {
                    var files = Directory.GetFiles(tessDir, "*.traineddata").Select(Path.GetFileNameWithoutExtension).ToList();
                    OtherOcrEnvHint.Text = files.Count > 0
                        ? $"已检测到 tessdata 语言模型：{string.Join("、", files)}"
                        : "tessdata 目录存在，但暂未发现 .traineddata 语言包文件。";
                }
                else
                {
                    OtherOcrEnvHint.Text = $"未找到目录 {tessDir}，请确认程序目录下已放置 tessdata 语言包。";
                }
            }
            else if (tag == "BaiduOCR")
            {
                OtherOcrKeysPanel.Visibility = Visibility.Visible;
                OtherOcrEnvHint.Text = "填写百度智能云「文字识别」应用的 API Key 与 Secret Key：";
                OtherKey1Label.Text = "API Key";
                OtherKey2Label.Text = "Secret Key";
                OtherKey1Box.Text = Common.appSettings.BDOCR_APIKEY;
                OtherKey2Box.Text = Common.appSettings.BDOCR_SecretKey;
            }
            else if (tag == "BaiduFanyiOCR")
            {
                OtherOcrKeysPanel.Visibility = Visibility.Visible;
                OtherOcrEnvHint.Text = "填写百度翻译开放平台「图片翻译」的 AppID 与密钥（直接返回译文）：";
                OtherKey1Label.Text = "AppID";
                OtherKey2Label.Text = "密钥";
                OtherKey1Box.Text = Common.appSettings.BDappID;
                OtherKey2Box.Text = Common.appSettings.BDsecretKey;
            }
            else if (tag == "TencentOCR")
            {
                OtherOcrKeysPanel.Visibility = Visibility.Visible;
                OtherOcrEnvHint.Text = "填写腾讯云「图片翻译」的 SecretId 与 SecretKey：";
                OtherKey1Label.Text = "SecretId";
                OtherKey2Label.Text = "SecretKey";
                OtherKey1Box.Text = Common.appSettings.TXOSecretId;
                OtherKey2Box.Text = Common.appSettings.TXOSecretKey;
            }
        }

        private void RefreshWinOcrDetectedLanguages()
        {
            var langs = WindowsOCR.GetAvailableLanguageTags();
            if (langs.Count == 0)
            {
                WinOcrDetectText.Text = "本机暂未检测到可用的 Windows OCR 语言包（建议保持上方「看图直译」，或点击右侧按钮前往系统安装）。";
                WinOcrDetectText.Foreground = new SolidColorBrush(Color.FromRgb(217, 119, 6));
                return;
            }

            bool hasJa = langs.Any(l => l.StartsWith("ja", StringComparison.OrdinalIgnoreCase));
            bool hasEn = langs.Any(l => l.StartsWith("en", StringComparison.OrdinalIgnoreCase));
            bool hasZh = langs.Any(l => l.StartsWith("zh", StringComparison.OrdinalIgnoreCase));

            var summary = new List<string>();
            if (hasJa) summary.Add("日语✓");
            if (hasEn) summary.Add("英语✓");
            if (hasZh) summary.Add("中文✓");

            string missed = !hasJa ? "（缺少日语包，识别日文需在系统语言中添加日语或使用「看图直译」）" : "";
            WinOcrDetectText.Text = $"已检测到本机语言包：{string.Join(" · ", langs)}  [{string.Join(" ", summary)}] {missed}";
            WinOcrDetectText.Foreground = hasJa
                ? new SolidColorBrush(Color.FromRgb(5, 150, 105))
                : new SolidColorBrush(Color.FromRgb(91, 98, 128));
        }

        private void OpenWinLangBtn_Click(object sender, RoutedEventArgs e)
        {
            WindowsOCR.OpenLanguageSettings();
            RefreshWinOcrDetectedLanguages();
        }

        // ===== Step 3: 热键 =====

        private void HotkeyBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (sender is TextBox tb)
            {
                tb.Text = SettingsPages.OCRGeneralSettingsPage.FormatHotkey(e);
                e.Handled = true;
            }
        }

        private void ResetHotkeysBtn_Click(object sender, RoutedEventArgs e)
        {
            SnipHotKeyBox.Text = "F1";
            PinHotKeyBox.Text = "F3";
            OCRHotKeyBox.Text = "Ctrl + Alt + Q";
            SelectionHotKeyBox.Text = "Alt + D";
        }

        // ===== 步骤导航 & 落盘保存 =====

        private void StepTab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out int idx))
                SwitchStep(idx);
        }

        private void PrevBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_stepIndex > 0) SwitchStep(_stepIndex - 1);
        }

        private void NextBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_stepIndex < 3) SwitchStep(_stepIndex + 1);
        }

        private void SwitchStep(int index)
        {
            _stepIndex = Math.Max(0, Math.Min(3, index));

            Step1Panel.Visibility = _stepIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            Step2Panel.Visibility = _stepIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
            Step3Panel.Visibility = _stepIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
            Step4Panel.Visibility = _stepIndex == 3 ? Visibility.Visible : Visibility.Collapsed;

            if (_stepIndex == 1)
                RefreshWinOcrDetectedLanguages();
            else if (_stepIndex == 3)
                BuildSummary();

            var primary = (Style)FindResource("PrimaryPillButton");
            var soft = (Style)FindResource("SoftPillButton");
            StepTab1.Style = _stepIndex == 0 ? primary : soft;
            StepTab2.Style = _stepIndex == 1 ? primary : soft;
            StepTab3.Style = _stepIndex == 2 ? primary : soft;
            StepTab4.Style = _stepIndex == 3 ? primary : soft;
            StepTab1.Background = _stepIndex == 0 ? (Brush)FindResource("PrimaryGradientBrush") : Brushes.White;
            StepTab2.Background = _stepIndex == 1 ? (Brush)FindResource("PrimaryGradientBrush") : Brushes.White;
            StepTab3.Background = _stepIndex == 2 ? (Brush)FindResource("PrimaryGradientBrush") : Brushes.White;
            StepTab4.Background = _stepIndex == 3 ? (Brush)FindResource("PrimaryGradientBrush") : Brushes.White;

            PrevBtn.Visibility = _stepIndex > 0 ? Visibility.Visible : Visibility.Collapsed;
            NextBtn.Visibility = _stepIndex < 3 ? Visibility.Visible : Visibility.Collapsed;
            SaveFinishBtn.Visibility = _stepIndex == 3 ? Visibility.Visible : Visibility.Collapsed;
            SaveAndSnipBtn.Visibility = _stepIndex == 3 ? Visibility.Visible : Visibility.Collapsed;

            StepHintLabel.Text = _stepIndex switch
            {
                0 => "第 1 / 4 步 · 配置大模型 API 与测试连通性",
                1 => "第 2 / 4 步 · 选择截图文字识别方式与语种",
                2 => "第 3 / 4 步 · 确认回填策略、全局热键与托盘习惯",
                _ => "第 4 / 4 步 · 检查配置总览并保存生效"
            };
        }

        private void BuildSummary()
        {
            var cfg = ReadLlmConfigFromUi();
            var preset = ApiProviders.Find(cfg.Provider);
            string profileName = string.IsNullOrWhiteSpace(WizardProfileCombo.Text) ? _manager.ActiveProfileName : WizardProfileCombo.Text.Trim();
            string keyStatus = string.IsNullOrWhiteSpace(cfg.ApiKey) ? "未填写（仅用本地/传统翻译时可留空）" : $"已填写（尾号 ****{(cfg.ApiKey.Length > 4 ? cfg.ApiKey.Substring(cfg.ApiKey.Length - 4) : cfg.ApiKey)}）";

            string ocrDesc = ModeVisionRadio.IsChecked == true
                ? "视觉大模型看图直译 (VLM)"
                : ModeWindowsOcrRadio.IsChecked == true
                    ? "Windows 系统本地 OCR"
                    : (OtherOcrCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "TesseractOCR";

            string ocrLang = (OcrLangCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "日语 (jpn)";
            string backfillDesc = (BackfillModeCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "多块定位 · 视觉大模型 (VLM)";
            string closeMode = CloseMinimizeCheck.IsChecked == true ? "最小化到系统托盘（热键保持生效）" : "直接退出软件";

            SummaryText.Text =
                $"• 大模型方案：{profileName}（{preset?.Name ?? cfg.Provider} / 模型：{cfg.Model}）\n" +
                $"• API Key 状态：{keyStatus}\n" +
                $"• 翻译源设定：{(SetDefaultLlmCheck.IsChecked == true ? "已设为默认第一翻译源 & 浮窗专用方案" : "保留原有默认翻译源")}\n" +
                $"• 截图识字路线：{ocrDesc}（默认识别语种：{ocrLang}）\n" +
                $"• 图片回填模式：{backfillDesc}\n" +
                $"• 全局快捷键：截图 [{SnipHotKeyBox.Text}] · 贴图 [{PinHotKeyBox.Text}] · 截图翻译 [{OCRHotKeyBox.Text}] · 划词 [{SelectionHotKeyBox.Text}]\n" +
                $"• 后台与关闭行为：{closeMode}{(SilentStartCheck.IsChecked == true ? " · 启用静默启动" : "")}";
        }

        private void SaveAllSettings()
        {
            ApplyProxyNow();

            // 1. 保存大模型配置方案
            string profileName = string.IsNullOrWhiteSpace(WizardProfileCombo.Text)
                ? _manager.ActiveProfileName
                : WizardProfileCombo.Text.Trim();
            var cfg = ReadLlmConfigFromUi();
            _manager.AddOrUpdate(profileName, cfg);
            _manager.SetActive(profileName);

            if (SetDefaultLlmCheck.IsChecked == true)
            {
                Common.appSettings.FirstTranslator = nameof(LlmTranslator);
                Common.appSettings.OfficeLlmProfile = profileName;
            }

            // 2. 保存 OCR 选择与密钥
            if (ModeVisionRadio.IsChecked == true)
            {
                Common.appSettings.UseVisionLlm = true;
            }
            else if (ModeWindowsOcrRadio.IsChecked == true)
            {
                Common.appSettings.UseVisionLlm = false;
                Common.appSettings.OCRsource = "WindowsOCR";
            }
            else
            {
                Common.appSettings.UseVisionLlm = false;
                string tag = (OtherOcrCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "TesseractOCR";
                Common.appSettings.OCRsource = tag;

                string k1 = OtherKey1Box.Text.Trim();
                string k2 = OtherKey2Box.Text.Trim();
                if (tag == "BaiduOCR")
                {
                    Common.appSettings.BDOCR_APIKEY = k1;
                    Common.appSettings.BDOCR_SecretKey = k2;
                }
                else if (tag == "BaiduFanyiOCR")
                {
                    Common.appSettings.BDappID = k1;
                    Common.appSettings.BDsecretKey = k2;
                }
                else if (tag == "TencentOCR")
                {
                    Common.appSettings.TXOSecretId = k1;
                    Common.appSettings.TXOSecretKey = k2;
                }
            }

            if (OcrLangCombo.SelectedItem is ComboBoxItem langItem && langItem.Tag is string langTag)
                Common.appSettings.GlobalOCRLang = langTag;

            // 3. 保存回填、热键与托盘
            if (BackfillModeCombo.SelectedItem is ComboBoxItem bfItem && bfItem.Tag is string bfTag)
                Common.appSettings.DesktopBackfillMode = bfTag;

            Common.appSettings.SnipHotkey = SnipHotKeyBox.Text.Trim();
            Common.appSettings.PinHotkey = PinHotKeyBox.Text.Trim();
            Common.appSettings.GlobalOCRHotkey = OCRHotKeyBox.Text.Trim();
            Common.appSettings.SelectionTransHotkey = SelectionHotKeyBox.Text.Trim();

            Common.appSettings.OnClickCloseButton = CloseMinimizeCheck.IsChecked == true ? "Minimization" : "Exit";
            Common.appSettings.SilentTrayStart = SilentStartCheck.IsChecked == true;
            Common.appSettings.SetupGuideCompleted = true;

            MainWindow.Instance?.ReloadGlobalHotKeys();
            MainWindow.Instance?.RefreshWorkbenchStatus();
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            Common.appSettings.SetupGuideCompleted = true;
            base.OnClosing(e);
        }

        private void SkipBtn_Click(object sender, RoutedEventArgs e)
        {
            Common.appSettings.SetupGuideCompleted = true;
            Close();
        }

        private void SaveFinishBtn_Click(object sender, RoutedEventArgs e)
        {
            SaveAllSettings();
            HandyControl.Controls.Growl.SuccessGlobal("配置向导已保存并生效！");
            Close();
        }

        private async void SaveAndSnipBtn_Click(object sender, RoutedEventArgs e)
        {
            SaveAllSettings();
            Close();
            await Task.Delay(150);
            Common.GlobalOCR();
        }

        private static void SelectComboByTag(ComboBox combo, string? tag, int fallbackIndex)
        {
            if (!string.IsNullOrWhiteSpace(tag))
            {
                foreach (ComboBoxItem item in combo.Items)
                {
                    if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
                    {
                        combo.SelectedItem = item;
                        return;
                    }
                }
            }
            if (combo.Items.Count > fallbackIndex)
                combo.SelectedIndex = fallbackIndex;
        }
    }
}
