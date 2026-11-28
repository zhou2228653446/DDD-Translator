#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using HandyControl.Controls;
using TranslatorLibrary;
using TranslatorLibrary.LLM;

namespace MisakaTranslator_WPF.SettingsPages.TranslatorPages
{
    public partial class LlmTransSettingsPage : Page
    {
        private bool _isLoading;
        private readonly LlmProfileManager _manager = LlmProfileManager.Shared;

        public LlmTransSettingsPage()
        {
            InitializeComponent();
            InitProviders();
            ReloadProfiles();
        }

        private void InitProviders()
        {
            var items = new List<ProviderPreset>();
            foreach (var group in ApiProviders.GroupOrder)
            {
                items.AddRange(ApiProviders.All.Where(p => p.Group == group));
            }
            ProviderCombo.ItemsSource = items;
        }

        private void ReloadProfiles()
        {
            _isLoading = true;
            try
            {
                var names = _manager.GetProfileNames();
                ProfileCombo.ItemsSource = names;
                ProfileCombo.SelectedItem = _manager.ActiveProfileName;
                LoadConfigToUi(_manager.ActiveProfile);
            }
            finally
            {
                _isLoading = false;
            }
        }

        private void LoadConfigToUi(LlmConfig config)
        {
            _isLoading = true;
            try
            {
                var preset = ApiProviders.Find(config.Provider) ?? ApiProviders.Custom;
                ProviderCombo.SelectedItem = preset;

                ApiUrlBox.Text = config.ApiUrl;
                ApiKeyBox.Text = config.ApiKey;
                SystemPromptBox.Text = string.IsNullOrWhiteSpace(config.SystemPrompt)
                    ? LlmConfig.DefaultTranslationSystemPrompt
                    : config.SystemPrompt;
                TemperatureBox.Value = config.Temperature;
                ContextCountBox.Value = config.ContextHistoryCount;

                foreach (ComboBoxItem item in AuthOverrideCombo.Items)
                {
                    if (string.Equals(item.Tag?.ToString() ?? "", config.AuthOverride ?? "", StringComparison.OrdinalIgnoreCase))
                    {
                        AuthOverrideCombo.SelectedItem = item;
                        break;
                    }
                }
                if (AuthOverrideCombo.SelectedItem == null && AuthOverrideCombo.Items.Count > 0)
                    AuthOverrideCombo.SelectedIndex = 0;

                ModelCombo.ItemsSource = preset.Models;
                ModelCombo.Text = config.Model;

                UpdateProviderHints(preset);
                UpdateWireWarning();
            }
            finally
            {
                _isLoading = false;
            }
        }

        private LlmConfig ReadConfigFromUi()
        {
            var preset = ProviderCombo.SelectedItem as ProviderPreset ?? ApiProviders.Custom;
            var authTag = (AuthOverrideCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";

            return new LlmConfig
            {
                Provider = preset.Id,
                ApiUrl = ApiUrlBox.Text.Trim(),
                ApiKey = ApiKeyBox.Text.Trim(),
                Model = ModelCombo.Text.Trim(),
                AuthOverride = authTag,
                SystemPrompt = SystemPromptBox.Text.Trim(),
                Temperature = TemperatureBox.Value,
                MaxTokens = 2048,
                ContextHistoryCount = (int)ContextCountBox.Value
            };
        }

        private void SaveCurrentProfile(bool showToast)
        {
            var name = ProfileCombo.SelectedItem as string ?? _manager.ActiveProfileName;
            if (string.IsNullOrWhiteSpace(name)) return;

            var cfg = ReadConfigFromUi();
            _manager.AddOrUpdate(name, cfg);
            _manager.SetActive(name);

            if (showToast)
                Growl.Success($"已保存配置方案「{name}」");
        }

        private void ProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isLoading) return;
            if (ProfileCombo.SelectedItem is string name && _manager.Profiles.TryGetValue(name, out var cfg))
            {
                _manager.SetActive(name);
                LoadConfigToUi(cfg);
            }
        }

        private void DuplicateProfileBtn_Click(object sender, RoutedEventArgs e)
        {
            var baseName = ProfileCombo.SelectedItem as string ?? "新方案";
            string newName = baseName + " - 副本";
            int idx = 2;
            while (_manager.Profiles.ContainsKey(newName))
            {
                newName = $"{baseName} - 副本{idx++}";
            }

            SaveCurrentProfile(false);
            if (_manager.Duplicate(baseName, newName))
            {
                _manager.SetActive(newName);
                ReloadProfiles();
                Growl.Success($"已创建方案「{newName}」");
            }
        }

