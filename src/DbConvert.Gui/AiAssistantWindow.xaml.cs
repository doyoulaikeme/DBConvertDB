using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using DbConvert.Ai;

namespace DbConvert.Gui
{
    /// <summary>
    /// AI 助手窗口：同一个窗口里切换本地 Ollama / LM Studio / 豆包等云端服务商，
    /// 自动带上当前迁移的源库、目标库、失败表与对象问题清单作为上下文。
    /// </summary>
    public partial class AiAssistantWindow : Window
    {
        private readonly Func<AiMigrationContext> _contextProvider;
        private readonly StringBuilder _pending = new StringBuilder();
        private readonly DispatcherTimer _flushTimer;
        private AiSettings _settings;
        private CancellationTokenSource _cts;
        private bool _busy;
        private bool _loading;

        public AiAssistantWindow(Func<AiMigrationContext> contextProvider)
        {
            InitializeComponent();
            _contextProvider = contextProvider;
            _settings = AiSettings.Load();

            _flushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
            _flushTimer.Tick += (s, e) => FlushPending();
            _flushTimer.Start();

            LoadSettingsToUi();
            AppendLine("AI 助手已就绪。");
            AppendLine("本地模型：装 Ollama 后执行 ollama pull qwen2.5-coder:7b，再点“刷新模型”；云端：在“服务商”里选豆包/DeepSeek 等并填 Key。");
            AppendLine("下面五个按钮会自动带上当前迁移上下文，也可以直接在输入框里提问。");
            AppendContextSummary();
        }

        private void AppendContextSummary()
        {
            AiMigrationContext ctx = GetContext();
            if (ctx == null) return;
            var line = new StringBuilder("当前上下文：");
            line.Append(string.IsNullOrEmpty(ctx.SourceDisplay) ? "源库未选" : ctx.SourceDisplay);
            line.Append(" → ");
            line.Append(string.IsNullOrEmpty(ctx.TargetDisplay) ? "目标库未选" : ctx.TargetDisplay);
            if (ctx.TableCount > 0) line.Append("；").Append(ctx.ResultSummary);
            else if (ctx.Issues.Count > 0) line.Append("；对象问题 ").Append(ctx.Issues.Count).Append(" 条");
            AppendLine(line.ToString());
        }

        // ------------------------------------------------------------------
        // 设置
        // ------------------------------------------------------------------

        private void LoadSettingsToUi()
        {
            _loading = true;
            try
            {
                var presets = new List<AiPreset>(AiPreset.All);
                CmbProvider.ItemsSource = presets;
                CmbProvider.SelectedItem = presets.FirstOrDefault(p =>
                    string.Equals(p.Key, _settings.Provider, StringComparison.OrdinalIgnoreCase)) ?? presets[0];
                TxtBaseUrl.Text = _settings.ResolveBaseUrl();
                CmbModel.Text = _settings.ResolveModel();
                PwdKey.Password = _settings.ResolveApiKey();
            }
            finally
            {
                _loading = false;
            }
            UpdateStatus();
        }

        private void UpdateStatus()
        {
            TxtAiStatus.Text = _settings.Describe();
        }

        private AiSettings CollectSettings()
        {
            AiSettings s = _settings.Clone();
            var preset = CmbProvider.SelectedItem as AiPreset;
            if (preset != null) s.Provider = preset.Key;
            s.BaseUrl = (TxtBaseUrl.Text ?? "").Trim();
            s.Model = (CmbModel.Text ?? "").Trim();
            s.ApiKey = PwdKey.Password ?? "";
            s.ApiKeyProtected = "";
            return s;
        }

