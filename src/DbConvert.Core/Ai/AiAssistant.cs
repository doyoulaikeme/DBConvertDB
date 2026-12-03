using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DbConvert.Ai
{
    public class AiRewriteItem
    {
        public ObjectIssue Issue;
        public string Sql = "";
        public string Note = "";
        public string Error = "";
        public bool Ok => string.IsNullOrEmpty(Error) && !string.IsNullOrWhiteSpace(Sql);
    }

    public class AiRewriteOutput
    {
        public string SqlPath = "";
        public string NotePath = "";
        public List<AiRewriteItem> Items = new List<AiRewriteItem>();
        public int OkCount
        {
            get
            {
                int n = 0;
                foreach (AiRewriteItem i in Items) if (i.Ok) n++;
                return n;
            }
        }
    }

    /// <summary>把 AI 能力包装成工具能直接用的任务：诊断、对象改写、映射复核、配置生成、问答。</summary>
    public class AiAssistant : IDisposable
    {
        private readonly AiSettings _settings;
        private readonly IAiClient _client;
        private readonly Action<string> _log;

        public AiAssistant(AiSettings settings, Action<string> log = null)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _client = AiClientFactory.Create(_settings);
            _log = log ?? (s => { });
        }

        public AiSettings Settings => _settings;

        public IAiClient Client => _client;

        public AiCallOptions Options()
        {
            return new AiCallOptions
            {
                Temperature = (double)_settings.Temperature,
                MaxTokens = _settings.MaxTokens,
                Stream = _settings.Stream,
                TimeoutSeconds = _settings.TimeoutSeconds
            };
        }

        public Task<List<string>> ListModelsAsync(CancellationToken ct)
        {
            return _client.ListModelsAsync(ct);
        }

        /// <summary>连通性自检：发一句最短的请求，返回耗时和回复。</summary>
        public async Task<string> PingAsync(CancellationToken ct)
        {
            DateTime start = DateTime.Now;
            string reply = await _client.ChatAsync(
                new List<ChatMessage> { ChatMessage.User("只回复两个字：可用") },
                new AiCallOptions { Temperature = 0, MaxTokens = 16, Stream = false, TimeoutSeconds = Math.Min(60, _settings.TimeoutSeconds) },
                null, ct).ConfigureAwait(false);
            double ms = (DateTime.Now - start).TotalMilliseconds;
            return string.Format("{0} 可用，模型 {1}，往返 {2:0} ms，回复：{3}",
                _settings.Preset.Display, _settings.ResolveModel(), ms,
                (reply ?? "").Trim().Replace("\r", " ").Replace("\n", " "));
        }

        private string System(string template)
        {
            return template;
        }

        private Task<string> RunAsync(string system, string user, Action<string> onDelta, CancellationToken ct)
        {
            var messages = new List<ChatMessage>
            {
                ChatMessage.System(system),
                ChatMessage.User(user)
            };
            return _client.ChatAsync(messages, Options(), onDelta, ct);
        }

        // ------------------------------------------------------------------
        // 问答
        // ------------------------------------------------------------------

        public Task<string> AskAsync(string question, AiMigrationContext ctx, Action<string> onDelta, CancellationToken ct)
        {
            string system = PromptTemplates.ChatSystem(ctx?.TargetDisplay ?? "目标库", _settings.SystemExtra);
            string user = BuildContextBlock(ctx) + Environment.NewLine + "问题：" + (question ?? "");
            return RunAsync(system, user, onDelta, ct);
        }

        private static string BuildContextBlock(AiMigrationContext ctx)
        {
            if (ctx == null) return "（本次没有迁移上下文）";
            return "本次迁移上下文：" + Environment.NewLine + ctx.BuildDetails(6000) + Environment.NewLine;
        }

        // ------------------------------------------------------------------
        // 诊断
        // ------------------------------------------------------------------

        public async Task<string> DiagnoseAsync(AiMigrationContext ctx, Action<string> onDelta, CancellationToken ct)
        {
            if (ctx == null) throw new ArgumentException("缺少迁移上下文");
            string system = PromptTemplates.DiagnoseSystem(ctx.TargetDisplay, _settings.SystemExtra);
            string user = "迁移上下文：" + Environment.NewLine + ctx.BuildDetails(8000) +
                          Environment.NewLine + "请按结构给出诊断。";
            _log("AI 诊断中，模型 " + _settings.ResolveModel());
            string text = await RunAsync(system, user, onDelta, ct).ConfigureAwait(false);

            string dir = string.IsNullOrEmpty(ctx.OutDir)
                ? ReportWriter.ResolveOutDir(new OptionsConfig())
                : ctx.OutDir;
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "ai_diagnosis_" + ReportWriter.Timestamp() + ".md");
            var sb = new StringBuilder();
            sb.AppendLine("# AI 迁移诊断");
            sb.AppendLine();
            sb.AppendLine("- 时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("- 服务商：" + _settings.Preset.Display + "（" + _settings.ResolveModel() + "）");
            sb.AppendLine("- 源库 → 目标库：" + ctx.SourceDisplay + " → " + ctx.TargetDisplay);
            sb.AppendLine();
            sb.AppendLine("> 以下内容由大模型生成，仅作排查参考；执行前请在测试库验证。");
            sb.AppendLine();
            sb.AppendLine(text);
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
            _log("诊断报告：" + path);
            return path;
        }

        public static string LastDiagnosis(string outDir)
        {
            if (string.IsNullOrEmpty(outDir) || !Directory.Exists(outDir)) return "";
            string[] files = Directory.GetFiles(outDir, "ai_diagnosis_*.md");
            if (files.Length == 0) return "";
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            return files[files.Length - 1];
        }

        // ------------------------------------------------------------------
        // 跨类型对象改写
        // ------------------------------------------------------------------

        /// <summary>逐条改写“需人工”的过程/函数/触发器，单条失败不影响其它对象。</summary>
        public async Task<AiRewriteOutput> RewriteObjectsAsync(AiMigrationContext ctx, IList<ObjectIssue> issues,
                                                              Action<string> onDelta, CancellationToken ct, int maxObjects = 20)
        {
            if (ctx == null) throw new ArgumentException("缺少迁移上下文");
            var output = new AiRewriteOutput();
            string dir = string.IsNullOrEmpty(ctx.OutDir) ? ReportWriter.ResolveOutDir(new OptionsConfig()) : ctx.OutDir;
            Directory.CreateDirectory(dir);
            string ts = ReportWriter.Timestamp();
            output.SqlPath = Path.Combine(dir, "ai_rewrite_" + ts + ".sql");
            output.NotePath = Path.Combine(dir, "ai_rewrite_" + ts + ".md");

            if (issues == null || issues.Count == 0) throw new AiException("没有需要改写的对象",
                "先跑 plan 或 migrate，工具把跨类型无法直译的过程/函数/触发器记到 issues_*.csv，再执行改写");

            var sqlFile = new StringBuilder();
            var noteFile = new StringBuilder();
            sqlFile.AppendLine("-- DBConvertDB AI 改写草稿（" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "）");
            sqlFile.AppendLine("-- 源库：" + ctx.SourceDisplay + "  目标库：" + ctx.TargetDisplay);
            sqlFile.AppendLine("-- 模型：" + _settings.Preset.Display + " / " + _settings.ResolveModel());
            sqlFile.AppendLine("-- 注意：AI 生成内容，请先在测试库编译验证，再上生产。");
            sqlFile.AppendLine();

            noteFile.AppendLine("# AI 对象改写说明");
            noteFile.AppendLine();
            noteFile.AppendLine("- 时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            noteFile.AppendLine("- 模型：" + _settings.Preset.Display + " / " + _settings.ResolveModel());
            noteFile.AppendLine();

            string system = PromptTemplates.RewriteSqlSystem(ctx.SourceDisplay, ctx.TargetDisplay, _settings.SystemExtra);
            int total = Math.Min(issues.Count, maxObjects);
            int index = 0;

            foreach (ObjectIssue issue in issues)
            {
                if (index >= total) break;
                ct.ThrowIfCancellationRequested();
                index++;
                _log(string.Format("AI 改写 {0}/{1}：{2} {3}", index, total, issue.ObjectType, issue.ObjectName));

                var item = new AiRewriteItem { Issue = issue };
                try
                {
                    string user = PromptTemplates.RewriteObjectUser(issue, ctx.SourceDisplay, ctx.TargetDisplay);
                    string text = await RunAsync(system, user, onDelta, ct).ConfigureAwait(false);
                    item.Note = ExtractNote(text);
                    item.Sql = ExtractSql(text);
                    if (string.IsNullOrWhiteSpace(item.Sql)) item.Error = "模型没有返回 SQL";
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    item.Error = ex.Message;
                }
                output.Items.Add(item);
                if (_settings.Stream) onDelta?.Invoke(Environment.NewLine);

                sqlFile.AppendLine("-- ============================================================");
                sqlFile.AppendLine("-- 对象：" + issue.ObjectName + "（" + issue.ObjectType + "）");
                if (!string.IsNullOrEmpty(item.Error)) sqlFile.AppendLine("-- [改写失败] " + item.Error.Replace("\r", " ").Replace("\n", " "));
                if (!string.IsNullOrWhiteSpace(item.Note)) sqlFile.AppendLine("-- 说明：" + item.Note.Replace("\r", " ").Replace("\n", " "));
                sqlFile.AppendLine("-- ============================================================");
                sqlFile.AppendLine(string.IsNullOrWhiteSpace(item.Sql) ? "-- TODO: 未能生成，请人工改写" : item.Sql);
                sqlFile.AppendLine();

                noteFile.AppendLine("## " + issue.ObjectName + "（" + issue.ObjectType + "）");
                noteFile.AppendLine();
                if (!string.IsNullOrEmpty(item.Error))
                {
                    noteFile.AppendLine("- 状态：失败 —— " + item.Error);
                }
                else
                {
                    noteFile.AppendLine("- 状态：" + (item.Ok ? "已生成" : "未生成"));
                    if (!string.IsNullOrWhiteSpace(item.Note)) noteFile.AppendLine("- 说明：" + item.Note);
                }
                noteFile.AppendLine();
            }

            sqlFile.AppendLine("-- 结束。共 " + output.Items.Count + " 个对象，成功 " + output.OkCount + " 个。");
            File.WriteAllText(output.SqlPath, sqlFile.ToString(), new UTF8Encoding(true));
            File.WriteAllText(output.NotePath, noteFile.ToString(), new UTF8Encoding(true));
            _log("AI 改写草稿：" + output.SqlPath + "（成功 " + output.OkCount + "/" + output.Items.Count + "）");
            return output;
        }

        private static string ExtractNote(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            foreach (string line in text.Replace("\r", "").Split('\n'))
            {
                string t = line.Trim();
                if (t.StartsWith("改写说明", StringComparison.OrdinalIgnoreCase))
                {
                    int idx = t.IndexOfAny(new[] { '：', ':' });
                    return idx >= 0 ? t.Substring(idx + 1).Trim() : t;
                }
            }
            return "";
        }

        // ------------------------------------------------------------------
        // 类型映射复核
        // ------------------------------------------------------------------

        public async Task<string> SuggestMappingAsync(string mappingCsv, AiMigrationContext ctx,
                                                     Action<string> onDelta, CancellationToken ct, int maxRows = 200)
        {
            if (string.IsNullOrWhiteSpace(mappingCsv)) throw new AiException("没有类型映射数据", "先执行 plan 生成 mapping_*.csv");
            string trimmed = TrimMappingCsv(mappingCsv, maxRows);
            string system = PromptTemplates.MappingSystem(ctx.TargetDisplay, _settings.SystemExtra);
            string user = "源库 → " + ctx.TargetDisplay + " 的类型映射（只列了可能有问题或需要关注的行）：" + Environment.NewLine +
                          trimmed + Environment.NewLine + "请复核并输出 JSON 数组。";
            _log("AI 复核类型映射，模型 " + _settings.ResolveModel());
            string text = await RunAsync(system, user, onDelta, ct).ConfigureAwait(false);

            string json = ExtractJson(text, '[');
            string dir = string.IsNullOrEmpty(ctx.OutDir) ? ReportWriter.ResolveOutDir(new OptionsConfig()) : ctx.OutDir;
            Directory.CreateDirectory(dir);
            string ts = ReportWriter.Timestamp();
            string jsonPath = Path.Combine(dir, "ai_mapping_" + ts + ".json");
            string mdPath = Path.Combine(dir, "ai_mapping_" + ts + ".md");

            if (string.IsNullOrEmpty(json)) json = "[]";
            File.WriteAllText(jsonPath, json, new UTF8Encoding(true));

            var md = new StringBuilder();
            md.AppendLine("# AI 类型映射复核");
            md.AppendLine();
            md.AppendLine("- 模型：" + _settings.Preset.Display + " / " + _settings.ResolveModel());
            md.AppendLine("- 源库 → 目标库：" + ctx.SourceDisplay + " → " + ctx.TargetDisplay);
            md.AppendLine();
            md.AppendLine("> 建议仅作参考，改配置时写到 tables[].overrides[].targetType。");
            md.AppendLine();
            md.AppendLine("```json");
            md.AppendLine(json);
            md.AppendLine("```");
            File.WriteAllText(mdPath, md.ToString(), new UTF8Encoding(true));
            _log("类型映射复核：" + mdPath);
            return mdPath;
        }

        /// <summary>只保留有警告或长度/精度敏感的映射行，减少 token。</summary>
        private static string TrimMappingCsv(string csv, int maxRows)
        {
            var sb = new StringBuilder();
            string[] lines = csv.Replace("\r", "").Split('\n');
            int rows = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.Trim().Length == 0) continue;
                if (i == 0) { sb.AppendLine(line); continue; }
                bool interesting = line.IndexOf("警告", StringComparison.Ordinal) >= 0
                                   || line.IndexOf("无法", StringComparison.Ordinal) >= 0
                                   || line.IndexOf("需人工", StringComparison.Ordinal) >= 0
                                   || line.IndexOf("CLOB", StringComparison.OrdinalIgnoreCase) >= 0
                                   || line.IndexOf("BLOB", StringComparison.OrdinalIgnoreCase) >= 0
                                   || line.IndexOf("JSON", StringComparison.OrdinalIgnoreCase) >= 0
                                   || line.IndexOf("TEXT", StringComparison.OrdinalIgnoreCase) >= 0;
                if (!interesting) continue;
                sb.AppendLine(line);
                if (++rows >= maxRows) { sb.AppendLine("（其余行省略）"); break; }
            }
            return sb.ToString();
        }

        // ------------------------------------------------------------------
        // 自然语言生成配置
        // ------------------------------------------------------------------

        public async Task<string> GenerateConfigAsync(string requirement, Action<string> onDelta, CancellationToken ct, string outDir = null)
        {
            if (string.IsNullOrWhiteSpace(requirement)) throw new ArgumentException("请描述迁移需求");
            string system = PromptTemplates.ConfigSystem(_settings.SystemExtra);
            _log("AI 生成配置，模型 " + _settings.ResolveModel());
            string text = await RunAsync(system, requirement, onDelta, ct).ConfigureAwait(false);
            string json = ExtractJson(text, '{');
            if (string.IsNullOrEmpty(json)) throw new AiException("模型没有返回合法 JSON：" + AiHttpShorten(text),
                "换个大一点的模型（7B 以下容易跑偏），或在提示里明确库类型和库名");

            MigrationConfig parsed;
            try
            {
                parsed = JsonSerializer.Deserialize<MigrationConfig>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    AllowTrailingCommas = true,
                    ReadCommentHandling = JsonCommentHandling.Skip
                });
            }
            catch (Exception ex)
            {
                throw new AiException("生成的配置不是合法 JSON：" + ex.Message, "已保留模型原文在控制台，可手工修正");
            }
            if (parsed == null || parsed.Source == null || parsed.Target == null)
                throw new AiException("生成的配置缺少 source/target", "补充“源库是什么、目标库是什么”再试一次");

            string dir = string.IsNullOrWhiteSpace(outDir) ? ReportWriter.ResolveOutDir(new OptionsConfig()) : outDir;
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "ai_config_" + ReportWriter.Timestamp() + ".json");
            ConfigLoader.Save(parsed, path);
            _log("配置已生成：" + path);
            return path;
        }

        private static string AiHttpShorten(string s)
        {
            return OpenAiCompatibleClient.Shorten(s);
        }

        // ------------------------------------------------------------------
        // 报错解释
        // ------------------------------------------------------------------

        public async Task<string> ExplainErrorAsync(string error, AiMigrationContext ctx, Action<string> onDelta, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(error)) throw new ArgumentException("没有可解释的错误内容");
            string system = PromptTemplates.ExplainErrorSystem(ctx?.TargetDisplay ?? "目标库", _settings.SystemExtra);
            string user = BuildContextBlock(ctx) + Environment.NewLine + "报错原文：" + Environment.NewLine + error;
            return await RunAsync(system, user, onDelta, ct).ConfigureAwait(false);
        }

        // ------------------------------------------------------------------
        // 文本处理
        // ------------------------------------------------------------------

        public static string ExtractSql(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            string fenced = ExtractFence(text, "sql");
            if (!string.IsNullOrEmpty(fenced)) return fenced.Trim();

            // 没有代码块时，从第一个 CREATE 开始截到末尾（截掉前后解释）
            int idx = text.IndexOf("CREATE", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return "";
            string sql = text.Substring(idx).Trim();
            int cut = sql.IndexOf("```", StringComparison.Ordinal);
            if (cut >= 0) sql = sql.Substring(0, cut).Trim();
            return sql;
        }

        private static string ExtractFence(string text, string lang)
        {
            string marker = "```" + lang;
            int start = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (start < 0)
            {
                start = text.IndexOf("```", StringComparison.Ordinal);
                if (start < 0) return "";
            }
            int bodyStart = text.IndexOf('\n', start);
            if (bodyStart < 0) return "";
            int end = text.IndexOf("```", bodyStart + 1, StringComparison.Ordinal);
            if (end < 0) return text.Substring(bodyStart + 1).Trim();
            return text.Substring(bodyStart + 1, end - bodyStart - 1).Trim();
        }

        public static string ExtractJson(string text, char open)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            char close = open == '{' ? '}' : ']';
            int start = text.IndexOf(open);
            if (start < 0) return "";
            int depth = 0;
            bool inString = false;
            for (int i = start; i < text.Length; i++)
            {
                char c = text[i];
                if (inString)
                {
                    if (c == '\\') i++;
                    else if (c == '"') inString = false;
                    continue;
                }
                if (c == '"') { inString = true; continue; }
                if (c == open) depth++;
                else if (c == close)
                {
                    depth--;
                    if (depth == 0) return text.Substring(start, i - start + 1);
                }
            }
            return "";
        }

        /// <summary>从 objects_manual_*.sql 里拆出“需人工”对象原文（反解生成时的 "-- " 前缀）。</summary>
        public static List<ObjectIssue> LoadManualDrafts(string path)
        {
            var list = new List<ObjectIssue>();
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return list;
            string[] lines = File.ReadAllText(path, Encoding.UTF8).Replace("\r", "").Split('\n');
            ObjectIssue current = null;
            var body = new StringBuilder();

            Action flush = () =>
            {
                if (current == null) return;
                current.Source = body.ToString().TrimEnd();
                if (!string.IsNullOrWhiteSpace(current.Source)) list.Add(current);
                current = null;
                body.Clear();
            };

            foreach (string raw in lines)
            {
                string line = raw;
                if (line.StartsWith("-- [需人工]", StringComparison.Ordinal))
                {
                    flush();
                    string text = line.Substring("-- [需人工]".Length).Trim();
                    // 形如 "存储过程：proc_name" 或 "函数：fn，原因"
                    string type = "过程";
                    if (text.StartsWith("函数", StringComparison.Ordinal)) type = "函数";
                    else if (text.StartsWith("触发器", StringComparison.Ordinal)) type = "触发器";
                    string name = text;
                    int colon = text.IndexOfAny(new[] { '：', ':' });
                    if (colon >= 0) name = text.Substring(colon + 1);
                    int comma = name.IndexOf('，');
                    if (comma > 0) name = name.Substring(0, comma);
                    current = new ObjectIssue
                    {
                        ObjectType = type,
                        ObjectName = name.Trim(),
                        Level = IssueLevel.Manual,
                        Message = "从 objects_manual 草稿载入"
                    };
                    continue;
                }
                if (current != null)
                {
                    if (line.StartsWith("-- ", StringComparison.Ordinal)) body.AppendLine(line.Substring(3));
                    else if (line == "--") body.AppendLine();
                }
            }
            flush();
            return list;
        }

        public void Dispose()
        {
            _client?.Dispose();
        }
    }
}