        private void RenameProfileBtn_Click(object sender, RoutedEventArgs e)
        {
            var oldName = ProfileCombo.SelectedItem as string;
            if (string.IsNullOrWhiteSpace(oldName)) return;

            var preset = ProviderCombo.SelectedItem as ProviderPreset;
            var suggested = preset != null && !preset.IsCustom
                ? $"{preset.Name} ({ModelCombo.Text.Trim()})"
                : oldName + "_new";

            if (suggested == oldName) suggested = oldName + "_2";

            if (_manager.Rename(oldName!, suggested))
            {
                ReloadProfiles();
                Growl.Success($"已重命名为「{suggested}」");
            }
            else
            {
                Growl.Warning("重命名失败（可能已存在同名方案）");
            }
        }

        private void DeleteProfileBtn_Click(object sender, RoutedEventArgs e)
        {
            var name = ProfileCombo.SelectedItem as string;
            if (string.IsNullOrWhiteSpace(name)) return;

            if (!_manager.Delete(name!))
            {
                Growl.Warning("至少需要保留一个配置方案。");
                return;
            }

            ReloadProfiles();
            Growl.Success($"已删除方案「{name}」");
        }

        private void SaveProfileBtn_Click(object sender, RoutedEventArgs e)
        {
            SaveCurrentProfile(true);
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

            UpdateProviderHints(preset);
            UpdateWireWarning();
        }

        private void ApiUrlBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_isLoading) return;
            UpdateWireWarning();
        }

        private void UpdateProviderHints(ProviderPreset preset)
        {
            ConsoleBtn.IsEnabled = !string.IsNullOrWhiteSpace(preset.ConsoleUrl);

            var info = $"[{preset.Group}] {preset.WireLabel} | 认证：{preset.AuthLabel}";
            if (!string.IsNullOrWhiteSpace(preset.Note))
                info += $"\n提示：{preset.Note}";

            ProviderNoteText.Text = info;
            ProviderNoteText.Visibility = Visibility.Visible;
        }

        private void UpdateWireWarning()
        {
            var warn = ApiProviders.WireWarning(ReadConfigFromUi());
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
            {
                Process.Start(new ProcessStartInfo(preset.ConsoleUrl) { UseShellExecute = true });
            }
        }

        private async void FetchModelsBtn_Click(object sender, RoutedEventArgs e)
        {
            var cfg = ReadConfigFromUi();
            FetchModelsBtn.IsEnabled = false;
            ModelStatusText.Text = "正在拉取模型列表…";
            ModelStatusText.Visibility = Visibility.Visible;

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

                    ModelStatusText.Text = $"已拉取 {res.Models.Count} 个可用模型。";
                }
                else
                {
                    ModelStatusText.Text = res.Error;
                    Growl.Warning(res.Error);
                }
            }
            finally
            {
                FetchModelsBtn.IsEnabled = true;
            }
        }

        private void ResetPromptBtn_Click(object sender, RoutedEventArgs e)
        {
            SystemPromptBox.Text = LlmConfig.DefaultTranslationSystemPrompt;
        }

        private async void AuthTestBtn_Click(object sender, RoutedEventArgs e)
        {
            SaveCurrentProfile(false);
            var cfg = ReadConfigFromUi();
            var service = LlmServiceFactory.Create(cfg);

            var res = await service.CompleteTextAsync("Reply with only: OK", null, new LlmCompletionOptions
            {
                MaxTokens = 32,
                Temperature = 0,
                Model = cfg.Model
            });

            if (res.IsUsable)
                Growl.Success($"连接成功（{res.ElapsedMs}ms）：{res.Text}");
            else
                Growl.Error($"连接失败：{res.Text}");
        }

        private async void TransTestBtn_Click(object sender, RoutedEventArgs e)
        {
            SaveCurrentProfile(false);
            var cfg = ReadConfigFromUi();
            var trans = new LlmTranslator(cfg);
            var res = await trans.TranslateAsync(TestSrcText.Text, TestDstLang.Text, TestSrcLang.Text);

            if (res != null)
            {
                var r = trans.LastResult;
                var meta = r != null ? $"\n\n[耗时 {r.ElapsedMs}ms | 输入 {r.InputTokens} / 输出 {r.OutputTokens} tokens]" : "";
                HandyControl.Controls.MessageBox.Show(res + meta, Application.Current.Resources["MessageBox_Result"].ToString());
            }
            else
            {
                Growl.Error($"翻译失败：{trans.GetLastError()}");
            }
        }
    }
}