        private void CmbProvider_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading) return;
            var preset = CmbProvider.SelectedItem as AiPreset;
            if (preset == null) return;
            _settings.ApplyPreset(preset.Key);
            TxtBaseUrl.Text = _settings.ResolveBaseUrl();
            CmbModel.Text = _settings.ResolveModel();
            CmbModel.ItemsSource = null;
            UpdateStatus();
        }

        private async void BtnModels_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            try
            {
                AiSettings s = CollectSettings();
                using (var ai = new AiAssistant(s))
                {
                    SetBusy(true, "正在获取模型列表...");
                    List<string> models = await ai.ListModelsAsync(CancellationToken.None);
                    string current = (CmbModel.Text ?? "").Trim();
                    CmbModel.ItemsSource = models;
                    CmbModel.Text = string.IsNullOrEmpty(current) && models.Count > 0 ? models[0] : current;
                    AppendLine(models.Count == 0
                        ? "服务端没有返回模型列表，直接手填模型名即可。"
                        : "可用模型 " + models.Count + " 个：" + string.Join(", ", models.Take(15)));
                }
            }
            catch (AiException ex)
            {
                AppendLine("获取模型失败：" + ex.Message + (string.IsNullOrEmpty(ex.Hint) ? "" : "（" + ex.Hint + "）"));
            }
            finally
            {
                SetBusy(false, null);
            }
        }

        private void BtnSaveCfg_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _settings = CollectSettings();
                _settings.Save();
                UpdateStatus();
                AppendLine("设置已保存：" + AiSettings.DefaultPath);
            }
            catch (Exception ex)
            {
                AppendLine("保存设置失败：" + ex.Message);
            }
        }

        // ------------------------------------------------------------------
        // 提问
        // ------------------------------------------------------------------

        private async void BtnSend_Click(object sender, RoutedEventArgs e)
        {
            string question = (TxtInput.Text ?? "").Trim();
            if (question.Length == 0 || _busy) return;
            TxtInput.Clear();
            AppendLine("");
            AppendLine("你：" + question);
            AppendLine("");
            await RunAsync("AI 回答", ai => ai.AskAsync(question, GetContext(), AppendStream, Token()));
        }

        private void TxtInput_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
            {
                e.Handled = true;
                BtnSend_Click(sender, e);
            }
        }

        // ------------------------------------------------------------------
        // 快捷动作
        // ------------------------------------------------------------------

        private async void BtnDiagnose_Click(object sender, RoutedEventArgs e)
        {
            AiMigrationContext ctx = GetContext();
            if (ctx == null || (ctx.TableCount == 0 && ctx.Issues.Count == 0))
            {
                AppendLine("还没有可诊断的结果：先在主界面跑一次“开始迁移”或“生成建表脚本”。");
                return;
            }
            await RunAsync("AI 诊断", ai => ai.DiagnoseAsync(ctx, AppendStream, Token()));
        }

        private async void BtnRewrite_Click(object sender, RoutedEventArgs e)
        {
            AiMigrationContext ctx = GetContext();
            if (ctx == null)
            {
                AppendLine("没有迁移上下文，先执行一次 plan 或 migrate。");
                return;
            }
            List<ObjectIssue> candidates = ctx.RewriteCandidates();
            if (candidates.Count == 0)
            {
                AppendLine("没有需要改写的对象。只有跨类型库（例如 MySQL → 达梦）的过程/函数/触发器才会进“需人工”清单。");
                return;
            }
            int count = Math.Min(candidates.Count, 20);
            string preview = string.Join("、", candidates.Take(5).Select(i => i.ObjectName));
            if (!AppDialog.Confirm(this,
                "共 " + candidates.Count + " 个对象需要改写，本次处理前 " + count + " 个（" + preview +
                (candidates.Count > 5 ? " 等" : "") + "）。\n逐个调用大模型，7B 本地模型每个对象约 10-60 秒，是否继续？",
                "改写跨库对象", "开始改写", "取消", DialogKind.Info)) return;

            await RunAsync("AI 改写对象", async ai =>
            {
                AiRewriteOutput output = await ai.RewriteObjectsAsync(ctx, candidates, AppendStream, Token(), count);
                AppendLine("");
                AppendLine("改写 SQL：" + output.SqlPath);
                AppendLine("改写说明：" + output.NotePath);
                AppendLine("成功 " + output.OkCount + "/" + output.Items.Count + "，执行前请在测试库编译验证。");
                return output.SqlPath;
            });
        }

        private async void BtnMapping_Click(object sender, RoutedEventArgs e)
        {
            AiMigrationContext ctx = GetContext();
            if (ctx == null)
            {
                AppendLine("没有迁移上下文，先执行一次 plan。");
                return;
            }
            string csv = FindLatestFile(ctx.OutDir, "mapping_*.csv");
            if (string.IsNullOrEmpty(csv))
            {
                AppendLine("输出目录里还没有 mapping_*.csv，先点“生成建表脚本”或执行 plan。");
                return;
            }
            AppendLine("复核映射文件：" + csv);
            string text = File.ReadAllText(csv, Encoding.UTF8);
            await RunAsync("AI 类型映射复核", ai => ai.SuggestMappingAsync(text, ctx, AppendStream, Token()));
        }

        private async void BtnGenConfig_Click(object sender, RoutedEventArgs e)
        {
            string requirement = (TxtInput.Text ?? "").Trim();
            if (requirement.Length == 0)
            {
                AppendLine("请先在输入框里写一句需求，例如：把 192.168.1.5 的 his 库迁到达梦，只迁 patient 和 visit 两张表。");
                TxtInput.Focus();
                return;
            }
            AiMigrationContext ctx = GetContext();
            string outDir = ctx == null ? null : ctx.OutDir;
            await RunAsync("AI 生成配置", async ai =>
            {
                string path = await ai.GenerateConfigAsync(requirement, AppendStream, Token(), outDir);
                AppendLine("");
                AppendLine("配置已生成：" + path);
                AppendLine("下一步可执行：DbConvert.Cli test --config \"" + path + "\"");
                return path;
            });
        }

        private async void BtnExplain_Click(object sender, RoutedEventArgs e)
        {
            string error = (TxtInput.Text ?? "").Trim();
            if (error.Length == 0)
            {
                AppendLine("把报错信息粘贴到输入框，再点“解释报错”。");
                TxtInput.Focus();
                return;
            }
            await RunAsync("AI 解释报错", ai => ai.ExplainErrorAsync(error, GetContext(), AppendStream, Token()));
        }

        private static string FindLatestFile(string dir, string pattern)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return "";
            string[] files = Directory.GetFiles(dir, pattern);
            if (files.Length == 0) return "";
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            return files[files.Length - 1];
        }

        // ------------------------------------------------------------------
        // 调用封装
        // ------------------------------------------------------------------

        private AiMigrationContext GetContext()
        {
            try { return _contextProvider?.Invoke(); }
            catch { return null; }
        }

        private CancellationToken Token()
        {
            return _cts == null ? CancellationToken.None : _cts.Token;
        }

        private async Task RunAsync(string title, Func<AiAssistant, Task<string>> action)
        {
            if (_busy) return;
            _cts = new CancellationTokenSource();
            SetBusy(true, title + "中...");
            try
            {
                AiSettings settings = CollectSettings();
                _settings = settings;
                using (var ai = new AiAssistant(settings))
                {
                    AppendLine("");
                    string result = await action(ai);
                    // 报告类结果顺带把内容展示出来，省得再去开文件
                    if (!string.IsNullOrEmpty(result) && result.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            string text = File.ReadAllText(result, Encoding.UTF8);
                            AppendLine("");
                            AppendLine(text);
                        }
                        catch { }
                    }
                }
                FlushPending();
            }
            catch (OperationCanceledException)
            {
                AppendLine("");
                AppendLine("已停止。");
            }
            catch (AiException ex)
            {
                AppendLine("");
                AppendLine("调用失败：" + ex.Message);
                if (!string.IsNullOrEmpty(ex.Hint)) AppendLine("提示：" + ex.Hint);
            }
            catch (Exception ex)
            {
                AppendLine("");
                AppendLine("调用失败：" + ex.Message);
            }
            finally
            {
                SetBusy(false, null);
                _cts = null;
            }
        }

        private void SetBusy(bool busy, string status)
        {
            _busy = busy;
            BtnSend.IsEnabled = !busy;
            BtnDiagnose.IsEnabled = !busy;
            BtnRewrite.IsEnabled = !busy;
            BtnMapping.IsEnabled = !busy;
            BtnGenConfig.IsEnabled = !busy;
            BtnExplain.IsEnabled = !busy;
            BtnModels.IsEnabled = !busy;
            BtnSaveCfg.IsEnabled = !busy;
            BtnStop.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            if (!string.IsNullOrEmpty(status)) TxtAiStatus.Text = status;
            else UpdateStatus();
        }

        // ------------------------------------------------------------------
        // 输出
        // ------------------------------------------------------------------

        private void AppendStream(string delta)
        {
            if (string.IsNullOrEmpty(delta)) return;
            lock (_pending) _pending.Append(delta);
        }

        private void FlushPending()
        {
            string chunk;
            lock (_pending)
            {
                if (_pending.Length == 0) return;
                chunk = _pending.ToString();
                _pending.Clear();
            }
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action<string>(WriteChunk), chunk);
                return;
            }
            WriteChunk(chunk);
        }

        private void WriteChunk(string chunk)
        {
            TxtOutput.AppendText(chunk);
            TxtOutput.ScrollToEnd();
        }

        private void AppendLine(string text)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action<string>(AppendLine), text);
                return;
            }
            if (!string.IsNullOrEmpty(text)) TxtOutput.AppendText(text + Environment.NewLine);
            else TxtOutput.AppendText(Environment.NewLine);
            TxtOutput.ScrollToEnd();
        }

        // ------------------------------------------------------------------
        // 窗口
        // ------------------------------------------------------------------

        private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2)
            {
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                return;
            }
            try { DragMove(); } catch { }
        }

        private void BtnMin_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void BtnStop_Click(object sender, RoutedEventArgs e)
        {
            try { _cts?.Cancel(); } catch { }
            AppendLine("正在停止...");
        }

        private void BtnCopy_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!string.IsNullOrEmpty(TxtOutput.Text)) Clipboard.SetText(TxtOutput.Text);
                AppendLine("已复制到剪贴板。");
            }
            catch (Exception ex)
            {
                AppendLine("复制失败：" + ex.Message);
            }
        }

        private void BtnClear_Click(object sender, RoutedEventArgs e)
        {
            TxtOutput.Clear();
        }

        private void BtnOpenOut_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                AiMigrationContext ctx = GetContext();
                string dir = ctx != null && !string.IsNullOrEmpty(ctx.OutDir)
                    ? ctx.OutDir
                    : ReportWriter.ResolveOutDir(new OptionsConfig());
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + dir + "\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                AppendLine("打开目录失败：" + ex.Message);
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            try { _cts?.Cancel(); } catch { }
            try { _flushTimer.Stop(); } catch { }
            base.OnClosed(e);
        }
    }
}