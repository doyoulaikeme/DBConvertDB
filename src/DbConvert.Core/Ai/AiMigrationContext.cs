using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DbConvert.Ai
{
    /// <summary>喂给大模型的迁移上下文：只带结论和问题，不搬整库结构，避免把上下文撑爆。</summary>
    public class AiMigrationContext
    {
        public string SourceKind = "";
        public string SourceDisplay = "";
        public string TargetKind = "";
        public string TargetDisplay = "";
        public string OutDir = "";
        public int TableCount;
        public string ResultSummary = "";
        public List<TableResult> FailedTables = new List<TableResult>();
        public List<ObjectIssue> Issues = new List<ObjectIssue>();
        public List<string> Warnings = new List<string>();
        /// <summary>额外原文（报错日志、用户补充说明）。</summary>
        public string ExtraText = "";

        public static AiMigrationContext From(MigrationConfig cfg, MigrationReport report = null,
                                             IEnumerable<ObjectIssue> issues = null, string outDir = null)
        {
            var ctx = new AiMigrationContext();
            if (cfg != null)
            {
                ctx.SourceKind = cfg.Source?.Kind ?? "";
                ctx.TargetKind = cfg.Target?.Kind ?? "";
                ctx.SourceDisplay = SafeDisplay(ctx.SourceKind);
                ctx.TargetDisplay = SafeDisplay(ctx.TargetKind);
                ctx.OutDir = string.IsNullOrWhiteSpace(outDir)
                    ? ReportWriter.ResolveOutDir(cfg.Options)
                    : Path.GetFullPath(outDir);
            }
            if (report != null)
            {
                ctx.TableCount = report.Tables.Count;
                int ok = 0;
                foreach (TableResult t in report.Tables)
                {
                    if (t.Ok) ok++;
                    else ctx.FailedTables.Add(t);
                }
                ctx.ResultSummary = string.Format("共 {0} 张表，成功 {1} 张，失败 {2} 张，搬运行数 {3}",
                    report.Tables.Count, ok, ctx.FailedTables.Count, report.TotalRowsCopied);
                ctx.Warnings.AddRange(report.Warnings);
                ctx.Warnings.AddRange(report.Errors);
            }
            if (issues != null) ctx.Issues.AddRange(issues);
            return ctx;
        }

        private static string SafeDisplay(string kind)
        {
            if (string.IsNullOrWhiteSpace(kind)) return "";
            try { return Dialects.Get(kind).Display + "（" + kind + "）"; }
            catch { return kind; }
        }

        public string BuildBrief()
        {
            var sb = new StringBuilder();
            sb.AppendLine("源库：" + (SourceDisplay ?? ""));
            sb.AppendLine("目标库：" + (TargetDisplay ?? ""));
            if (TableCount > 0) sb.AppendLine("表数量：" + TableCount);
            if (!string.IsNullOrEmpty(ResultSummary)) sb.AppendLine("执行结果：" + ResultSummary);
            if (FailedTables.Count > 0)
            {
                sb.AppendLine("失败的表：");
                foreach (TableResult t in FailedTables)
                {
                    sb.AppendLine("- " + t.Source + " → " + t.Target + "：" + Trim(t.Message, 300));
                }
            }
            int blocking = 0, manual = 0, rewritten = 0, skipped = 0;
            foreach (ObjectIssue i in Issues)
            {
                switch (i.Level)
                {
                    case IssueLevel.Blocking: blocking++; break;
                    case IssueLevel.Manual: manual++; break;
                    case IssueLevel.Rewritten: rewritten++; break;
                    default: skipped++; break;
                }
            }
            if (Issues.Count > 0)
            {
                sb.AppendLine(string.Format("对象问题：阻断 {0}，需人工 {1}，已改写 {2}，已跳过 {3}",
                    blocking, manual, rewritten, skipped));
            }
            return sb.ToString().TrimEnd();
        }

        /// <summary>详细上下文，按优先级截断，默认控制在 8000 字符内。</summary>
        public string BuildDetails(int maxChars = 8000)
        {
            var sb = new StringBuilder();
            sb.AppendLine(BuildBrief());
            sb.AppendLine();

            if (Warnings.Count > 0)
            {
                sb.AppendLine("警告与错误：");
                int n = 0;
                foreach (string w in Warnings)
                {
                    if (n++ >= 20) { sb.AppendLine("- ……其余省略"); break; }
                    sb.AppendLine("- " + Trim(w, 300));
                }
                sb.AppendLine();
            }

            if (Issues.Count > 0)
            {
                sb.AppendLine("对象问题清单（阻断/需人工优先）：");
                int n = 0;
                foreach (ObjectIssue i in OrderedIssues())
                {
                    if (n++ >= 15) { sb.AppendLine("- ……其余 " + (Issues.Count - 15) + " 条省略"); break; }
                    sb.AppendLine("- [" + i.LevelText + "] " + i.ObjectType + " " + i.ObjectName + "：" + Trim(i.Message, 200));
                    if (!string.IsNullOrWhiteSpace(i.Suggestion)) sb.AppendLine("  建议：" + Trim(i.Suggestion, 200));
                }
                sb.AppendLine();
            }

            if (!string.IsNullOrWhiteSpace(ExtraText))
            {
                sb.AppendLine("附加信息：");
                sb.AppendLine(Trim(ExtraText, 3000));
            }

            string text = sb.ToString();
            if (text.Length <= maxChars) return text;
            return text.Substring(0, maxChars) + Environment.NewLine + "……（上下文超长已截断）";
        }

        /// <summary>阻断优先，其次需人工，便于模型先解决卡住迁移的项。</summary>
        public IEnumerable<ObjectIssue> OrderedIssues()
        {
            var list = new List<ObjectIssue>(Issues);
            list.Sort((a, b) => Rank(a.Level).CompareTo(Rank(b.Level)));
            return list;
        }

        private static int Rank(IssueLevel l)
        {
            switch (l)
            {
                case IssueLevel.Blocking: return 0;
                case IssueLevel.Manual: return 1;
                case IssueLevel.Rewritten: return 2;
                default: return 3;
            }
        }

        /// <summary>需要人工改写的过程/函数/触发器原文，供 AI 逐条转换。</summary>
        public List<ObjectIssue> RewriteCandidates()
        {
            var list = new List<ObjectIssue>();
            foreach (ObjectIssue i in Issues)
            {
                if (i.Level != IssueLevel.Manual && i.Level != IssueLevel.Blocking) continue;
                if (string.IsNullOrWhiteSpace(i.Source)) continue;
                string type = i.ObjectType ?? "";
                if (type.Contains("过程") || type.Contains("函数") || type.Contains("触发器"))
                    list.Add(i);
            }
            return list;
        }

        internal static string Trim(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return s.Length <= max ? s : s.Substring(0, max) + "…";
        }

        public void SaveTo(string path)
        {
            File.WriteAllText(path, BuildDetails(20000), new UTF8Encoding(true));
        }
    }
}